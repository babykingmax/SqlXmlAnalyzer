using System.Xml.Linq;

namespace SqlXmlAnalyzer.Core.Rules;

public class ParameterSniffingRule : IPlanAnalyzerRule
{
    public string RuleId => "RULE_003_PARAM_SNIFFING";
    public string Name => "Parameter Sniffing Detection";
    public string Description => "Separates parameter value observations from cardinality-backed sensitivity clues.";
    public RuleEvaluation Evaluate(RuleAnalysisContext context) => QueryEvidenceRuleEvaluator.Parameters(context);
    public AnalysisResult? Analyze(XElement relOp, XNamespace ns) => QueryEvidenceRuleEvaluator.Analyze(this, relOp, ns);
}
