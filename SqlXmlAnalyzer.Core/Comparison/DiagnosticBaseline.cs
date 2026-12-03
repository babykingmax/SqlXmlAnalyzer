using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Rules;
using SqlXmlAnalyzer.Core.Services;
namespace SqlXmlAnalyzer.Core.Comparison;

public sealed record BaselineEntry(string Fingerprint, string SemanticCode, string Location,
    [property: JsonConverter(typeof(JsonStringEnumConverter<IssueSeverity>))] IssueSeverity Severity,
    string EvidenceHash, bool Matchable = true);
public sealed record DiagnosticBaseline(string SchemaVersion, string ConfigurationFingerprint,
    IReadOnlyDictionary<string, string> RuleVersions, IReadOnlyList<BaselineEntry> Entries, bool Complete = true)
{
    public const string CurrentVersion = "ENH-A04/2.0";
}
public sealed record BaselineChange(string Kind, BaselineEntry? Before, BaselineEntry? After, bool Blocks = false);
public sealed record BaselineComparison(string SchemaVersion, bool Complete, int ExitCode,
    IReadOnlyList<string> Reasons, IReadOnlyList<BaselineChange> Changes);
public static class DiagnosticBaselineComparer
{
    public static BaselineComparison Compare(DiagnosticBaseline baseline, DiagnosticBaseline candidate,
        IssueSeverity? failOn = IssueSeverity.Warning, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Validate(baseline); Validate(candidate);
        if (failOn is { } threshold && !Enum.IsDefined(threshold)) throw new ArgumentException("BASELINE_GATE_INVALID");
        var reasons = new List<string>();
        if (baseline.ConfigurationFingerprint != candidate.ConfigurationFingerprint) reasons.Add("CONFIGURATION_MISMATCH");
        if (!baseline.RuleVersions.OrderBy(p => p.Key, StringComparer.Ordinal).SequenceEqual(candidate.RuleVersions.OrderBy(p => p.Key, StringComparer.Ordinal)))
            reasons.Add("RULE_VERSION_MISMATCH");
        if (!baseline.Complete || !candidate.Complete) reasons.Add("ANALYSIS_INCOMPLETE");
        if (reasons.Count > 0) return new(DiagnosticBaseline.CurrentVersion, false, 2, reasons, []);
        var before = baseline.Entries.ToLookup(e => e.Fingerprint, StringComparer.Ordinal);
        var after = candidate.Entries.ToLookup(e => e.Fingerprint, StringComparer.Ordinal);
        var changes = new List<BaselineChange>();
        foreach (string key in before.Select(g => g.Key).Union(after.Select(g => g.Key)).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var left = before[key].ToArray(); var right = after[key].ToArray();
            if (left.Length > 1 || right.Length > 1 || left.Concat(right).Any(e => !e.Matchable))
            {
                foreach (var entry in left) changes.Add(new("Unmatched", entry, null));
                foreach (var entry in right) changes.Add(new("Unmatched", null, entry));
                continue;
            }
            var a = left.FirstOrDefault(); var b = right.FirstOrDefault();
            string kind = a == null ? "Added" : b == null ? "Resolved" : a.Severity != b.Severity ? "SeverityChanged"
                : a.EvidenceHash != b.EvidenceHash ? "EvidenceChanged" : "Unchanged";
            changes.Add(new(kind, a, b));
        }
        bool complete = changes.All(c => c.Kind != "Unmatched");
        if (!complete) reasons.Add("AMBIGUOUS_DIAGNOSTIC_IDENTITY");
        changes = changes.Select(c => c with { Blocks = failOn != null && c.After?.Severity >= failOn &&
            (c.Kind == "Added" || c.Kind == "SeverityChanged" && c.After.Severity > c.Before!.Severity) }).ToList();
        bool blocks = changes.Any(c => c.Blocks);
        return new(DiagnosticBaseline.CurrentVersion, complete, !complete ? 2 : blocks ? 1 : 0, reasons, changes);
    }

    public static void Validate(DiagnosticBaseline value)
    {
        if (value != null && value.SchemaVersion != DiagnosticBaseline.CurrentVersion)
            throw new InvalidDataException("BASELINE_SCHEMA_MISMATCH: 基线身份／证据指纹版本不兼容，请从原始计划重新生成快照。");
        if (value == null || !HashValid(value.ConfigurationFingerprint)
            || value.RuleVersions == null || value.RuleVersions.Count > 4096 || value.RuleVersions.Any(p => string.IsNullOrWhiteSpace(p.Key) || string.IsNullOrWhiteSpace(p.Value))
            || value.Entries == null || value.Entries.Count > 50000 || value.Entries.Any(e => e == null || !HashValid(e.Fingerprint)
                || !HashValid(e.EvidenceHash) || !Enum.IsDefined(e.Severity) || string.IsNullOrWhiteSpace(e.SemanticCode) || e.Location == null))
            throw new InvalidDataException("BASELINE_SNAPSHOT_INVALID: 不支持或不完整的诊断基线。");
    }
    private static bool HashValid(string? value) => value?.Length == 64 && value.All(Uri.IsHexDigit);
}

public sealed record BaselineCapture(string SourceKey, XDocument Document, PlanDocument Model, PlanDiagnosticReport Report);

/// <summary>Semantic diagnostic identity, separate from volatile document hashes and local NodeId values.</summary>
public static class DiagnosticBaselineCapture
{
    public static DiagnosticBaseline Create(IEnumerable<BaselineCapture> captures, string configurationFingerprint,
        IReadOnlyDictionary<string, string> versions, CancellationToken token = default)
    {
        var entries = new List<BaselineEntry>();
        bool complete = true;
        foreach (var capture in captures)
        {
            token.ThrowIfCancellationRequested();
            if (!capture.Model.IsCurrentSource(capture.Document) || capture.Report.DocumentId != capture.Model.Envelope.DocumentId)
                throw new InvalidDataException("BASELINE_SOURCE_MISMATCH");
            var statements = PlanComparisonEvidence.Read(capture.Document, capture.Model, cancellationToken: token);
            var variants = new PlanVariantFactsService().Read(capture.Model, token).ToDictionary(f => f.Location.Statement!);
            var sql = statements.ToDictionary(s => s.Statement.Key, s => SqlIdentity(s.Statement.Text));
            var duplicateSql = sql.Values.Where(s => s != null).GroupBy(s => s!).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            // No diagnostics from an empty/unidentified QueryPlan is not evidence of
            // a clean plan. Validate analyzable scopes even when every rule is skipped.
            complete &= capture.Model.QueryPlans.Count > 0 && statements.Count > 0
                && statements.Where(s => s.Queries.Count > 0).All(s => sql[s.Statement.Key] != null
                    && s.Queries.All(q => q.Plan.Operators.Count > 0));
            // Read each operator once; many diagnostics can share the same QueryPlan.
            var predicates = capture.Model.Operators.ToDictionary(o => o.Key,
                o => PlanComparisonPredicateEvidence.Read(capture.Model.GetOperatorSource(o.Key)!, token).Signature);
            var localSignatures = capture.Model.Operators.ToDictionary(o => o.Key, o => JsonSerializer.Serialize(new
            {
                o.PhysicalOp, o.LogicalOp,
                Objects = o.Objects.Select(item => new { item.Identity, item.Index, item.Alias })
                    .OrderBy(item => JsonSerializer.Serialize(item), StringComparer.Ordinal),
                Predicate = predicates[o.Key]
            }));
            var signatureCounts = statements.SelectMany(s => s.Queries).ToDictionary(q => q.Plan.Key,
                q => q.Plan.Operators.GroupBy(o => localSignatures[o.Key], StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal));
            var queryPredicates = statements.SelectMany(s => s.Queries).ToDictionary(q => q.Plan.Key,
                q => q.Plan.Operators.Select(o => predicates[o.Key]).Order(StringComparer.Ordinal).ToArray());
            var statementIndex = statements.ToDictionary(s => s.Statement.Key);
            var queryIndex = statements.SelectMany(s => s.Queries).ToDictionary(q => q.Plan.Key);
            var locationIdentities = new Dictionary<PlanLocation, (string Signature, bool Matchable)>();
            string? VariantIdentity(PlanStatementKey key) => variants.TryGetValue(key, out var variant)
                ? JsonSerializer.Serialize(new { variant.Role, variant.Feature, variant.QueryVariantId, variant.ObjectId }) : null;
            bool VariantMatchable(PlanStatementKey key) => !variants.TryGetValue(key, out var variant)
                || variant.Role != PlanVariantRole.Unknown && !variant.HasConflictingEvidence;
            (string Signature, bool Matchable) ResolveIdentity(PlanLocation location)
            {
                token.ThrowIfCancellationRequested();
                if (locationIdentities.TryGetValue(location, out var cached)) return cached;
                var statement = location.Statement == null ? null : statementIndex.GetValueOrDefault(location.Statement);
                var query = location.QueryPlan == null ? null : queryIndex.GetValueOrDefault(location.QueryPlan);
                if (location.DocumentId != capture.Model.Envelope.DocumentId
                    || location.Statement != null && (statement == null || location.Batch != location.Statement.Batch)
                    || location.QueryPlan != null && (query == null || location.QueryPlan.Statement != location.Statement)
                    || location.Operator != null && (location.Operator.QueryPlan != location.QueryPlan || !localSignatures.ContainsKey(location.Operator))
                    || location.Statement == null && location.Batch != null)
                    return ("", false);
                string? signature = statement == null ? Digest(JsonSerializer.Serialize(sql.Values.Order(StringComparer.Ordinal))) : sql[statement.Statement.Key];
                bool matchable = signature != null && (statement == null ? sql.Count > 0 && sql.Values.All(s => s != null) : !duplicateSql.Contains(signature));
                string detail = location.Operator != null ? "Operator" : query != null ? "QueryPlan" : statement != null ? "Statement" : "Plan";
                if (statement != null)
                {
                    detail += VariantIdentity(statement.Statement.Key);
                    matchable &= VariantMatchable(statement.Statement.Key);
                }
                if (query == null)
                {
                    var scopeStatements = statement == null ? statements : [statement];
                    // Bind each role/variant to its own SQL and queries. A flat set of
                    // variant IDs would lose this association when statements exchange IDs.
                    detail += JsonSerializer.Serialize(scopeStatements.Select(s => JsonSerializer.Serialize(new
                    {
                        Sql = sql[s.Statement.Key], Variant = VariantIdentity(s.Statement.Key),
                        Queries = s.Queries.Select(q => JsonSerializer.Serialize(new { q.Objects, Predicates = queryPredicates[q.Plan.Key] }))
                            .Order(StringComparer.Ordinal).ToArray()
                    })).Order(StringComparer.Ordinal));
                    matchable &= scopeStatements.All(s => VariantMatchable(s.Statement.Key)
                        && s.Queries.All(q => q.HasCompleteObjectIdentity));
                }
                if (query != null)
                {
                    detail += ":" + query.Objects;
                    matchable &= query.HasCompleteObjectIdentity;
                    detail += JsonSerializer.Serialize(queryPredicates[query.Plan.Key]);
                    detail += ":variant=" + (string?)query.Source.Attribute("QueryVariantID")
                        + ":dispatcher=" + query.Source.Elements(query.Source.Name.Namespace + "Dispatcher").Any();
                    // Multiple QueryPlans need structural identity; never join unrelated variants by SQL alone.
                    if (statement!.Queries.Count > 1) { detail += ":" + query.Structure; matchable &= statement.Queries.Count(q => q.Structure == query.Structure) == 1; }
                    if (location.Operator is { } op)
                    {
                        string local = localSignatures[op];
                        detail += ":" + local;
                        matchable &= !query.IncompletePredicateOperators.Contains(op) && !query.IncompleteStructureOperators.Contains(op)
                            && signatureCounts[query.Plan.Key][local] == 1;
                    }
                }
                var resolved = (Digest(JsonSerializer.Serialize(new { Sql = signature, Detail = detail })), matchable);
                locationIdentities.Add(location, resolved);
                return resolved;
            }
            string? SemanticLocation(PlanLocation location)
            {
                var identity = ResolveIdentity(location);
                return identity.Matchable ? identity.Signature : null;
            }
            complete &= capture.Report.Runs.All(r => r.Status != RuleRunStatus.Failed);
            foreach (var diagnostic in capture.Report.Diagnostics)
            {
                token.ThrowIfCancellationRequested();
                if (diagnostic.Scope != RuleScope.Plan && diagnostic.Location.Statement == null ||
                    diagnostic.Scope is RuleScope.QueryPlan or RuleScope.Operator && diagnostic.Location.QueryPlan == null ||
                    diagnostic.Scope == RuleScope.Operator && diagnostic.Location.Operator == null)
                    throw new InvalidDataException("BASELINE_LOCATION_UNRESOLVED");
                var scope = ResolveIdentity(diagnostic.Location);
                string detail = scope.Signature;
                bool matchable = scope.Matchable;
                // One query may report several wait kinds. Their measured totals are evidence,
                // but the wait kind is part of identity and must not collapse distinct diagnostics.
                if (diagnostic.SemanticCode is "QUERY_WAIT_OBSERVED" or "QUERY_MEMORY_GRANT_WAIT")
                {
                    var waitTypes = diagnostic.Evidence.Where(e => e.Name == "WaitType").Select(e => e.Value).ToArray();
                    matchable &= waitTypes.Length == 1 && !string.IsNullOrWhiteSpace(waitTypes[0]);
                    detail += ":wait=" + (waitTypes.Length == 1 ? waitTypes[0]?.ToUpperInvariant() : null);
                }
                string identity = Digest(JsonSerializer.Serialize(new { capture.SourceKey, diagnostic.SemanticCode, Detail = detail }));
                var evidence = DiagnosticBaselineEvidence.Capture(diagnostic, capture.Model, SemanticLocation, token);
                matchable &= evidence.Comparable;
                entries.Add(new(identity, diagnostic.SemanticCode, capture.SourceKey + ":" + diagnostic.Location.DisplayScope,
                    diagnostic.Severity, evidence.Hash, matchable));
                if (entries.Count > 50000) throw new InvalidDataException("BASELINE_ENTRY_BUDGET: 诊断基线超过 50000 项。");
            }
        }
        return new(DiagnosticBaseline.CurrentVersion, configurationFingerprint, versions, entries, complete);
    }

    private static string? SqlIdentity(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var tokens = new TSql160Parser(true).GetTokenStream(new StringReader(text), out var errors);
        if (errors.Count != 0) return null;
        return Digest(JsonSerializer.Serialize(tokens.Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
            or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile)).Select(t => new
            {
                Kind = t.TokenType.ToString(),
                Value = t.TokenType is TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier or TSqlTokenType.Variable
                    || t.TokenType.ToString().EndsWith("Literal", StringComparison.Ordinal) ? t.Text : t.Text.ToUpperInvariant()
            })));
    }
    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
