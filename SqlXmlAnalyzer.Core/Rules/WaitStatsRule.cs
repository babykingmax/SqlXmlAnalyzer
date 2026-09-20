using System.Xml.Linq;
using SqlXmlAnalyzer.Core.Configuration;

namespace SqlXmlAnalyzer.Core.Rules;

public class WaitStatsRule(WaitDiagnosticThresholds? thresholds = null) : IPlanAnalyzerRule
{
    private readonly WaitDiagnosticThresholds _thresholds = thresholds ?? WaitDiagnosticThresholds.Default;
    public string RuleId => "RULE_036_WAIT_STATS";
    public string Name => "Wait Stats Detection";
    public string Description => "Reports scoped cumulative wait facts with versioned total/count thresholds.";
    public RuleEvaluation Evaluate(RuleAnalysisContext context) => QueryEvidenceRuleEvaluator.Waits(context, false, _thresholds);
    public AnalysisResult? Analyze(XElement relOp, XNamespace ns) => QueryEvidenceRuleEvaluator.Analyze(this, relOp, ns);
}
