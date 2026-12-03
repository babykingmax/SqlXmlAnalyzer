using FluentAssertions;
using System.IO;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Configuration;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Rules;
using SqlXmlAnalyzer.Core.Services;
using Xunit;

namespace SqlXmlAnalyzer.Tests.Rules;

public sealed class OfflineParameterWaitRuleTests
{
    [Fact]
    public void ParameterDifference_HealthyCardinalityAndStaleStatistics_IsOnlyInformation()
    {
        var result = Run(Parameter("(1)", "(2)") + Rows(100, 100) +
            "<OptimizerStatsUsage><StatisticsInfo Table='T' Statistics='S' LastUpdate='2000-01-01' ModificationCount='999999'/></OptimizerStatsUsage>",
            new ParameterSniffingRule());
        result.Diagnostics.Should().ContainSingle().Which.Severity.Should().Be(IssueSeverity.Info);
        result.Diagnostics.Single().Recommendations.Should().NotContain(s => s.Contains("RECOMPILE"));
        result.Diagnostics.Single().NodeId.Should().BeNull();
    }

    [Fact]
    public void ParameterDifference_WithComparableDeviation_IsClueNotCausality()
    {
        var diagnostic = Run(Parameter("(1)", "(2)") + Rows(10, 10000), new ParameterSniffingRule()).Diagnostics.Single();
        diagnostic.Title.Should().Contain("线索");
        diagnostic.Severity.Should().Be(IssueSeverity.Warning);
        diagnostic.Hypotheses.Should().Contain(s => s.Contains("不能"));
        diagnostic.Evidence.Should().Contain(e => e.Name == "RowsPerExecution" && e.Location.Operator != null);
    }

    [Fact]
    public void ParameterDifference_WithoutRuntimeValue_IsSkipped()
    {
        var report = Run("<ParameterList><ColumnReference Column='@p' ParameterDataType='int' ParameterCompiledValue='(1)'/></ParameterList>" + Rows(1, 100), new ParameterSniffingRule());
        report.Runs.Single().ReasonCode.Should().Be("RULE_MISSING_EVIDENCE");
        report.Diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParameterIdentityUnavailable_DoesNotBecomeDifferenceOrSensitivity(bool duplicate)
    {
        string parameters = duplicate ? Parameter("1", "2") + Parameter("3", "4")
            : "<ParameterList><ColumnReference ParameterDataType='int' ParameterCompiledValue='1' ParameterRuntimeValue='2'/></ParameterList>";
        var report = Run(parameters + Rows(1, 10000), new ParameterSniffingRule(), new ParameterSniffingDocRule());
        report.Diagnostics.Should().BeEmpty();
        report.Runs.Should().OnlyContain(r => r.Status == RuleRunStatus.Skipped && r.ReasonCode == "RULE_MISSING_EVIDENCE");
    }

    [Fact]
    public void ParameterEquivalentRepresentations_DoNotProduceDifference()
    {
        Run(Parameter("(01)", "1") + Rows(1, 1), new ParameterSniffingRule()).Diagnostics.Should().BeEmpty();
    }

    [Fact]
    public void ParameterRules_MergeSameEvidenceKeepingBothOrigins()
    {
        var report = Run(Parameter("1", "2") + Rows(1, 1), new ParameterSniffingRule(), new ParameterSniffingDocRule());
        report.Diagnostics.Should().ContainSingle().Which.Origins.Should().HaveCount(2);
    }

    [Fact]
    public void Waits_AreScopedToQueryPlanAndRetainMissingCountsAndUnknownType()
    {
        var document = SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap(
            Statement("<WaitStats><Wait WaitType='FUTURE_WAIT_X' WaitTimeMs='500'/></WaitStats>" + Rows(1, 1)) + Statement(Rows(1, 1))));
        var engine = new RuleEngine(configuration: RuleConfigurationDocument.Defaults);
        engine.RegisterRule(new WaitStatsRule());
        var report = engine.AnalyzePlanDetailed(document, document.Root!.Name.Namespace);
        report.Runs.Should().HaveCount(2);
        var diagnostic = report.Diagnostics.Should().ContainSingle().Subject;
        diagnostic.Location.QueryPlan.Should().NotBeNull();
        diagnostic.Location.Operator.Should().BeNull();
        diagnostic.NodeId.Should().BeNull();
        diagnostic.Severity.Should().Be(IssueSeverity.Info);
        diagnostic.Evidence.Should().Contain(e => e.Name == "WaitCount" && e.Value == null);
        diagnostic.Evidence.Should().Contain(e => e.Name == "WaitType" && e.Value == "FUTURE_WAIT_X");
    }

    [Theory]
    [InlineData("500", "100", IssueSeverity.Info)]
    [InlineData("5000", "1", IssueSeverity.Info)]
    [InlineData("5000", "20", IssueSeverity.Warning)]
    public void WaitWarning_RequiresBothConfiguredTotalAndCount(string total, string count, IssueSeverity expected)
    {
        var result = Run($"<WaitStats><Wait WaitType='PAGEIOLATCH_SH' WaitTimeMs='{total}' WaitCount='{count}'/></WaitStats>" + Rows(1, 1), new WaitStatsRule());
        result.Diagnostics.Single().Severity.Should().Be(expected);
        result.Diagnostics.Single().Evidence.Should().Contain(e => e.Name == "ThresholdVersion");
        result.Diagnostics.Single().Limitations.Should().Contain(e => e.Contains("墙钟"));
    }

    [Fact]
    public void ResourceSemaphoreCompile_IsNotExecutionMemoryGrantWaiting()
    {
        var result = Run("<WaitStats><Wait WaitType='RESOURCE_SEMAPHORE_QUERY_COMPILE' WaitTimeMs='10000' WaitCount='50'/></WaitStats>" + Rows(1, 1), new ResourceSemaphoreRule(), new WaitStatsRule());
        result.Diagnostics.Should().ContainSingle().Which.RuleId.Should().Be("RULE_036_WAIT_STATS");
    }

    [Fact]
    public void WaitThresholdConfiguration_ChangesBehaviorAndFingerprint()
    {
        var configuration = RuleConfigurationDocument.Parse("{\"WaitDiagnosticThresholds\":{\"Version\":\"1.0\",\"WarningTotalMilliseconds\":10000,\"WarningWaitCount\":50},\"Rules\":[]}");
        configuration.Fingerprint.Should().NotBe(RuleConfigurationDocument.Defaults.Fingerprint);
        var engine = new RuleEngine(configuration: configuration);
        engine.RegisterDefaultRules();
        var document = SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap(Statement("<WaitStats><Wait WaitType='LCK_M_S' WaitTimeMs='5000' WaitCount='20'/></WaitStats>" + Rows(1, 1))));
        engine.AnalyzePlanDetailed(document, document.Root!.Name.Namespace).Diagnostics.Single(d => d.RuleId == "RULE_036_WAIT_STATS").Severity.Should().Be(IssueSeverity.Info);
    }

    [Theory]
    [InlineData("{\"Version\":\"2.0\"}")]
    [InlineData("{\"WarningTotalMilliseconds\":-1}")]
    [InlineData("{\"WarningWaitCount\":1.5}")]
    public void InvalidWaitThresholds_AreRejected(string value)
    {
        Action parse = () => RuleConfigurationDocument.Parse("{\"WaitDiagnosticThresholds\":" + value + "}");
        parse.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void MissingWaitTotal_RemainsMissingInsteadOfZeroOrCritical()
    {
        var diagnostic = Run("<WaitStats><Wait WaitType='RESOURCE_SEMAPHORE' WaitCount='20'/></WaitStats>" + Rows(1, 1), new ResourceSemaphoreRule())
            .Diagnostics.Single();
        diagnostic.Severity.Should().Be(IssueSeverity.Info);
        diagnostic.Evidence.Should().Contain(e => e.Name == "TotalMilliseconds" && e.Value == null && e.State == PlanMetricState.Missing);
        diagnostic.Summary.Should().Contain("N/A");
    }

    [Fact]
    public void ExistingConfigurationAliasesAndSeverityOverrides_StillApply()
    {
        var configuration = RuleConfigurationDocument.Parse("{\"Rules\":[{\"RuleId\":\"RULE_016_WAIT_STATS\",\"Enabled\":false},{\"RuleId\":\"RULE_017_RESOURCE_SEMAPHORE\",\"SeverityOverride\":\"Warning\"}]}");
        var engine = new RuleEngine(configuration: configuration);
        engine.RegisterDefaultRules();
        var document = SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap(Statement("<WaitStats><Wait WaitType='RESOURCE_SEMAPHORE' WaitTimeMs='1' WaitCount='1'/></WaitStats>" + Rows(1, 1))));
        var report = engine.AnalyzePlanDetailed(document, document.Root!.Name.Namespace);
        report.Runs.Single(r => r.RuleId == "RULE_036_WAIT_STATS").Status.Should().Be(RuleRunStatus.Skipped);
        report.Diagnostics.Single(d => d.RuleId == "RULE_037_RESOURCE_SEMAPHORE").Severity.Should().Be(IssueSeverity.Warning);
    }

    [Fact]
    public void ThresholdSnapshot_RoundTripsWithUnknownConfigurationAndEdits()
    {
        var configuration = RuleConfigurationDocument.Parse("{\"custom\":{\"retained\":42},\"WaitDiagnosticThresholds\":{\"WarningTotalMilliseconds\":5000,\"WarningWaitCount\":20},\"Rules\":[]}");
        var updated = configuration.WithSettings([new("RULE_003_PARAM_SNIFFING", false, null)]).WithCurrentSchema();
        updated.Json.Should().Contain("retained");
        updated.WaitThresholds.Should().Be(configuration.WaitThresholds);
        var engine = new RuleEngine(configuration: updated);
        engine.RegisterDefaultRules();
        var document = SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap(Statement(Rows(1, 1))));
        var report = engine.AnalyzePlanDetailed(document, document.Root!.Name.Namespace);
        report.WaitThresholds.Should().Be(updated.WaitThresholds);
        RuleConfigurationDocument.ComputeFingerprint(report.Configuration.Values, report.WaitThresholds).Should().Be(updated.Fingerprint);
    }

    [Fact]
    public void CancelledEvaluation_PropagatesCancellation()
    {
        using var cancellation = new System.Threading.CancellationTokenSource();
        cancellation.Cancel();
        var document = SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap(Statement(Parameter("1", "2") + Rows(1, 1000))));
        var engine = new RuleEngine(configuration: RuleConfigurationDocument.Defaults);
        engine.RegisterRule(new ParameterSniffingRule());
        Action analyze = () => engine.AnalyzePlanDetailed(document, document.Root!.Name.Namespace, cancellationToken: cancellation.Token);
        analyze.Should().Throw<OperationCanceledException>();
    }

    private static string Parameter(string compiled, string runtime) => $"<ParameterList><ColumnReference Column='@p' ParameterDataType='int' ParameterCompiledValue='{compiled}' ParameterRuntimeValue='{runtime}'/></ParameterList>";
    private static string Rows(int estimate, int actual) => $"<RelOp NodeId='0' EstimateRows='{estimate}'><RunTimeInformation><RunTimeCountersPerThread Thread='0' ActualRows='{actual}' ActualExecutions='1'/></RunTimeInformation></RelOp>";
    private static string Statement(string content) => $"<StmtSimple StatementText='SELECT @p'><QueryPlan>{content}</QueryPlan></StmtSimple>";
    private static PlanDiagnosticReport Run(string content, params IPlanAnalyzerRule[] rules)
    {
        var document = SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap(Statement(content)));
        var engine = new RuleEngine(configuration: RuleConfigurationDocument.Defaults);
        foreach (var rule in rules) engine.RegisterRule(rule);
        return engine.AnalyzePlanDetailed(document, document.Root!.Name.Namespace);
    }
}
