using System.Globalization;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Parsers;
using SqlXmlAnalyzer.Core.Rules;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Core.Comparison;

internal sealed record BaselineEvidenceFingerprint(string Hash, bool Comparable);

/// <summary>
/// Fingerprints facts together with the subject to which they belong. Display text,
/// local NodeId values and XML paths are not evidence identities.
/// </summary>
internal static class DiagnosticBaselineEvidence
{
    private static readonly ConditionalWeakTable<PlanDocument, XmlEvidenceCache> XmlCaches = new();
    private static readonly HashSet<string> ParameterFields = new(StringComparer.Ordinal)
        { "ParameterName", "ParameterDataType", "CompiledValue", "RuntimeValue", "ParameterComparison" };
    private static readonly Regex BuiltInType = new(
        @"^(?:tinyint|smallint|int|bigint|bit|decimal|numeric|dec|real|float|char|varchar|nchar|nvarchar|binary|varbinary|uniqueidentifier|date)(?:\(\s*(?:max|[0-9]+)\s*(?:,\s*[0-9]+\s*)?\))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static BaselineEvidenceFingerprint Capture(PlanDiagnostic diagnostic, PlanDocument model,
        Func<PlanLocation, string?> semanticLocation, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var records = new List<string>();
        bool comparable = true;
        var evidence = diagnostic.Evidence.Where(e => e.Name != "SourceScope").ToArray();
        if (evidence.Length == 0)
        {
            // An XML location alone cannot establish that a legacy rule's observations
            // remained unchanged. Prefer exact rule facts; remaining legacy rules use
            // a canonical fingerprint of their source scope, never their display prose.
            comparable = diagnostic.RuleId switch
            {
                "RULE_022_HIGH_COST_OP" => AddHighCostFacts(model, semanticLocation, records, token),
                "RULE_028_STATS_USAGE" => AddStatisticsFacts(diagnostic, model, semanticLocation, records, token),
                _ => AddSourceFacts(diagnostic, model, records, token)
            };
        }
        else
        {
            bool parameters = diagnostic.SemanticCode is "PARAMETER_VALUE_DIFFERENCE"
                or "PARAMETER_SENSITIVITY_CLUE" or "PARAMETER_COMPARISON_UNCERTAIN";
            if (parameters)
                comparable &= AddParameterFacts(diagnostic, model, semanticLocation, records, token);
            foreach (var item in evidence)
            {
                token.ThrowIfCancellationRequested();
                if (parameters && ParameterFields.Contains(item.Name)) continue;
                string? subject = semanticLocation(item.Location);
                comparable &= subject != null;
                records.Add(JsonSerializer.Serialize(new
                {
                    Subject = subject, item.Name, Value = EvidenceValue(item, model, token), item.Unit, item.State, item.Kind, item.Aggregation
                }));
            }
        }
        token.ThrowIfCancellationRequested();
        string serialized = JsonSerializer.Serialize(records.Order(StringComparer.Ordinal));
        return new(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized))), comparable && records.Count > 0);
    }

    private static bool AddParameterFacts(PlanDiagnostic diagnostic, PlanDocument model,
        Func<PlanLocation, string?> semanticLocation, List<string> records, CancellationToken token)
    {
        if (diagnostic.Location.QueryPlan is not { } queryKey || model.GetQueryPlanSource(queryKey) is not { } query)
            return false;
        string? subject = semanticLocation(diagnostic.Location);
        if (subject == null) return false;
        var names = diagnostic.Evidence.Where(e => e.Name == "ParameterName").Select(e => e.Value).ToArray();
        if (names.Length == 0 || names.Any(string.IsNullOrWhiteSpace)
            || names.Distinct(StringComparer.Ordinal).Count() != names.Length) return false;
        var facts = new PlanQueryFactsService().Read(query, diagnostic.Location, token);
        var byName = facts.Parameters.Where(p => p.IdentityState == PlanMetricState.Available && p.Name != null)
            .ToLookup(p => p.Name!, StringComparer.Ordinal);
        foreach (string? name in names)
        {
            token.ThrowIfCancellationRequested();
            var matches = byName[name!].ToArray();
            if (matches.Length != 1) return false;
            var parameter = matches[0];
            records.Add(JsonSerializer.Serialize(new
            {
                Subject = subject, Parameter = parameter.Name,
                // SQL built-in type names and their argument whitespace are insensitive
                // to presentation casing; parameter names and literal data are preserved.
                DataType = NormalizeType(parameter.DataType), parameter.IdentityState, parameter.Comparison,
                Compiled = Value(parameter.CompiledValue), Runtime = Value(parameter.RuntimeValue)
            }));
        }
        return true;
    }

    private static object Value(ParameterValue value) => new
    {
        value.State, value.TypeFamily,
        // Unknown/invalid literals must retain their exact observation. Do not invent
        // equivalence when the type-aware reader could not safely establish it.
        Value = value.CanonicalValue ?? (value.State is ParameterValueState.Missing or ParameterValueState.Null ? null : value.RawValue)
    };

    private static string? NormalizeType(string? value) => value == null || !BuiltInType.IsMatch(value.Trim()) ? value
        : string.Concat(value.Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();

    private static string? EvidenceValue(DiagnosticEvidence item, PlanDocument model, CancellationToken token)
    {
        if (item.Name is "ResidualPredicate" or "SeekPredicate" && item.Location.Operator is { } key
            && model.GetOperatorSource(key) is { } source)
        {
            var predicates = PlanComparisonPredicateEvidence.Read(source, token);
            if (predicates.Complete) return predicates.Signature;
        }
        return item.Value;
    }

    private static bool AddHighCostFacts(PlanDocument model, Func<PlanLocation, string?> semanticLocation,
        List<string> records, CancellationToken token)
    {
        var candidates = model.Operators.Where(o => o.Facts is { } facts
            && facts.OwnCost.IsAvailable && facts.SubtreeCost.IsAvailable)
            .OrderByDescending(o => o.Facts!.OwnCost.Value).ToArray();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        bool comparable = true;
        foreach (var op in candidates.Take(5).Where(o => o.Facts!.OwnCost.Value > 0.005))
        {
            token.ThrowIfCancellationRequested();
            string? subject = semanticLocation(op.Location);
            comparable &= subject != null && identities.Add(subject);
            records.Add(JsonSerializer.Serialize(new
            {
                Subject = subject, op.PhysicalOp,
                OwnCost = op.Facts!.OwnCost.Value!.Value.ToString("R", CultureInfo.InvariantCulture),
                SubtreeCost = op.Facts.SubtreeCost.Value!.Value.ToString("R", CultureInfo.InvariantCulture)
            }));
        }
        return comparable && records.Count > 0;
    }

    private static bool AddStatisticsFacts(PlanDiagnostic diagnostic, PlanDocument model,
        Func<PlanLocation, string?> semanticLocation, List<string> records, CancellationToken token)
    {
        if (diagnostic.Location.QueryPlan is not { } queryKey || model.GetQueryPlanSource(queryKey) is not { } query)
            return false;
        string? subject = semanticLocation(diagnostic.Location);
        if (subject == null) return false;
        var identities = new HashSet<string>(StringComparer.Ordinal);
        bool comparable = true;
        foreach (var stat in StatisticsUsageParser.ParseQueryPlan(query, query.Name.Namespace)
            .Where(s => s.IsStale || s.ModificationCount > 1000 || s.IsLowSampling))
        {
            token.ThrowIfCancellationRequested();
            var identity = new
            {
                Database = SqlObjectIdentity.DecodeIdentifier(stat.Database), Schema = SqlObjectIdentity.DecodeIdentifier(stat.Schema),
                Table = SqlObjectIdentity.DecodeIdentifier(stat.Table), Statistics = SqlObjectIdentity.DecodeIdentifier(stat.Statistics)
            };
            comparable &= identity.Database != null && identity.Schema != null && identity.Table != null
                && identity.Statistics != null && identities.Add(JsonSerializer.Serialize(identity)) && double.IsFinite(stat.SamplingPercent);
            records.Add(JsonSerializer.Serialize(new
            {
                Subject = subject, Statistics = identity, stat.LastUpdate, stat.ModificationCount,
                SamplingPercent = stat.SamplingPercent.ToString("R", CultureInfo.InvariantCulture)
            }));
        }
        return comparable && records.Count > 0;
    }

    private static bool AddSourceFacts(PlanDiagnostic diagnostic, PlanDocument model,
        List<string> records, CancellationToken token)
    {
        var location = diagnostic.Location;
        XElement? source = diagnostic.Scope switch
        {
            RuleScope.Operator when location.Operator != null => model.GetOperatorSource(location.Operator),
            RuleScope.QueryPlan when location.QueryPlan != null => model.GetQueryPlanSource(location.QueryPlan),
            RuleScope.Statement when location.Statement != null => model.GetStatementSource(location.Statement),
            RuleScope.Plan => model.Statements.FirstOrDefault() is { } statement
                ? model.GetStatementSource(statement.Key)?.Document?.Root : null,
            _ => null
        };
        // This legacy QueryPlan rule also inspects its enclosing statement's
        // optimization level and subtree cost. Include that actual read scope.
        if (diagnostic.RuleId == "RULE_019_CACHE_RECOMPILE" && location.Statement is { } statementKey)
            source = model.GetStatementSource(statementKey);
        if (source == null) return false;
        var cache = XmlCaches.GetValue(model, _ => new XmlEvidenceCache());
        records.Add(JsonSerializer.Serialize(new { SourceFacts = cache.Fingerprint(source, token) }));
        return true;
    }

    /// <summary>
    /// Each XML element is hashed at most once per immutable document, so many legacy
    /// diagnostics at overlapping scopes do not repeatedly serialize whole subtrees.
    /// Only digests are retained. Source getters reject mutation before cached access.
    /// </summary>
    private sealed class XmlEvidenceCache
    {
        private readonly ConcurrentDictionary<XElement, string> _hashes = new();
        private static readonly HashSet<string> LocationAttributes = new(StringComparer.Ordinal)
            { "NodeId", "StatementId", "StatementCompId", "StatementText", "QueryHash", "QueryPlanHash" };

        internal string Fingerprint(XElement element, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return _hashes.GetOrAdd(element, source =>
            {
                bool showPlan = source.Name.NamespaceName == InputRecognitionService.ShowPlanNamespace;
                var attributes = source.Attributes().Where(a => !a.IsNamespaceDeclaration
                    && !(showPlan && a.Name.Namespace == XNamespace.None && LocationAttributes.Contains(a.Name.LocalName))
                    && !(showPlan && a.Name.Namespace == XNamespace.None && a.Name.LocalName == "ScalarString"
                        && source.Name.LocalName == "ScalarOperator" && source.HasElements
                        && PlanComparisonPredicateEvidence.HasCompleteExpressions(source, source.Name.Namespace)))
                    .Select(a => new { Name = a.Name.ToString(), Value = AttributeValue(source, a) })
                    .OrderBy(a => a.Name, StringComparer.Ordinal).ToArray();
                IEnumerable<string> children = source.Elements().Select(child => Fingerprint(child, token)).ToArray();
                if (showPlan && source.Name.LocalName is "ParameterList" or "WaitStats" or "OptimizerStatsUsage" or "RunTimeInformation")
                    children = children.Order(StringComparer.Ordinal);
                string serialized = JsonSerializer.Serialize(new
                {
                    Name = source.Name.ToString(), Attributes = attributes, Children = children,
                    // A document-scope legacy diagnostic may observe many statements.
                    // Bind each statement's facts to its SQL, rather than losing that
                    // association when volatile StatementText rendering is excluded.
                    StatementSql = showPlan && PlanDocumentBuilder.IsStatement(source.Name.LocalName)
                        ? SqlFingerprint((string?)source.Attribute("StatementText")) : null,
                    // Showplan values are attributes. Preserve any non-whitespace text
                    // in unknown extensions without treating XML indentation as a fact.
                    Text = source.Nodes().OfType<XText>().Select(t => t.Value).Where(v => !string.IsNullOrWhiteSpace(v)).ToArray()
                });
                token.ThrowIfCancellationRequested();
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)));
            });
        }

        private static string? SqlFingerprint(string? text)
        {
            if (text == null) return null;
            var tokens = new TSql160Parser(true).GetTokenStream(new StringReader(text), out var errors);
            // Malformed SQL cannot be assigned lexical equivalence. Retain its exact
            // observation as a digest; capture marks unresolved SQL identities unmatched.
            string serialized = errors.Count > 0 ? text : JsonSerializer.Serialize(tokens
                .Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                    or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile))
                .Select(t => new
                {
                    Kind = t.TokenType.ToString(),
                    Value = t.TokenType is TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier or TSqlTokenType.Variable
                        || t.TokenType.ToString().EndsWith("Literal", StringComparison.Ordinal) ? t.Text : t.Text.ToUpperInvariant()
                }));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serialized)));
        }

        private static string AttributeValue(XElement element, XAttribute attribute)
        {
            if (attribute.Name.Namespace != XNamespace.None) return attribute.Value;
            if (element.Name.NamespaceName == InputRecognitionService.ShowPlanNamespace
                && element.Name.LocalName == "ColumnReference" && element.Parent?.Name == element.Name.Namespace + "ParameterList")
            {
                if (attribute.Name.LocalName == "ParameterDataType") return NormalizeType(attribute.Value)!;
                if (attribute.Name.LocalName is "ParameterCompiledValue" or "ParameterRuntimeValue")
                    return JsonSerializer.Serialize(Value(ParameterValueNormalizer.Read((string?)element.Attribute("ParameterDataType"), attribute.Value)));
            }
            return attribute.Value;
        }
    }
}
