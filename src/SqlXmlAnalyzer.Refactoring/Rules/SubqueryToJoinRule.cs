using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Abstractions;

namespace SqlXmlAnalyzer.Refactoring.Rules;

/// <summary>Offline syntax alone cannot prove a membership-to-join transformation safe.</summary>
public class SubqueryToJoinRule : ISqlRefactorRule
{
    public string RuleId => "REF_RULE_106_SUBQUERY_JOIN";
    public string RuleVersion => "2.0.0";
    public string Name => "IN Subquery Safety Check";
    public string Description => "Preserves IN subqueries until semi-join equivalence and source scope are established.";
    public int Priority => 60;

    public bool CanApply(TSqlFragment fragment, RefactorContext context)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        var finder = new Finder();
        fragment.Accept(finder);
        return finder.Found;
    }

    public RuleResult Apply(TSqlFragment fragment, RefactorContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        // Explicit selection, dry-run and direct calls all use the same safety gate.
        if (CanApply(fragment, context))
            context.SkipUnsafeRewrite(RuleId, "UnprovenInSemiJoinEquivalence",
                "保留 IN 子查询；普通 JOIN 可能放大重复行、改变投影、丢失 TOP 或聚合语义。",
                "需要连接键唯一性、子查询 TOP/排序/聚合、NULL、相关引用、别名作用域及外层投影的等价性证据。");
        return new(fragment, false, null);
    }

    private sealed class Finder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }
        public override void ExplicitVisit(InPredicate node)
        {
            if (node.Subquery != null) Found = true;
            base.ExplicitVisit(node);
        }
    }
}
