using System.Collections.ObjectModel;
using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Rules;

namespace SqlXmlAnalyzer.Core.Services;

/// <summary>Desktop-only ownership projection. It never changes the report or its legacy operator buckets.</summary>
public sealed record OperatorDiagnosticPresentation(
    IReadOnlyList<PlanDiagnostic> OwnedFindings,
    IReadOnlyList<PlanDiagnostic> EvidenceRelatedFindings,
    IReadOnlyList<RuleRun> OwnedCheckRuns)
{
    public static OperatorDiagnosticPresentation Empty { get; } = new([], [], []);
    public IssueSeverity? HighestSeverity => OwnedFindings.Count == 0 ? null : OwnedFindings.Max(item => item.Severity);
    public string StatusSummary => $"本算子检查：Hit {OwnedCheckRuns.Count(r => r.Status == RuleRunStatus.Hit)} / NoHit {OwnedCheckRuns.Count(r => r.Status == RuleRunStatus.NoHit)} / Skipped {OwnedCheckRuns.Count(r => r.Status == RuleRunStatus.Skipped)} / Failed {OwnedCheckRuns.Count(r => r.Status == RuleRunStatus.Failed)}。";
}

public sealed class PlanDiagnosticPresentationIndex
{
    private static readonly ConditionalWeakTable<PlanDiagnosticReport, PlanDiagnosticPresentationIndex> Cache = new();
    private static readonly ConditionalWeakTable<PlanAnalysisModel, FrozenSet<PlanOperatorKey>> ModelKeys = new();
    private readonly IReadOnlyDictionary<PlanOperatorKey, OperatorDiagnosticPresentation> _operators;

    private PlanDiagnosticPresentationIndex(PlanDiagnosticReport report)
    {
        var keys = ModelKeys.GetValue(report.Context.Model, model => model.Operators.Select(op => op.Key).ToFrozenSet());
        bool Valid(PlanOperatorKey? key) => key != null && keys.Contains(key);
        var owned = report.Diagnostics.Where(d => d.Scope == RuleScope.Operator && Valid(d.Location.Operator))
            .ToLookup(d => d.Location.Operator!);
        var related = report.Diagnostics.SelectMany(d => d.Evidence.Select(e => e.Location.Operator)
                .Where(Valid).Distinct().Where(key => d.Scope != RuleScope.Operator || d.Location.Operator != key)
                .Select(key => (Key: key!, Diagnostic: d)))
            .ToLookup(item => item.Key, item => item.Diagnostic);
        var runs = report.Runs.Where(r => r.Metadata.Scope == RuleScope.Operator && Valid(r.Location.Operator)
                && r.ReasonCode != "RULE_OUTSIDE_SCOPE")
            .ToLookup(r => r.Location.Operator!);
        // Compatibility callers can pass a report for a single operator. Reuse the
        // immutable model's identity set and avoid allocating empty entries for its siblings.
        var populatedKeys = owned.Select(group => group.Key).Concat(related.Select(group => group.Key))
            .Concat(runs.Select(group => group.Key)).Distinct();
        _operators = new ReadOnlyDictionary<PlanOperatorKey, OperatorDiagnosticPresentation>(populatedKeys.ToDictionary(key => key,
            key => new OperatorDiagnosticPresentation(Array.AsReadOnly(owned[key].ToArray()),
                Array.AsReadOnly(related[key].DistinctBy(d => d.DiagnosticId).ToArray()), Array.AsReadOnly(runs[key].ToArray()))));
    }

    public static PlanDiagnosticPresentationIndex For(PlanDiagnosticReport report) => Cache.GetValue(report, source => new(source));
    public OperatorDiagnosticPresentation ForOperator(PlanOperatorKey? key) => key != null && _operators.TryGetValue(key, out var value)
        ? value : OperatorDiagnosticPresentation.Empty;
}
