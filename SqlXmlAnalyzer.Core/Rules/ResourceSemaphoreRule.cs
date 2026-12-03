using System.Xml.Linq;
using SqlXmlAnalyzer.Core.Configuration;

namespace SqlXmlAnalyzer.Core.Rules;

public class ResourceSemaphoreRule(WaitDiagnosticThresholds? thresholds = null) : IPlanAnalyzerRule
{
    private readonly WaitDiagnosticThresholds _thresholds = thresholds ?? WaitDiagnosticThresholds.Default;
    public string RuleId => "RULE_037_RESOURCE_SEMAPHORE";
    public string Name => "Resource Semaphore Wait Detection";
    public string Description => "Reports execution memory grant waits without assuming server exhaustion.";
    public RuleEvaluation Evaluate(RuleAnalysisContext context) => QueryEvidenceRuleEvaluator.Waits(context, true, _thresholds);
    public AnalysisResult? Analyze(XElement relOp, XNamespace ns) => QueryEvidenceRuleEvaluator.Analyze(this, relOp, ns);
}
