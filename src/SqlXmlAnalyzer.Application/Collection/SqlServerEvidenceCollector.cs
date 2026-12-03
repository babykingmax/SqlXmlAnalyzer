using Microsoft.Data.SqlClient;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Application.Collection;

public sealed class SqlServerEvidenceCollector(IEvidenceSessionFactory? factory = null, IUnexpectedErrorReporter? reporter = null) : ISqlServerEvidenceCollector
{
    private readonly IEvidenceSessionFactory _factory = factory ?? new SqlEvidenceSessionFactory();
    public async Task<EvidenceCapture> CollectAsync(EvidenceConnection connection, CollectionRequest request, CancellationToken cancellationToken)
    {
        using var operation = LogContext.BeginOperation("Collection");
        var id = LogContext.Current.OperationId!.Value;
        var started = DateTimeOffset.UtcNow;
        DatabaseIdentity? identity = null;
        var capabilities = new List<EvidenceCapability>();
        var history = new List<QueryHistoryBucket>();
        var plans = new List<CapturedPlan>();
        var notices = new List<string>();
        CatalogSnapshot? catalog = null;
        var status = CaptureStatus.Completed;
        using var deadline = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var token = linked.Token;
        string feature = "Connection";
        void Unavailable(string name, EvidenceAvailability availability, string detail)
        {
            capabilities.RemoveAll(c => c.Feature == name);
            capabilities.Add(new(name, availability, detail));
            status = CaptureStatus.Partial;
            Logger.Event(LogLevel.Warning, "COLLECTION_UNAVAILABLE", $"Feature={name} Status={availability}");
        }
        async Task<bool> Stage(string name, Func<Task> action)
        {
            feature = name;
            try
            {
                await action().ConfigureAwait(false);
                if (capabilities.All(c => c.Feature != name)) capabilities.Add(new(name, EvidenceAvailability.Available, "已读取；空结果不代表零负载。"));
                return true;
            }
            catch (SqlException ex) when (ex.Number is 229 or 230 or 262 or 297 or 300)
            {
                Unavailable(name, EvidenceAvailability.PermissionDenied, "权限不足；未修改权限或配置。");
                Logger.Event(LogLevel.Error, "DB_PERMISSION_DENIED", $"Feature={name} SqlNumber={ex.Number}");
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                Unavailable(name, EvidenceAvailability.PermissionDenied, "权限不足；未修改权限或配置。");
                Logger.Event(LogLevel.Error, "DB_PERMISSION_DENIED", $"Feature={name}");
                return false;
            }
        }
        try
        {
            request.Validate();
            deadline.CancelAfter(TimeSpan.FromSeconds(request.TotalTimeoutSeconds));
            token.ThrowIfCancellationRequested();
            var budget = new EvidenceBudget(request.MaxBytes, request.MaxRows);
            await using var session = await _factory.OpenAsync(connection, token).ConfigureAwait(false);
            Task<IReadOnlyList<EvidenceRow>> Read(EvidenceQuery query, params (string, object)[] parameters) =>
                session.ReadAsync(query, parameters.ToDictionary(p => p.Item1, p => p.Item2), budget, request.QueryTimeoutSeconds, token);
            var env = (await Read(EvidenceQuery.Identity).ConfigureAwait(false)).Single();
            identity = new(connection.ProfileId, env.Text("server_name") ?? "Unknown", env.Text("database_name") ?? "Unknown",
                checked((int)env.Number("database_id")), null, env.Text("replica_id"), env.Text("engine_version") ?? "Unknown",
                checked((int)env.Number("compatibility_level")), DateTimeOffset.UtcNow);
            capabilities.Add(new("Connection", EvidenceAvailability.Available, connection.TrustServerCertificate
                ? "加密连接；本次显式信任服务器证书（未验证证书链）；固定只读模板。" : "加密连接；证书验证；固定只读模板。"));
            if (connection.TrustServerCertificate) Logger.Event(LogLevel.Warning, "COLLECTION_CERTIFICATE_OVERRIDE", "本次连接显式信任服务器证书；未验证证书链。");
            await Stage("DatabaseIdentity", async () =>
            {
                var guid = (await Read(EvidenceQuery.DatabaseGuid).ConfigureAwait(false)).FirstOrDefault()?.Text("database_guid");
                identity = identity with { DatabaseGuid = guid };
                if (guid == null) Unavailable("DatabaseIdentity", EvidenceAvailability.Missing, "数据库 GUID 不可见；来源不能跨采集确认为同一数据库。");
            }).ConfigureAwait(false);
            long major = env.Number("major_version"), edition = env.Number("engine_edition");
            if (major is < 15 or > 17 || edition is not (2 or 3 or 4))
            {
                Unavailable("Engine", EvidenceAvailability.Unsupported, "当前采集器仅面向 SQL Server 2019/2022/2025；此引擎未验证。");
            }
            else
            {
                if (request.History) await Stage("QueryStore", async () =>
                {
                    var state = (await Read(EvidenceQuery.QueryStoreState).ConfigureAwait(false)).FirstOrDefault();
                    if (state?.Text("actual_state_desc") is not ("READ_WRITE" or "READ_ONLY"))
                    { Unavailable("QueryStore", EvidenceAvailability.NotEnabled, "Query Store 未启用或不可读；未自动启用。"); return; }
                    bool replica = state.Text("replica_column") != null;
                    long after = 0;
                    int completed = 0;
                    while (completed < request.MaxQueries)
                    {
                        int take = Math.Min(20, request.MaxQueries - completed);
                        var queries = await Read(EvidenceQuery.QueryIds, ("@take", take + 1), ("@after", after), ("@from", request.FromUtc), ("@to", request.ToUtc)).ConfigureAwait(false);
                        foreach (var row in queries.Take(take))
                        {
                            long query = row.Number("query_id");
                            var raw = await Read(replica ? EvidenceQuery.HistoryWithReplica : EvidenceQuery.History,
                                ("@query", query), ("@from", request.FromUtc), ("@to", request.ToUtc)).ConfigureAwait(false);
                            // Publish only a fully read query; an interrupted active interval cannot look complete.
                            history.AddRange(QueryHistoryAggregation.Aggregate(raw));
                            var xmlRows = await Read(EvidenceQuery.Plans, ("@query", query)).ConfigureAwait(false);
                            foreach (var plan in xmlRows)
                            {
                                var xml = plan.Text("query_plan");
                                if (!string.IsNullOrWhiteSpace(xml)) plans.Add(new($"QS/{query}/{plan.Number("plan_id")}", query,
                                    plan.Number("plan_id"), "QueryStoreCompiledPlan", DateTimeOffset.UtcNow, xml, plan.Text("query_sql_text")));
                            }
                            after = query;
                            completed++;
                        }
                        if (queries.Count <= take) break;
                        if (completed == request.MaxQueries) Unavailable("QueryStore", EvidenceAvailability.Available, "达到查询数量预算，历史只包含部分查询；按 query_id 分页。");
                    }
                    notices.Add("历史包含与请求窗口相交的完整聚合区间；边缘区间未按时间比例切分。活动窗口可变化，采集不是事务一致快照；无逐次参数或 P95。");
                }).ConfigureAwait(false);
                else capabilities.Add(new("QueryStore", EvidenceAvailability.NotRequested, "未选择。"));

                if (!string.IsNullOrWhiteSpace(request.Table)) await Stage("Catalog", async () =>
                {
                    var obj = (await Read(EvidenceQuery.Object, ("@schema", request.Schema!), ("@table", request.Table!)).ConfigureAwait(false)).FirstOrDefault();
                    if (obj == null) { Unavailable("Catalog", EvidenceAvailability.Missing, "对象不存在或不可见；不能判定没有索引。"); return; }
                    int objectId = checked((int)obj.Number("object_id"));
                    var columns = await Read(EvidenceQuery.Columns, ("@object", objectId)).ConfigureAwait(false);
                    var indexes = await Read(EvidenceQuery.Indexes, ("@object", objectId)).ConfigureAwait(false);
                    catalog = new(DateTimeOffset.UtcNow, request.Schema!, request.Table!, objectId, false, columns, indexes, [], []);
                    var statistics = await Read(EvidenceQuery.Statistics, ("@object", objectId)).ConfigureAwait(false);
                    catalog = catalog with { Statistics = statistics };
                    var histogram = await Read(EvidenceQuery.Histogram, ("@object", objectId)).ConfigureAwait(false);
                    bool complete = (env.Flag("view_definition") || obj.Flag("view_definition")) && columns.Count > 0
                        && indexes.All(r => !r.Flag("has_filter") || r.Text("filter_definition") != null)
                        && statistics.All(r => r.Text("last_updated") != null && histogram.Any(h => h.Number("stats_id") == r.Number("stats_id")));
                    catalog = catalog with { Histogram = histogram, CompleteVisibility = complete };
                    if (!complete) Unavailable("Catalog", EvidenceAvailability.Missing, "目录/统计可见性不完整；不提供确定的覆盖或删除建议。");
                    notices.Add("统计与索引为采集时刻的证据，不代表计划编译时状态；直方图边界保留类型和文本，采集期间对象可变化。");
                }).ConfigureAwait(false);
                else capabilities.Add(new("Catalog", EvidenceAvailability.NotRequested, "未指定 schema/table。"));

                if (request.RecentPlans) await Stage("RecentPlans", async () =>
                {
                    var config = (await Read(EvidenceQuery.LastPlanState).ConfigureAwait(false)).FirstOrDefault();
                    if (config == null) { Unavailable("RecentPlans", EvidenceAvailability.Unsupported, "数据库无 LAST_QUERY_PLAN_STATS 配置。"); return; }
                    if (!config.Flag("enabled")) { Unavailable("RecentPlans", EvidenceAvailability.NotEnabled, "数据库 LAST_QUERY_PLAN_STATS 未启用；全局跟踪标志未探测；未修改配置。"); return; }
                    var rows = await Read(EvidenceQuery.RecentPlans).ConfigureAwait(false);
                    foreach (var row in rows.Take(20))
                    {
                        var xml = row.Text("query_plan");
                        if (!string.IsNullOrWhiteSpace(xml)) plans.Add(new("CACHE/" + row.Text("plan_handle"), null, null,
                            "LastActualPlanCache", DateTimeOffset.UtcNow, xml, null));
                    }
                    if (!plans.Any(p => p.Source == "LastActualPlanCache")) Unavailable("RecentPlans", EvidenceAvailability.Missing, "缓存无可用最近计划：可能已淘汰、尚未执行或不适用。");
                    if (rows.Count > 20)
                    {
                        status = CaptureStatus.Partial;
                        notices.Add("达到缓存条目预算，最多保留 20 个可用计划；结果可能不完整，此限制不改变计划缺失状态。");
                        Logger.Event(LogLevel.Warning, "COLLECTION_CACHE_LIMIT", "Limit=20");
                    }
                    notices.Add("最近计划来源为缓存，不是逐次执行历史；CollectedUtc 仅为采集时间，不是执行时间。缓存可能只返回简化计划。");
                }).ConfigureAwait(false);
                else capabilities.Add(new("RecentPlans", EvidenceAvailability.NotRequested, "未选择。"));
            }
        }
        catch (OperationCanceledException)
        {
            status = cancellationToken.IsCancellationRequested ? CaptureStatus.Canceled : identity == null ? CaptureStatus.Failed : CaptureStatus.Partial;
            notices.Add(cancellationToken.IsCancellationRequested ? "OPERATION_CANCELED：已取消；保留已完成部分。" : "BUDGET_EXCEEDED：总时间预算耗尽。");
            Logger.Event(cancellationToken.IsCancellationRequested ? LogLevel.Debug : LogLevel.Error, "COLLECTION_STOPPED", $"Status={status}");
        }
        catch (Exception exception)
        {
            status = identity == null ? CaptureStatus.Failed : CaptureStatus.Partial;
            string code = exception switch
            {
                OperationBudgetExceededException => "BUDGET_EXCEEDED",
                SqlException sql when cancellationToken.IsCancellationRequested => "OPERATION_CANCELED",
                SqlException sql when sql.Number == -2 => "DB_TIMEOUT",
                SqlException sql when sql.Number is 18456 or 18452 => "DB_AUTHENTICATION_FAILED",
                SqlException => "DB_QUERY_FAILED",
                TimeoutException => "DB_TIMEOUT",
                InvalidDataException or OverflowException or FormatException or System.Xml.XmlException => "EVIDENCE_INVALID",
                _ => "UNEXPECTED_ERROR"
            };
            if (cancellationToken.IsCancellationRequested) status = CaptureStatus.Canceled;
            capabilities.RemoveAll(c => c.Feature == feature);
            capabilities.Add(new(feature, EvidenceAvailability.Failed, code));
            notices.Add(code + "：采集未完成；已释放连接，未修改数据库配置。");
            Logger.Event(code == "OPERATION_CANCELED" ? LogLevel.Debug : LogLevel.Error, code,
                $"Feature={feature} Status={status} SqlNumber={(exception as SqlException)?.Number}");
            if (code == "UNEXPECTED_ERROR") notices.Add(ExceptionPolicy.Capture(exception, "Collection", reporter).Summary);
        }
        foreach (string pending in new[] { "QueryStore", "Catalog", "RecentPlans" })
            if (capabilities.All(c => c.Feature != pending)) capabilities.Add(new(pending, EvidenceAvailability.Failed, "前序步骤未完成，此项未读取。"));
        var result = EvidenceArchive.FitBudget(new(id, identity, request, started, DateTimeOffset.UtcNow, status, capabilities, history, plans, catalog, notices));
        Logger.Event(LogLevel.Debug, "COLLECTION_FINISHED", $"Status={result.Status} HistoryBuckets={result.History.Count} Plans={result.Plans.Count}");
        return result;
    }
}
