using System.Text.Json.Serialization;

namespace SqlXmlAnalyzer.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<PlanVariantRole>))]
public enum PlanVariantRole { Unknown, Dispatcher, Variant }
[JsonConverter(typeof(JsonStringEnumConverter<PlanVariantFeature>))]
public enum PlanVariantFeature { Unknown, Psp, Oppo, PspAndOppo }
[JsonConverter(typeof(JsonStringEnumConverter<PlanVariantRelationshipState>))]
public enum PlanVariantRelationshipState { Complete, DispatcherOnly, VariantOnly, Unconfirmed }

/// <summary>Raw boundaries are displayed as input evidence; they are not assumed to be numeric or executable SQL.</summary>
public sealed record PlanVariantPredicate(string Kind, string? Expression, string? LowBoundary,
    string? HighBoundary, string Source);

public sealed record PlanVariantFacts(PlanLocation Location, PlanVariantRole Role, PlanVariantFeature Feature,
    int? QueryVariantId, string? QueryVariantIdRaw, int? ObjectId, bool HasDispatcher,
    bool HasSystemGeneratedHint, bool HasConflictingEvidence, IReadOnlyList<PlanVariantPredicate> Predicates,
    IReadOnlyList<string> EvidenceNotes)
{
    public string FeatureDisplay => Feature switch
    {
        PlanVariantFeature.Psp => "PSP",
        PlanVariantFeature.Oppo => "OPPO",
        PlanVariantFeature.PspAndOppo => "PSP / OPPO",
        _ => "多计划机制（类型待确认）"
    };
    public string Requirements => Feature switch
    {
        PlanVariantFeature.Psp => "PSP：SQL Server 2022+、兼容级别 160+；还需配置与查询符合条件。离线证据不证明当前服务器配置。",
        PlanVariantFeature.Oppo => "OPPO：SQL Server 2025+、兼容级别 170、OPTIONAL_PARAMETER_OPTIMIZATION 启用；离线证据不证明当前服务器配置。",
        PlanVariantFeature.PspAndOppo => "PSP / OPPO 的引擎版本、兼容级别和配置要求须分别核实；OPPO 要求兼容级别 170。",
        _ => "输入仅包含部分多计划证据；引擎、兼容级别及配置条件待确认。"
    };
}

/// <summary>Verified import metadata. SourceScope must identify the complete database source, not merely its name.</summary>
public sealed record PlanVariantSourceIdentity(PlanStatementKey Statement, string SourceScope, long QueryId, long PlanId);
public sealed record QueryStoreVariantLink(string SourceScope, long ParentQueryId, long DispatcherPlanId, long VariantQueryId);

public sealed record PlanVariantRelationship(PlanVariantRelationshipState State, PlanVariantFacts? Dispatcher,
    IReadOnlyList<PlanVariantFacts> Variants, IReadOnlyList<PlanLocation> NavigationTargets, string Summary,
    IReadOnlyList<string> EvidenceNotes);
