using System.Xml.Linq;

namespace SqlXmlAnalyzer.Core.Rules;

/// <summary>Retained configuration ID; evaluates the same QueryPlan evidence as RULE_003.</summary>
public class ParameterSniffingDocRule : IPlanAnalyzerRule
{
    public string RuleId => "RULE_027_PARAM_SNIFFING_DOC";
    public string Name => "Parameter Sniffing Document Rule";
    public string Description => "Preserves the legacy rule owner while reporting scoped parameter evidence.";
    public RuleEvaluation Evaluate(RuleAnalysisContext context) => QueryEvidenceRuleEvaluator.Parameters(context);
    public AnalysisResult? Analyze(XElement relOp, XNamespace ns) => QueryEvidenceRuleEvaluator.Analyze(this, relOp, ns);
}
