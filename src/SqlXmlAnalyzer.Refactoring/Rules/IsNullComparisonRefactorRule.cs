using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Abstractions;
using NullReplacementSafety = SqlXmlAnalyzer.Core.Refactoring.NullReplacementSafety;

namespace SqlXmlAnalyzer.Refactoring.Rules;

public class IsNullComparisonRefactorRule : ISqlRefactorRule
{
    public string RuleId => "REF_RULE_101_ISNULL_EQUAL";
    public string RuleVersion => "2.0.0";
    public string Name => "NULL Replacement Safety Check";
    public string Description => "Preserves ISNULL/COALESCE comparisons without SQL type and collation evidence.";
    public int Priority => 10;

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
        if (CanApply(fragment, context)) NullReplacementSafety.RecordSkip(context, RuleId);
        return new(fragment, false, null);
    }

    private sealed class Finder : TSqlFragmentVisitor
    {
        public bool Found { get; private set; }
        public override void ExplicitVisit(BooleanComparisonExpression node)
        {
            Found |= NullReplacementSafety.IsReplacement(node.FirstExpression)
                || NullReplacementSafety.IsReplacement(node.SecondExpression);
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(InPredicate node)
        {
            Found |= NullReplacementSafety.IsReplacement(node.Expression);
            base.ExplicitVisit(node);
        }
    }
}
