using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlXmlAnalyzer.Application.Collection;

public enum EvidenceAvailability { Available, PermissionDenied, Unsupported, NotEnabled, Missing, Failed, NotRequested }
public enum CaptureStatus { Completed, Partial, Failed, Canceled }
public sealed record EvidenceCapability(string Feature, EvidenceAvailability Availability, string Detail);
public sealed record DatabaseIdentity(Guid ProfileId, string Server, string Database, int DatabaseId,
    string? DatabaseGuid, string? ReplicaId, string EngineVersion, int CompatibilityLevel, DateTimeOffset ObservedUtc);

// Deliberately not part of the archive. A password is scoped to a single request.
public sealed class EvidenceConnection
{
    public Guid ProfileId { get; init; } = Guid.NewGuid();
    public string Server { get; init; } = "";
    public string Database { get; init; } = "";
    public bool IntegratedSecurity { get; init; } = true;
    public bool TrustServerCertificate { get; init; }
    public string UserName { get; init; } = "";
    [JsonIgnore] public string Password { get; init; } = "";
    public override string ToString() => "EvidenceConnection (credentials omitted)";
}

public sealed record CollectionRequest(DateTimeOffset FromUtc, DateTimeOffset ToUtc)
{
    public bool History { get; init; } = true;
    public bool RecentPlans { get; init; } = true;
    public string? Schema { get; init; }
    public string? Table { get; init; }
    public int MaxQueries { get; init; } = 100;
    public int QueryTimeoutSeconds { get; init; } = 30;
    public int TotalTimeoutSeconds { get; init; } = 120;
    public long MaxBytes { get; init; } = 64 * 1024 * 1024;
    public int MaxRows { get; init; } = 10000;
    public void Validate()
    {
        if (ToUtc <= FromUtc || ToUtc - FromUtc > TimeSpan.FromHours(24)
            || MaxQueries is < 1 or > 100 || QueryTimeoutSeconds is < 1 or > 30
            || TotalTimeoutSeconds is < 1 or > 600 || MaxBytes is < 16384 or > 64 * 1024 * 1024
            || MaxRows is < 1 or > 100000
            || string.IsNullOrWhiteSpace(Schema) != string.IsNullOrWhiteSpace(Table)
            || Schema?.Length > 128 || Table?.Length > 128)
            throw new InvalidDataException("采集范围或预算无效：窗口最多 24 小时，查询最多 100 个。");
    }
}

public sealed record EvidenceRow(Dictionary<string, JsonElement> Values)
{
    public string? Text(string name) => Values.TryGetValue(name, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : null;
    public long Number(string name) => Values.TryGetValue(name, out var v) && v.ValueKind != JsonValueKind.Null ? v.GetInt64() : 0;
    public decimal Decimal(string name) => Values[name].GetDecimal();
    public bool Flag(string name) => Values.TryGetValue(name, out var v) && v.ValueKind != JsonValueKind.Null && (v.ValueKind == JsonValueKind.True || v.ToString() == "1");
    public DateTimeOffset Time(string name) => Values[name].GetDateTimeOffset();
    public static EvidenceRow From(params (string Name, object? Value)[] fields) => new(fields.ToDictionary(f => f.Name, f => JsonSerializer.SerializeToElement(f.Value)));
}
public sealed record QueryHistoryBucket(long QueryId, long PlanId, long ContextSettingsId, string? QueryHash,
    long IntervalId, int ExecutionType, long? ReplicaGroupId, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
    long Executions, decimal? MeanDurationUs, decimal? TotalCpuUs, decimal? TotalLogicalReadsPages)
{
    public decimal? MeanDurationMs => MeanDurationUs / 1000m;
    public string Source => "QueryStoreAggregates";
    public string Key => $"{QueryId}/{PlanId}/{IntervalId}/{ExecutionType}/{ReplicaGroupId}";
}
public sealed record CapturedPlan(string Key, long? QueryId, long? PlanId, string Source,
    DateTimeOffset CollectedUtc, string Xml, string? QueryText);
public sealed record CatalogSnapshot(DateTimeOffset CollectedUtc, string Schema, string Table, int ObjectId,
    bool CompleteVisibility, IReadOnlyList<EvidenceRow> Columns, IReadOnlyList<EvidenceRow> Indexes,
    IReadOnlyList<EvidenceRow> Statistics, IReadOnlyList<EvidenceRow> Histogram);
public sealed record EvidenceCapture(Guid CaptureId, DatabaseIdentity? Database, CollectionRequest Request,
    DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc, CaptureStatus Status,
    IReadOnlyList<EvidenceCapability> Capabilities, IReadOnlyList<QueryHistoryBucket> History,
    IReadOnlyList<CapturedPlan> Plans, CatalogSnapshot? Catalog, IReadOnlyList<string> Notices)
{
    public int FormatVersion { get; init; } = 1;
    public string CollectorVersion { get; init; } = "ENH-B/1";
}

public interface ISqlServerEvidenceCollector
{
    Task<EvidenceCapture> CollectAsync(EvidenceConnection connection, CollectionRequest request, CancellationToken cancellationToken);
}
