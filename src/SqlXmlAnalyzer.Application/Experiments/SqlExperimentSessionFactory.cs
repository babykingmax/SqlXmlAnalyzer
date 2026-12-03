using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using System.Text;
using Microsoft.Data.SqlClient;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Application.Experiments;

public sealed class SqlExperimentSessionFactory : IExperimentSessionFactory
{
    private static SqlConnection Connect(EvidenceConnection profile)
    {
        var builder = new SqlConnectionStringBuilder(SqlEvidenceSessionFactory.BuildConnectionString(profile))
        { ApplicationName = "SqlXmlAnalyzer.ControlledExperiment", ApplicationIntent = ApplicationIntent.ReadWrite, ConnectRetryCount = 0 };
        return new(builder.ConnectionString);
    }
    internal static async Task<ExperimentTarget> ReadTargetAsync(SqlConnection connection, CancellationToken token)
    {
        using var command = connection.CreateCommand(); command.CommandTimeout = 5;
        command.CommandText = "SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),DB_NAME(),CONVERT(int,DB_ID()),CONVERT(nvarchar(36),r.database_guid),CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion')),d.compatibility_level FROM sys.databases d JOIN sys.database_recovery_status r ON d.database_id=r.database_id WHERE d.database_id=DB_ID()";
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.IsDBNull(3)) throw new InvalidDataException("EXPERIMENT_TARGET_NOT_VISIBLE");
        var target = new ExperimentTarget(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4), reader.GetByte(5));
        ExperimentValidation.ValidateTarget(target); return target;
    }
    private static async Task RequireObserverAsync(SqlConnection connection, ExperimentTarget target, CancellationToken token)
    {
        using var command = connection.CreateCommand(); command.CommandTimeout = 5;
        command.CommandText = "SELECT COALESCE(HAS_PERMS_BY_NAME(NULL,NULL,@permission),0)";
        command.Parameters.Add("@permission", SqlDbType.NVarChar, 128).Value = Version.Parse(target.EngineVersion).Major >= 16 ? "VIEW SERVER PERFORMANCE STATE" : "VIEW SERVER STATE";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(token).ConfigureAwait(false)) != 1) throw new InvalidDataException("EXPERIMENT_OBSERVER_PERMISSION_REQUIRED");
    }
    private static async Task ImpersonateAsync(SqlConnection connection, string user, CancellationToken token)
    {
        ExperimentValidation.ValidateUser(user);
        using var command = connection.CreateCommand(); command.CommandTimeout = 5;
        // Strict ASCII principal validation precedes this trusted control statement. Candidate SQL cannot impersonate.
        command.CommandText = $"EXECUTE AS USER = '{user}' WITH NO REVERT;";
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        command.CommandText = "SELECT COUNT(*) FROM sys.fn_my_permissions(NULL,'DATABASE') WHERE permission_name NOT IN ('CONNECT','SELECT','SHOWPLAN','VIEW DEFINITION','VIEW SECURITY DEFINITION','VIEW PERFORMANCE DEFINITION','VIEW ANY COLUMN ENCRYPTION KEY DEFINITION','VIEW ANY COLUMN MASTER KEY DEFINITION')";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(token).ConfigureAwait(false)) != 0) throw new InvalidDataException("EXPERIMENT_USER_EXCESS_PERMISSION");
        command.CommandText = "SELECT CASE WHEN USER_NAME()=@user AND USER_ID()>4 AND HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','SHOWPLAN')=1 AND HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','VIEW DEFINITION')=1 THEN 1 ELSE 0 END";
        command.Parameters.Add("@user", SqlDbType.NVarChar, 128).Value = user;
        if (Convert.ToInt32(await command.ExecuteScalarAsync(token).ConfigureAwait(false)) != 1) throw new InvalidDataException("EXPERIMENT_USER_PERMISSION_REQUIRED");
    }
    public async Task<ExperimentTarget> ProbeAsync(EvidenceConnection connection, string executionUser, CancellationToken token)
    {
        await using var control = Connect(connection);
        await control.OpenAsync(token).ConfigureAwait(false);
        var target = await ReadTargetAsync(control, token).ConfigureAwait(false);
        await RequireObserverAsync(control, target, token).ConfigureAwait(false);
        await using var execution = Connect(connection);
        await execution.OpenAsync(token).ConfigureAwait(false);
        await ImpersonateAsync(execution, executionUser, token).ConfigureAwait(false);
        return target;
    }
    public async Task<IExperimentSession> OpenAsync(EvidenceConnection connection, ExperimentDefinition definition, CancellationToken token)
    {
        ExperimentValidation.Validate(definition);
        var control = Connect(connection); var execution = Connect(connection);
        try
        {
            await control.OpenAsync(token).ConfigureAwait(false);
            var target = await ReadTargetAsync(control, token).ConfigureAwait(false);
            if (target != definition.Target) throw new InvalidDataException("EXPERIMENT_TARGET_CHANGED");
            await RequireObserverAsync(control, target, token).ConfigureAwait(false);
            await execution.OpenAsync(token).ConfigureAwait(false);
            if (await ReadTargetAsync(execution, token).ConfigureAwait(false) != target) throw new InvalidDataException("EXPERIMENT_TARGET_CHANGED");
            using var identity = execution.CreateCommand(); identity.CommandTimeout = 5;
            identity.CommandText = "SELECT @@SPID,connection_id FROM sys.dm_exec_connections WHERE session_id=@@SPID";
            int spid; Guid connectionId;
            using (var reader = await identity.ExecuteReaderAsync(token).ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(token).ConfigureAwait(false)) throw new InvalidDataException("EXPERIMENT_CONNECTION_NOT_VISIBLE");
                spid = reader.GetInt16(0); connectionId = reader.GetGuid(1);
            }
            await ImpersonateAsync(execution, definition.ExecutionUser, token).ConfigureAwait(false);
            var session = new Session(control, execution, definition, spid, connectionId);
            await session.ObserveAsync(token).ConfigureAwait(false);
            return session;
        }
        catch { await execution.DisposeAsync().ConfigureAwait(false); await control.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private sealed class Session(SqlConnection control, SqlConnection execution, ExperimentDefinition definition, int spid, Guid connectionId) : IExperimentSession
    {
        private SqlCommand? _active;
        private bool _stopped;
        private readonly (string Schema, string Table)[] _tables = ExperimentSqlPolicy.Analyze(definition.A.Sql).Tables.Concat(ExperimentSqlPolicy.Analyze(definition.B.Sql).Tables).Distinct().Order().ToArray();

        public async Task<ExperimentEnvironment> ObserveAsync(CancellationToken token)
        {
            var target = await ReadTargetAsync(control, token).ConfigureAwait(false);
            if (target != definition.Target) throw new InvalidDataException("EXPERIMENT_TARGET_CHANGED");
            var fingerprint = new StringBuilder();
            foreach (var (schema, table) in _tables)
            {
                using var command = execution.CreateCommand(); command.CommandTimeout = 5;
                command.CommandText = """
                    SELECT t.object_id,t.modify_date,c.column_id,c.name,c.system_type_id,c.max_length,c.precision,c.scale,c.is_nullable,
                        i.index_id,i.name,i.type,i.is_unique,i.is_disabled,i.has_filter,i.filter_definition,ic.key_ordinal,ic.is_included_column
                    FROM sys.tables t JOIN sys.schemas s ON t.schema_id=s.schema_id JOIN sys.columns c ON c.object_id=t.object_id
                    LEFT JOIN sys.index_columns ic ON ic.object_id=t.object_id AND ic.column_id=c.column_id
                    LEFT JOIN sys.indexes i ON i.object_id=ic.object_id AND i.index_id=ic.index_id
                    WHERE s.name=@schema AND t.name=@table AND t.is_external=0 AND t.is_ms_shipped=0
                      AND NOT EXISTS (SELECT 1 FROM sys.columns x WHERE x.object_id=t.object_id AND (x.is_computed=1 OR x.system_type_id IN (240,241,98)))
                      AND NOT EXISTS (SELECT 1 FROM sys.security_predicates p WHERE p.target_object_id=t.object_id)
                      AND HAS_PERMS_BY_NAME(QUOTENAME(s.name)+'.'+QUOTENAME(t.name),'OBJECT','SELECT')=1
                      AND NOT EXISTS (SELECT 1 FROM sys.fn_my_permissions(QUOTENAME(s.name)+'.'+QUOTENAME(t.name),'OBJECT') WHERE permission_name NOT IN ('SELECT','VIEW DEFINITION','VIEW SECURITY DEFINITION','VIEW PERFORMANCE DEFINITION'))
                    ORDER BY c.column_id,i.index_id
                    """;
                command.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = schema;
                command.Parameters.Add("@table", SqlDbType.NVarChar, 128).Value = table;
                using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                int rows = 0;
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    if (++rows > 4096) throw new InvalidDataException("EXPERIMENT_METADATA_BUDGET");
                    for (int i = 0; i < reader.FieldCount; i++)
                    {
                        string value = FingerprintValue(reader.GetValue(i));
                        fingerprint.Append(value.Length).Append(':').Append(value).Append(';');
                    }
                    if (fingerprint.Length > 1024 * 1024) throw new InvalidDataException("EXPERIMENT_METADATA_BUDGET");
                }
                if (rows == 0) throw new InvalidDataException("EXPERIMENT_TABLE_UNSUPPORTED_OR_PERMISSION_DENIED");
                await reader.DisposeAsync().ConfigureAwait(false);
                command.CommandText = "SELECT s.stats_id,s.name,s.auto_created,s.user_created,s.no_recompute,s.filter_definition,p.last_updated,p.rows,p.rows_sampled,p.modification_counter FROM sys.stats s JOIN sys.tables t ON t.object_id=s.object_id JOIN sys.schemas n ON n.schema_id=t.schema_id OUTER APPLY sys.dm_db_stats_properties(s.object_id,s.stats_id) p WHERE n.name=@schema AND t.name=@table ORDER BY s.stats_id";
                using var statistics = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await statistics.ReadAsync(token).ConfigureAwait(false))
                {
                    if (++rows > 8192) throw new InvalidDataException("EXPERIMENT_METADATA_BUDGET");
                    for (int i = 0; i < statistics.FieldCount; i++)
                    {
                        string value = FingerprintValue(statistics.GetValue(i));
                        fingerprint.Append(value.Length).Append(':').Append(value).Append(';');
                    }
                    if (fingerprint.Length > 1024 * 1024) throw new InvalidDataException("EXPERIMENT_METADATA_BUDGET");
                }
            }
            using var settings = execution.CreateCommand(); settings.CommandTimeout = 5;
            settings.CommandText = "SELECT @@OPTIONS,@@LANGUAGE,date_format,date_first FROM sys.dm_exec_sessions WHERE session_id=@@SPID";
            using var options = await settings.ExecuteReaderAsync(token).ConfigureAwait(false);
            if (!await options.ReadAsync(token).ConfigureAwait(false)) throw new InvalidDataException("EXPERIMENT_SETTINGS_UNAVAILABLE");
            return new(target, options.GetInt32(0), options.GetString(1), options.GetString(2), options.GetInt16(3), ExperimentValidation.Hash(fingerprint.ToString()), definition.DataStateDeclaration);
        }

        public async Task<ExperimentSample> ExecuteAsync(ExperimentScheduleEntry entry, CancellationToken token)
        {
            if (_stopped) throw new InvalidDataException("EXPERIMENT_SESSION_STOPPED");
            bool diagnostic = entry.Mode == ExperimentMode.ActualPlan;
            using (var settings = execution.CreateCommand())
            {
                settings.CommandTimeout = 5;
                settings.CommandText = diagnostic ? "SET STATISTICS IO OFF; SET STATISTICS TIME OFF; SET STATISTICS XML ON;" : "SET STATISTICS XML OFF; SET STATISTICS IO ON; SET STATISTICS TIME ON;";
                await settings.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            var messages = ImmutableArray.CreateBuilder<string>(); int messageChars = 0; bool truncated = false;
            void OnInfo(object sender, SqlInfoMessageEventArgs args)
            {
                foreach (SqlError error in args.Errors)
                {
                    if (messages.Count >= 256 || error.Message.Length > 65536 - messageChars) { truncated = true; continue; }
                    messages.Add(error.Message); messageChars += error.Message.Length;
                }
            }
            using var command = execution.CreateCommand(); _active = command;
            command.CommandText = entry.Candidate == "A" ? definition.A.Sql : definition.B.Sql;
            command.CommandTimeout = definition.CommandTimeoutSeconds;
            foreach (var parameter in definition.Parameters[entry.ParameterIndex].Values) command.Parameters.Add(ExperimentSqlPolicy.ToSqlParameter(parameter));
            var started = DateTimeOffset.UtcNow; var watch = Stopwatch.StartNew();
            long rows = 0, bytes = 0; string? plan = null, code = null;
            var status = ExperimentSampleStatus.Completed; bool consumed = false;
            SqlDataReader? reader = null;
            execution.InfoMessage += OnInfo;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(definition.CommandTimeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            using var cancellation = linked.Token.Register(() => TryCancel(command));
            try
            {
                reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, linked.Token).ConfigureAwait(false);
                do
                {
                    bool planResult = diagnostic && reader.FieldCount == 1 && reader.GetName(0) == "Microsoft SQL Server 2005 XML Showplan";
                    while (await reader.ReadAsync(linked.Token).ConfigureAwait(false))
                    {
                        if (!planResult && ++rows > definition.MaximumRows) throw new OperationBudgetExceededException();
                        for (int i = 0; i < reader.FieldCount; i++)
                        {
                            linked.Token.ThrowIfCancellationRequested();
                            if (await reader.IsDBNullAsync(i, linked.Token).ConfigureAwait(false))
                            { if (++bytes > definition.MaximumResultBytes) throw new OperationBudgetExceededException(); continue; }
                            Type type = reader.GetFieldType(i);
                            if (type == typeof(string))
                            {
                                using var text = reader.GetTextReader(i);
                                var buffer = new char[4096]; StringBuilder? xml = planResult ? new() : null;
                                int count; long fieldBytes = 0;
                                while ((count = await text.ReadAsync(buffer.AsMemory(), linked.Token).ConfigureAwait(false)) != 0)
                                {
                                    fieldBytes += count * 2L;
                                    if (planResult ? fieldBytes > 2 * 1024 * 1024 : (bytes += count * 2L) > definition.MaximumResultBytes) throw new OperationBudgetExceededException();
                                    xml?.Append(buffer, 0, count);
                                }
                                if (xml != null)
                                {
                                    if (plan != null) throw new InvalidDataException("EXPERIMENT_MULTIPLE_PLAN_RESULTS");
                                    plan = xml.ToString(); ExperimentArchive.ValidatePlan(plan);
                                }
                            }
                            else if (type == typeof(byte[]))
                            {
                                using var stream = reader.GetStream(i); var buffer = new byte[4096]; int count;
                                while ((count = await stream.ReadAsync(buffer, linked.Token).ConfigureAwait(false)) != 0)
                                    if ((bytes += count) > definition.MaximumResultBytes) throw new OperationBudgetExceededException();
                            }
                            else { _ = reader.GetValue(i); bytes += 32; }
                            if (bytes > definition.MaximumResultBytes) throw new OperationBudgetExceededException();
                        }
                    }
                } while (await reader.NextResultAsync(linked.Token).ConfigureAwait(false));
                consumed = true;
                if (diagnostic && plan == null) throw new InvalidDataException("EXPERIMENT_ACTUAL_PLAN_MISSING");
            }
            catch (Exception ex)
            {
                // Cancel before disposing the reader; closing first can leave a server request running.
                TryCancel(command);
                status = ExperimentErrors.Status(ex, token.IsCancellationRequested && !timeout.IsCancellationRequested);
                code = ExperimentErrors.Record(ex, status == ExperimentSampleStatus.Canceled);
            }
            var sample = await ExperimentSampleCompletion.CompleteAsync(
                () =>
                {
                    var raw = messages.ToImmutable();
                    return new(entry, status, started, DateTimeOffset.UtcNow, rows, bytes, consumed, false,
                        diagnostic ? new(watch.Elapsed.TotalMilliseconds, null, null, null, null, null) : ExperimentMessageParser.Parse(raw, watch.Elapsed.TotalMilliseconds, truncated),
                        Messages: raw, MessagesTruncated: truncated, ActualPlan: plan, ErrorCode: code);
                },
                async () => { if (reader != null) await reader.DisposeAsync().ConfigureAwait(false); },
                () => { execution.InfoMessage -= OnInfo; _active = null; watch.Stop(); },
                ConfirmIdleAsync,
                async resetToken =>
                {
                    using var settings = execution.CreateCommand(); settings.CommandTimeout = 5;
                    settings.CommandText = "SET STATISTICS XML OFF; SET STATISTICS IO OFF; SET STATISTICS TIME OFF;";
                    try { await settings.ExecuteNonQueryAsync(resetToken).ConfigureAwait(false); }
                    catch { TryCancel(settings); throw; }
                }, token).ConfigureAwait(false);
            if (sample.Status != ExperimentSampleStatus.Completed) _stopped = true;
            return sample;
        }
        private static void TryCancel(SqlCommand command)
        { try { command.Cancel(); } catch (InvalidOperationException) { } catch (SqlException) { } }
        private static string FingerprintValue(object value) => value is DBNull ? "<null>" : value is DateTime time
            ? time.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;
        private async Task<bool> ConfirmIdleAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                if (control.State != ConnectionState.Open) return false;
                if (await ReadTargetAsync(control, deadline.Token).ConfigureAwait(false) != definition.Target) return false;
                await RequireObserverAsync(control, definition.Target, deadline.Token).ConfigureAwait(false);
                do
                {
                    using var check = control.CreateCommand(); check.CommandTimeout = 2;
                    check.CommandText = "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id=@spid AND connection_id=@connection";
                    check.Parameters.Add("@spid", SqlDbType.Int).Value = spid;
                    check.Parameters.Add("@connection", SqlDbType.UniqueIdentifier).Value = connectionId;
                    if (Convert.ToInt32(await check.ExecuteScalarAsync(deadline.Token).ConfigureAwait(false)) == 0) return true;
                    await Task.Delay(100, deadline.Token).ConfigureAwait(false);
                } while (true);
            }
            catch (Exception ex) { ExperimentErrors.Record(ex); return false; }
        }
        public async Task<bool> StopAndConfirmAsync()
        {
            _stopped = true; if (_active != null) TryCancel(_active);
            await execution.CloseAsync().ConfigureAwait(false);
            return await ConfirmIdleAsync().ConfigureAwait(false);
        }
        public async ValueTask DisposeAsync()
        { await execution.DisposeAsync().ConfigureAwait(false); await control.DisposeAsync().ConfigureAwait(false); }
    }
}
