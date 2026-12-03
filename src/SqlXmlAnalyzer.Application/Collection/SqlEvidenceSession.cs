using System.Data;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Application.Collection;

public sealed class EvidenceBudget(long maxBytes, int maxRows)
{
    public long RemainingBytes { get; private set; } = maxBytes;
    public int RemainingRows { get; private set; } = maxRows;
    public void Consume(long bytes)
    {
        if (bytes > RemainingBytes || RemainingRows <= 0) throw new OperationBudgetExceededException();
        RemainingBytes -= bytes;
        RemainingRows--;
    }
}
public interface IEvidenceSession : IAsyncDisposable
{
    Task<IReadOnlyList<EvidenceRow>> ReadAsync(EvidenceQuery query, IReadOnlyDictionary<string, object> parameters,
        EvidenceBudget budget, int timeoutSeconds, CancellationToken token);
}
public interface IEvidenceSessionFactory
{
    Task<IEvidenceSession> OpenAsync(EvidenceConnection connection, CancellationToken token);
}

public sealed class SqlEvidenceSessionFactory : IEvidenceSessionFactory
{
    public static string BuildConnectionString(EvidenceConnection connection)
    {
        if (string.IsNullOrWhiteSpace(connection.Server) || string.IsNullOrWhiteSpace(connection.Database)
            || connection.Server.Length > 256 || connection.Database.Length > 128
            || !connection.IntegratedSecurity && string.IsNullOrWhiteSpace(connection.UserName))
            throw new InvalidDataException("请提供服务器、数据库及认证信息。");
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = connection.Server, InitialCatalog = connection.Database,
            IntegratedSecurity = connection.IntegratedSecurity, Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = connection.TrustServerCertificate, ConnectTimeout = 10, Pooling = false,
            PersistSecurityInfo = false, ApplicationName = "SqlXmlAnalyzer.ReadOnlyEvidence",
            ApplicationIntent = ApplicationIntent.ReadOnly
        };
        if (!connection.IntegratedSecurity) { builder.UserID = connection.UserName; builder.Password = connection.Password; }
        return builder.ConnectionString;
    }

    public async Task<IEvidenceSession> OpenAsync(EvidenceConnection connection, CancellationToken token)
    {
        var sql = new SqlConnection(BuildConnectionString(connection));
        try { await sql.OpenAsync(token).ConfigureAwait(false); return new Session(sql); }
        catch { await sql.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private sealed class Session(SqlConnection connection) : IEvidenceSession
    {
        public async Task<IReadOnlyList<EvidenceRow>> ReadAsync(EvidenceQuery query, IReadOnlyDictionary<string, object> parameters,
            EvidenceBudget budget, int timeoutSeconds, CancellationToken token)
        {
            using var command = connection.CreateCommand();
            command.CommandText = EvidenceQueries.Get(query);
            command.CommandTimeout = timeoutSeconds;
            foreach (var (name, value) in parameters)
            {
                var parameter = value switch
                {
                    DateTimeOffset => new SqlParameter(name, SqlDbType.DateTimeOffset),
                    int => new SqlParameter(name, SqlDbType.Int),
                    long => new SqlParameter(name, SqlDbType.BigInt),
                    string => new SqlParameter(name, SqlDbType.NVarChar, 128),
                    _ => throw new InvalidDataException("不支持的采集参数。")
                };
                parameter.Value = value;
                command.Parameters.Add(parameter);
            }
            // No user-provided SQL, command text or connection string is logged.
            Logger.Event(LogLevel.Debug, "COLLECTION_QUERY", $"Template={query}");
            using var registration = token.Register(() => { try { command.Cancel(); } catch (InvalidOperationException) { } catch (SqlException) { } });
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token).ConfigureAwait(false);
            var rows = new List<EvidenceRow>();
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (budget.RemainingRows == 0) throw new OperationBudgetExceededException();
                var fields = new Dictionary<string, JsonElement>();
                long rowBytes = 32;
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    object? value = null;
                    if (!await reader.IsDBNullAsync(i, token).ConfigureAwait(false))
                    {
                        if (reader.GetFieldType(i) == typeof(string))
                        {
                            using var text = reader.GetTextReader(i);
                            var builder = new StringBuilder();
                            var buffer = new char[4096];
                            int count;
                            while ((count = await text.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
                            {
                                if ((long)(builder.Length + count) * 6 > budget.RemainingBytes - rowBytes) throw new OperationBudgetExceededException();
                                builder.Append(buffer, 0, count);
                            }
                            value = builder.ToString();
                        }
                        else value = reader.GetValue(i);
                    }
                    var element = JsonSerializer.SerializeToElement(value);
                    rowBytes += JsonSerializer.SerializeToUtf8Bytes(element).LongLength + reader.GetName(i).Length * 6L + 8;
                    if (rowBytes > budget.RemainingBytes) throw new OperationBudgetExceededException();
                    fields.Add(reader.GetName(i), element);
                }
                var row = new EvidenceRow(fields);
                budget.Consume(JsonSerializer.SerializeToUtf8Bytes(row).LongLength);
                rows.Add(row);
            }
            return rows;
        }
        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }
}
