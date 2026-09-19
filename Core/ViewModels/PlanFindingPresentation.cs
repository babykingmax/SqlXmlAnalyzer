using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Rules;

namespace SqlXmlAnalyzer.Core.ViewModels;

public enum PlanDetailsKind { None, Statement, Operator, Diagnostic, CheckRun }
public sealed record PlanDetailsSelection(PlanDetailsKind Kind, PlanLocation? Location, string? DiagnosticId = null, string? RunId = null);

internal static class PlanFindingPresentation
{
    public static string ScopeLabel(PlanWorkspaceIssue issue) => issue.Diagnostic?.Scope switch
    {
        RuleScope.Plan => "文档",
        RuleScope.Statement => $"语句 {issue.Location.Statement?.StatementOrdinal.ToString() ?? "待确认"}",
        RuleScope.QueryPlan => $"查询计划 {issue.Location.QueryPlan?.QueryPlanOrdinal.ToString() ?? "待确认"}",
        RuleScope.Operator => issue.HasResolvedOperatorScope && issue.Location.Operator is { } key ? $"Node {key.NodeId ?? "未编号"}" : "算子范围待确认",
        _ => issue.Scope
    };

    public static string ObjectLabel(PlanWorkspaceIssue issue)
    {
        var objects = issue.Diagnostic?.Objects.Select(obj => obj.Identity).Distinct().ToArray() ?? [];
        if (objects.Length > 0) return string.Join("、", objects.Take(2).Select(identity => ShortObject(identity) is { Length: > 0 } label ? label : "对象待确认")) + (objects.Length > 2 ? $" 等 {objects.Length} 个对象" : "");
        if (IsIndexDiagnostic(issue.Diagnostic) && MatchingIndexes(issue) is { Length: 1 } indexes && indexes[0].ObjectIdentity is { } identity)
            return ShortObject(identity);
        var target = issue.Evidence.FirstOrDefault(e => e.Name == "Target")?.Value;
        return string.IsNullOrWhiteSpace(target) ? ScopeLabel(issue) : Brief(target, 100);
    }

    public static string EvidenceSummary(PlanWorkspaceIssue issue)
    {
        var diagnostic = issue.Diagnostic;
        if (diagnostic?.SemanticCode == "INDEX_TARGET_UNRESOLVED") return "目标对象尚未唯一确认；未生成可应用的索引 DDL。";
        if (diagnostic?.SemanticCode == "INDEX_NON_SARGABLE_EXPRESSION")
        {
            var expression = diagnostic.Evidence.FirstOrDefault(evidence => evidence.Name == "Expression")?.Value;
            return string.IsNullOrWhiteSpace(expression) ? Brief(issue.Summary, 180)
                : $"表达式 {Brief(expression, 140)}；语法候选，需核对实际访问路径。";
        }
        if (diagnostic?.SemanticCode == "INDEX_SQL_CANDIDATE")
        {
            var columns = diagnostic.Evidence.Where(e => e.Name.StartsWith("Column[", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(e.Value)).ToArray();
            var keys = columns.Where(e => !e.Name.EndsWith("/INCLUDE", StringComparison.OrdinalIgnoreCase)).Select(e => QuoteColumn(e.Value!));
            var includes = columns.Where(e => e.Name.EndsWith("/INCLUDE", StringComparison.OrdinalIgnoreCase)).Select(e => QuoteColumn(e.Value!));
            var keyText = string.Join("、", keys.Take(3));
            var includeText = string.Join("、", includes.Take(3));
            return (keyText.Length > 0 ? $"建议键列 {keyText}" : "索引候选，需核对列与访问路径")
                + (includeText.Length > 0 ? $"；包含 {includeText}" : "") + "。来源：SQL 语法推导；未验证收益。";
        }
        if (IsIndexDiagnostic(diagnostic))
        {
            var candidates = MatchingIndexes(issue);
            if (candidates.Length == 0) return "索引候选目标或所属范围尚未唯一确认；在索引页核对原始证据。";
            if (candidates.Length > 1) return $"当前范围有 {candidates.Length} 项索引候选；需在索引页分别核对目标与列配置。";
            var candidate = candidates[0];
            var keys = string.Join("、", candidate.KeyColumns.Take(3).Select(column => QuoteColumn(column.Name)));
            var includes = string.Join("、", candidate.IncludeColumns.Take(3).Select(column => QuoteColumn(column.Name)));
            string source = candidate.Source switch
            {
                IndexSuggestionSource.CapturedMissingIndex => "SQL Server 优化器建议",
                IndexSuggestionSource.SqlSyntax => "SQL 语法推导",
                _ => "未确认"
            };
            return $"目标 {ShortObject(candidate.ObjectIdentity!)}；建议键列 {(keys.Length > 0 ? keys : "未提供")}" +
                (includes.Length > 0 ? $"；包含 {includes}" : "") + $"。来源：{source}；未验证收益。";
        }
        return Brief(issue.Summary, 180);
    }

    public static string ShortObject(SqlObjectIdentity identity) => string.Join(".", new[] { identity.Schema, identity.Object }
        .Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => SqlObjectIdentity.Quote(part!)));

    private static bool IsIndexDiagnostic(PlanDiagnostic? diagnostic) =>
        diagnostic?.SemanticCode != "INDEX_NON_SARGABLE_EXPRESSION"
        && diagnostic?.Origins.Any(origin => origin.Metadata.Category == RuleCategory.MissingIndex) == true;

    private static MissingIndexSuggestion[] MatchingIndexes(PlanWorkspaceIssue issue)
    {
        var targets = issue.Diagnostic?.Objects.Select(obj => obj.Identity).Distinct().ToArray() ?? [];
        // Identity equality keeps database, schema, object, and the optional server distinct;
        // an absent part is never treated as a wildcard and local NodeId is never a join key.
        return issue.IndexCandidates.Where(candidate => candidate.Location is { } location
            && location.DocumentId == issue.Location.DocumentId
            && candidate.ObjectIdentity is { Database: not null, Schema: not null, Object: not null } identity
            && (targets.Length == 0 || targets.Contains(identity))
            && (issue.Diagnostic?.Scope switch
            {
                RuleScope.Plan => true,
                RuleScope.Statement => location.Statement == issue.Location.Statement,
                RuleScope.QueryPlan => location.QueryPlan == issue.Location.QueryPlan,
                RuleScope.Operator => issue.HasResolvedOperatorScope && location.QueryPlan == issue.Location.QueryPlan && targets.Contains(identity),
                _ => false
            })).ToArray();
    }

    private static string QuoteColumn(string name) => SqlObjectIdentity.Quote(SqlObjectIdentity.DecodeIdentifier(name) ?? name);

    private static string Brief(string text, int limit)
    {
        var normalized = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length <= limit ? normalized : normalized[..limit] + "…";
    }
}
