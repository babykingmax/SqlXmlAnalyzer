using System.Text.Json.Serialization;

namespace SqlXmlAnalyzer.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<ParameterValueState>))]
public enum ParameterValueState { Available, Missing, Invalid, Null }

[JsonConverter(typeof(JsonStringEnumConverter<ParameterComparison>))]
public enum ParameterComparison { Equal, Different, Unknown }

/// <summary>Original SQL literal and a safe, type-aware canonical representation. Null is a SQL NULL, not missing evidence.</summary>
public sealed record ParameterValue(ParameterValueState State, string? RawValue, string? CanonicalValue, string? TypeFamily);

public sealed record PlanParameterFact(string? Name, string? DataType, ParameterValue CompiledValue,
    ParameterValue RuntimeValue, ParameterComparison Comparison, PlanLocation Location)
{
    /// <summary>A comparison requires one named parameter in this QueryPlan, not an anonymous or duplicated identity.</summary>
    public PlanMetricState IdentityState { get; init; } = string.IsNullOrWhiteSpace(Name) ? PlanMetricState.Missing : PlanMetricState.Available;
}

/// <summary>QueryPlan-level waits; totals may overlap between workers and are not wall-clock percentages.</summary>
public sealed record PlanWaitFact(string? WaitType, PlanMetric<decimal> TotalMilliseconds,
    PlanMetric<decimal> WaitCount, PlanLocation Location);

public sealed record PlanQueryFacts(PlanLocation Location, IReadOnlyList<PlanParameterFact> Parameters,
    IReadOnlyList<PlanWaitFact> Waits);
