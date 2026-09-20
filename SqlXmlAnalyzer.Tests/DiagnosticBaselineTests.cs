using FluentAssertions;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Comparison;
using SqlXmlAnalyzer.Core.Configuration;
using SqlXmlAnalyzer.Core.Rules;
using SqlXmlAnalyzer.Core.Services;
using System.IO;

namespace SqlXmlAnalyzer.Tests;

public sealed class DiagnosticBaselineTests
{
    private static DiagnosticBaseline Snapshot(params BaselineEntry[] entries) =>
        new(DiagnosticBaseline.CurrentVersion, new string('a', 64), new Dictionary<string, string> { ["RULE_TEST"] = "1.0" }, entries);

    [Fact]
    public void Compare_NewWarningBlocksButExistingWarningDoesNot()
    {
        var entry = new BaselineEntry(new string('b', 64), "TEST", "scope", IssueSeverity.Warning, new string('c', 64));
        DiagnosticBaselineComparer.Compare(Snapshot(), Snapshot(entry)).ExitCode.Should().Be(1);
        DiagnosticBaselineComparer.Compare(Snapshot(entry), Snapshot(entry)).ExitCode.Should().Be(0);
    }

    [Fact]
    public void Compare_VersionOrConfigurationMismatchIsIncompleteNotRegression()
    {
        var a = Snapshot();
        DiagnosticBaselineComparer.Compare(a, a with { ConfigurationFingerprint = new string('b', 64) })
            .Should().Match<BaselineComparison>(r => r.ExitCode == 2 && !r.Complete && r.Reasons.Contains("CONFIGURATION_MISMATCH"));
        DiagnosticBaselineComparer.Compare(a, a with { RuleVersions = new Dictionary<string, string> { ["RULE_TEST"] = "2.0" } })
            .Reasons.Should().Contain("RULE_VERSION_MISMATCH");
    }

    [Fact]
    public void Compare_SeverityEvidenceResolvedAndDuplicatesRemainDistinct()
    {
        var old = new BaselineEntry(new string('b', 64), "TEST", "scope", IssueSeverity.Info, new string('c', 64));
        var elevated = old with { Severity = IssueSeverity.Warning };
        DiagnosticBaselineComparer.Compare(Snapshot(old), Snapshot(elevated)).Changes.Should().ContainSingle(c => c.Kind == "SeverityChanged" && c.Blocks);
        DiagnosticBaselineComparer.Compare(Snapshot(elevated), Snapshot(old)).ExitCode.Should().Be(0);
        DiagnosticBaselineComparer.Compare(Snapshot(old), Snapshot(old with { EvidenceHash = new string('d', 64) }))
            .Changes.Should().ContainSingle(c => c.Kind == "EvidenceChanged" && !c.Blocks);
        DiagnosticBaselineComparer.Compare(Snapshot(old), Snapshot()).Changes.Should().ContainSingle(c => c.Kind == "Resolved");
        DiagnosticBaselineComparer.Compare(Snapshot(old, old), Snapshot(old)).ExitCode.Should().Be(2);
    }

    [Fact]
    public void Compare_CancellationAndMalformedSnapshotDoNotReturnSuccess()
    {
        Action cancelled = () => DiagnosticBaselineComparer.Compare(Snapshot(), Snapshot(), token: new CancellationToken(true));
        cancelled.Should().Throw<OperationCanceledException>();
        Action invalid = () => DiagnosticBaselineComparer.Compare(Snapshot() with { SchemaVersion = "future" }, Snapshot());
        invalid.Should().Throw<InvalidDataException>();
        DiagnosticBaselineComparer.Compare(Snapshot(), Snapshot() with { Complete = false }).ExitCode.Should().Be(2);
    }

    [Fact]
    public void Capture_NodeRenumberingAndSqlFormattingDoNotCreateNewDiagnostics()
    {
        var before = Capture("0", "SELECT * FROM dbo.T WHERE id = @p", "T");
        var after = Capture("99", "select  *  from dbo.T /* format */ where id=@p", "T");
        DiagnosticBaselineComparer.Compare(before, after).Changes.Should().OnlyContain(c => c.Kind == "Unchanged");
        before.Entries.Should().NotBeEmpty();
        var other = Capture("99", "SELECT * FROM dbo.T WHERE id = @p", "U");
        DiagnosticBaselineComparer.Compare(before, other).Changes.Should().Contain(c => c.Kind == "Added");
    }

    [Fact]
    public void Capture_DifferentWaitTypesKeepStableIndividualIdentities()
    {
        var before = CaptureWaits("<Wait WaitType='PAGEIOLATCH_SH' WaitTimeMs='2000' WaitCount='20'/><Wait WaitType='CXPACKET' WaitTimeMs='1500' WaitCount='15'/>");
        var same = DiagnosticBaselineComparer.Compare(before, before);
        same.ExitCode.Should().Be(0);
        same.Changes.Should().HaveCount(2).And.OnlyContain(c => c.Kind == "Unchanged");
        var changed = CaptureWaits("<Wait WaitType='PAGEIOLATCH_SH' WaitTimeMs='3000' WaitCount='20'/><Wait WaitType='CXPACKET' WaitTimeMs='1500' WaitCount='15'/>");
        DiagnosticBaselineComparer.Compare(before, changed).Changes.Should().ContainSingle(c => c.Kind == "EvidenceChanged");
        var added = CaptureWaits("<Wait WaitType='PAGEIOLATCH_SH' WaitTimeMs='2000' WaitCount='20'/><Wait WaitType='CXPACKET' WaitTimeMs='1500' WaitCount='15'/><Wait WaitType='WRITELOG' WaitTimeMs='4000' WaitCount='40'/>");
        var addition = DiagnosticBaselineComparer.Compare(before, added);
        addition.ExitCode.Should().Be(1);
        addition.Changes.Should().ContainSingle(c => c.Kind == "Added" && c.Blocks);
    }

    private static DiagnosticBaseline CaptureWaits(string waits)
    {
        var document = SqlXmlAnalyzer.SafeXmlHelper.ParseSafe($"<ShowPlanXML xmlns='http://schemas.microsoft.com/sqlserver/2004/07/showplan'><BatchSequence><Batch><Statements><StmtSimple StatementText='SELECT 1'><QueryPlan><WaitStats>{waits}</WaitStats><RelOp NodeId='0' PhysicalOp='Constant Scan' LogicalOp='Constant Scan'><ConstantScan/></RelOp></QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>");
        var model = PlanIdentityAdapter.GetDocument(document)!;
        var engine = new RuleEngine(configuration: RuleConfigurationDocument.Defaults);
        engine.RegisterRule(new WaitStatsRule());
        var report = engine.AnalyzePlanDetailed(document, document.Root!.Name.Namespace, model);
        return DiagnosticBaselineCapture.Create([new("input", document, model, report)], RuleConfigurationDocument.Defaults.Fingerprint,
            engine.RegisteredRules.ToDictionary(r => r.RuleId, r => r.Metadata.Version));
    }

    private static DiagnosticBaseline Capture(string node, string sql, string table)
    {
        string xml = $"<ShowPlanXML xmlns='http://schemas.microsoft.com/sqlserver/2004/07/showplan'><BatchSequence><Batch><Statements><StmtSimple StatementText='{sql}'><QueryPlan><RelOp NodeId='{node}' PhysicalOp='Table Scan' LogicalOp='Table Scan' EstimateRows='1'><RunTimeInformation><RunTimeCountersPerThread Thread='0' ActualRows='10000' ActualExecutions='1'/></RunTimeInformation><TableScan><Object Server='[s]' Database='[d]' Schema='[dbo]' Table='[{table}]'/></TableScan></RelOp></QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>";
        var document = SqlXmlAnalyzer.SafeXmlHelper.ParseSafe(xml);
        var model = PlanIdentityAdapter.GetDocument(document)!;
        var engine = new RuleEngine(configuration: RuleConfigurationDocument.Defaults);
        engine.RegisterRule(new RowEstimateMismatchRule());
        var report = engine.AnalyzePlanDetailed(document, document.Root!.Name.Namespace, model);
        return DiagnosticBaselineCapture.Create([new("input", document, model, report)], RuleConfigurationDocument.Defaults.Fingerprint,
            engine.RegisteredRules.ToDictionary(r => r.RuleId, r => r.Metadata.Version));
    }
}
