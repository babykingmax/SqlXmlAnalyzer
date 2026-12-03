using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Abstractions;

namespace SqlXmlAnalyzer.Refactoring.Rules;

/// <summary>Offline syntax alone cannot prove a membership-to-join transformation safe.</summary>
public class ExistsToJoinRule : ISqlRefactorRule
{
    public string RuleId => "REF_RULE_107_EXISTS_JOIN";
    public string RuleVersion => "2.0.0";
    public string Name => "EXISTS Subquery Safety Check";
    public string Description => "Preserves EXISTS/NOT EXISTS until semi/anti-join equivalence is established.";
    public int Priority => 55;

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
            context.SkipUnsafeRewrite(RuleId, "UnprovenExistsJoinEquivalence",
                "保留 EXISTS/NOT EXISTS；普通 JOIN 可能放大重复行，LEFT JOIN 的可空列也不能可靠标识未匹配行。",
                "需要半连接/反半连接、匹配行非空标记、TOP/聚合、相关引用及投影的等价性证据。");
        return new(fragment, false, null);
    }

    private sealed class Finder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }
        public override void ExplicitVisit(ExistsPredicate node)
        {
            Found = true;
            base.ExplicitVisit(node);
        }
    }
}
