using System.Globalization;
using System.Xml.Linq;
using FluentAssertions;
using SqlXmlAnalyzer.Converters;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Core.ViewModels;

namespace SqlXmlAnalyzer.Tests;

public sealed class DeadlockWorkspaceUxTests
{
    internal static (DeadlockWorkspaceViewModel Vm, DeadlockAnalysisOutput Analysis, InputRecognitionResult Input) Open(string fixture = "imp13_overlapping_deadlock.xdl")
    {
        var input = new InputRecognitionService().Parse(InputRecognitionTests.Fixture(fixture));
        var vm = new DeadlockWorkspaceViewModel();
        vm.Begin(input, input.Deadlocks[0]);
        var analysis = new DeadlockAnalysisService().Analyze(input.Deadlocks[0].Document);
        vm.Complete(input.Deadlocks[0].Document, analysis).Should().BeTrue();
        return (vm, analysis, input);
    }

    [Fact]
    public void InitialSelection_UsesAllXmlVictimsAndExactProcessIdentityInSourceOrder()
    {
        var (vm, analysis, input) = Open();
        // Fixture facts: victim-list contains a, c; a and b share SPID 51, with ECID 0 and 1.
        vm.KnownVictims.Select(p => p.Id).Should().Equal("a", "c");
        vm.FinishInitialSelection(input.Deadlocks[0].Document, analysis);
        vm.SourceTarget!.Process!.Id.Should().Be("a");
        vm.SelectionIdentity.Should().Contain("SPID 51").And.Contain("ECID 0").And.Contain("进程 ID a");
        vm.SelectProcess(analysis.Processes.Single(p => p.Id == "b"));
        vm.SelectionIdentity.Should().Contain("SPID 51").And.Contain("ECID 1").And.Contain("进程 ID b");
        var converter = new DeadlockProcessRoleConverter();
        converter.Convert([analysis.Processes.Single(p => p.Id == "a"), analysis], typeof(string), "", CultureInfo.InvariantCulture).Should().Be("受害者");
        converter.Convert([analysis.Processes.Single(p => p.Id == "b"), analysis], typeof(string), "", CultureInfo.InvariantCulture).Should().Be("参与进程");
    }

    [Fact]
    public void InitialSelection_DoesNotOverrideAManualChoiceOrALaterEvent()
    {
        var (vm, analysis, input) = Open();
        vm.SelectProcess(analysis.Processes.Single(p => p.Id == "c"));
        vm.FinishInitialSelection(input.Deadlocks[0].Document, analysis);
        vm.SourceTarget!.Process!.Id.Should().Be("c");
        var next = new InputRecognitionService().Parse(InputRecognitionTests.Fixture("deadlock_multiple_events.xdl"));
        vm.Begin(next, next.Deadlocks[1]);
        vm.FinishInitialSelection(input.Deadlocks[0].Document, analysis);
        vm.SourceTarget.Should().BeNull();
        vm.KnownVictims.Should().BeEmpty();
        var nextAnalysis = new DeadlockAnalysisService().Analyze(next.Deadlocks[1].Document);
        vm.Complete(next.Deadlocks[1].Document, nextAnalysis).Should().BeTrue();
        vm.FinishInitialSelection(next.Deadlocks[1].Document, nextAnalysis);
        vm.SourceTarget!.Process!.Id.Should().Be("p3");
        vm.SelectionIdentity.Should().Contain("ECID 未采集");
    }

    [Fact]
    public void MissingVictimEvidence_DoesNotGuessFromProcessOrder()
    {
        // Explicit synthetic variant: remove victim-list before recognition; process facts stay unchanged.
        var xml = SafeXmlHelper.ParseSafe(InputRecognitionTests.Fixture("imp13_overlapping_deadlock.xdl"));
        xml.Root!.Element("victim-list")!.Remove();
        var input = new InputRecognitionService().Parse(xml.ToString());
        var vm = new DeadlockWorkspaceViewModel();
        vm.Begin(input, input.Deadlocks[0]);
        var analysis = new DeadlockAnalysisService().Analyze(input.Deadlocks[0].Document);
        vm.Complete(input.Deadlocks[0].Document, analysis);
        vm.FinishInitialSelection(input.Deadlocks[0].Document, analysis);
        vm.SourceTarget.Should().BeNull();
        vm.VictimSummary.Should().Contain("未采集受害者证据");
    }

    [Fact]
    public void Relations_UseXmlEndpointsAndDistinctResourceIdentities_WithoutPairingRawLinks()
    {
        var (vm, analysis, _) = Open();
        vm.SelectProcess(analysis.Processes.Single(p => p.Id == "a"));
        // Independent fixture facts: key-ac and key-cb have identical names; key-ac is c -> a (held/requested X).
        var row = vm.RelatedRelations.Single(r => r.Resource?.SourceId == "key-ac" && r.Kind.StartsWith("等待依赖"));
        row.Waiter!.Id.Should().Be("a"); row.Owner!.Id.Should().Be("c");
        row.Modes.Should().Be("请求 X / 持有 X");
        vm.SelectRelation(row);
        vm.SourceTarget!.Process.Should().BeNull();
        vm.SourceTarget.Resource!.SourceId.Should().Be("key-ac");
        vm.SourceTarget.ProcessIds.Should().Equal("a", "c");
        vm.SourceTarget.LinkIds.Should().HaveCount(2).And.OnlyHaveUniqueItems();
        var source = SafeXmlHelper.ParseSafe(vm.SourceTarget.Xml).Root!;
        source.Attribute("id")!.Value.Should().Be("key-ac");
        source.Element("owner-list")!.Element("owner")!.Attribute("id")!.Value.Should().Be("c");
        source.Element("waiter-list")!.Element("waiter")!.Attribute("id")!.Value.Should().Be("a");
        vm.OpenRelationEndpoint(row, "Owner");
        vm.SourceTarget!.Process!.Id.Should().Be("c");
        vm.RelatedRelations.Should().Contain(r => r.Resource!.SourceId == "key-cb");
        vm.OpenRelationEndpoint(row, "Resource");
        vm.SourceTarget!.Resource!.SourceId.Should().Be("key-ac");
        vm.SelectedRelation.Should().BeNull();
        var raw = vm.RelatedRelations.Single(r => r.Kind.StartsWith("原始等待"));
        vm.SelectRelation(raw);
        raw.Owner.Should().BeNull(); raw.Waiter!.Id.Should().Be("a");
        vm.SourceTarget!.LinkIds.Should().Equal(raw.Id);
        SafeXmlHelper.ParseSafe(vm.SourceTarget.Xml).Root!.Name.LocalName.Should().Be("waiter");
        vm.SourceTarget.Description.Should().Contain("waiter-list");
    }

    [Fact]
    public void Relations_IgnoreCallbacksFromOldEvents_AndDoNotInventMissingModes()
    {
        var (vm, analysis, input) = Open();
        vm.SelectProcess(analysis.Processes.Single(p => p.Id == "a"));
        var row = vm.RelatedRelations.Single(r => r.Resource?.SourceId == "exchange-ab" && r.Kind.StartsWith("原始等待"));
        row.Modes.Should().Contain("模式 未采集");
        var callback = vm.CaptureLinkSelection(row.Id)!;
        callback();
        vm.SelectedRelation.Should().BeSameAs(row);
        // Re-analyzing even identical IDs creates another event lifetime.
        vm.Begin(input, input.Deadlocks[0]);
        vm.RelatedRelations.Should().BeEmpty(); vm.SelectedRelation.Should().BeNull();
        var next = new DeadlockAnalysisService().Analyze(input.Deadlocks[0].Document);
        vm.Complete(input.Deadlocks[0].Document, next);
        vm.SelectProcess(next.Processes.Single(p => p.Id == "b"));
        callback(); vm.OpenRelationEndpoint(row, "Waiter");
        vm.SourceTarget!.Process!.Id.Should().Be("b");
        vm.Analysis.Should().BeSameAs(next);
        vm.SelectedRelation.Should().BeNull();
    }

    [Fact]
    public void Evidence_SeparatesInputbufStackAndXml_AndClearsEverythingAcrossEvents()
    {
        var (vm, analysis, _) = Open();
        vm.SelectProcess(analysis.Processes.Single(p => p.Id == "a"));
        vm.SqlEvidence.Should().Be("SELECT synthetic");
        vm.SqlEvidenceSource.Should().Contain("进程 ID a").And.Contain("/process-list[1]/process[1]/inputbuf[1]");
        vm.StackEvidence.Should().Contain("过程 synthetic · 行号 1").And.Contain("/executionStack[1]/frame[1]").And.Contain("SELECT synthetic");
        vm.SelectProcess(analysis.Processes.Single(p => p.Id == "b"));
        vm.StackEvidence.Should().Be("当前进程未采集 executionStack。");
        vm.SqlEvidenceSource.Should().Contain("进程 ID b").And.Contain("process[2]/inputbuf[1]");
        vm.SelectResource(analysis.Resources.Single(r => r.SourceId == "key-cb"));
        vm.SqlEvidence.Should().Contain("查看等待者／持有者").And.NotContain("SELECT synthetic");
        vm.StackEvidence.Should().NotContain("SELECT synthetic");
        SafeXmlHelper.ParseSafe(vm.XmlEvidence).Root!.Attribute("id")!.Value.Should().Be("key-cb");
        vm.SelectionFacts.Should().Contain("synthetic.Table").And.Contain("key-cb");
        var next = new InputRecognitionService().Parse(InputRecognitionTests.Fixture("deadlock_multiple_events.xdl"));
        vm.Begin(next, next.Deadlocks[1]);
        vm.SqlEvidence.Should().Be("尚未选择对象。");
        vm.StackEvidence.Should().Be("尚未选择对象。");
        vm.XmlEvidence.Should().NotContain("key-cb");
        vm.DiagnosticAdvice.Should().Be("选择已有诊断以查看依据、建议及限制。");
        var nextAnalysis = new DeadlockAnalysisService().Analyze(next.Deadlocks[1].Document);
        vm.Complete(next.Deadlocks[1].Document, nextAnalysis);
        vm.SelectProcess(nextAnalysis.Processes.Single(p => p.Id == "p3"));
        vm.SqlEvidence.Should().Contain("未采集 inputbuf");
        vm.StackEvidence.Should().Contain("未采集 executionStack");
        vm.SelectionFacts.Should().NotContain("正常").And.NotContain("logused = 0");
        vm.ReportFailure(new InvalidOperationException("synthetic failure"));
        vm.SourceTarget.Should().BeNull(); vm.SelectedRelation.Should().BeNull();
        vm.XmlEvidence.Should().NotContain("p3");
        vm.Status.Should().Contain("失败");
        vm.Clear(); vm.Analysis.Should().BeNull();
    }

    [Fact]
    public void Evidence_PreservesLongSqlAndObjectNames_AndNeverSubstitutesAStackForMissingInputbuf()
    {
        // Synthetic variant, not production-captured data. Expected strings are the input facts.
        var xml = SafeXmlHelper.ParseSafe(InputRecognitionTests.Fixture("imp13_overlapping_deadlock.xdl"));
        string sql = "SELECT " + new string('x', 24000) + "\n-- tail";
        string objectName = "database.schema." + new string('n', 1500);
        xml.Root!.Element("process-list")!.Elements("process").First().Element("inputbuf")!.Value = sql;
        xml.Root.Element("resource-list")!.Elements("keylock").First().SetAttributeValue("objectname", objectName);
        xml.Root.Element("process-list")!.Elements("process").ElementAt(1).Element("inputbuf")!.Remove();
        var input = new InputRecognitionService().Parse(xml.ToString());
        var vm = new DeadlockWorkspaceViewModel(); vm.Begin(input, input.Deadlocks[0]);
        var analysis = new DeadlockAnalysisService().Analyze(input.Deadlocks[0].Document);
        vm.Complete(input.Deadlocks[0].Document, analysis);
        vm.SelectProcess(analysis.Processes.Single(p => p.Id == "a"));
        vm.SqlEvidence.Should().Be(sql);
        vm.SelectResource(analysis.Resources.Single(r => r.SourceId == "key-ac"));
        vm.SelectionFacts.Should().Contain(objectName);
        vm.SelectProcess(analysis.Processes.Single(p => p.Id == "b"));
        vm.SqlEvidence.Should().Contain("未采集 inputbuf").And.NotContain(sql);
    }

    [Fact]
    public async Task PartialInputRetainsSourceIndexAndMissingData_WhileEmptyAndCancelledInputHaveNoEvents()
    {
        var reader = new InputRecognitionService();
        reader.Parse("").Deadlocks.Should().BeEmpty();
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        using var emptyStream = new System.IO.MemoryStream();
        (await reader.ReadAsync(emptyStream, cancellationToken: cancelled.Token)).Status.Should().Be(InputStatus.Cancelled);
        // Synthetic XE container: event 1 is empty; valid event 2 must retain its original index.
        string wrapped = "<events><event name='xml_deadlock_report'><data name='xml_report'><value><deadlock-list/></value></data></event>" +
            "<event name='xml_deadlock_report'><data name='xml_report'><value>" +
            InputRecognitionTests.Fixture("imp13_overlapping_deadlock.xdl") + "</value></data></event></events>";
        using var stream = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(wrapped));
        var input = await reader.ReadAsync(stream, sourceName: "synthetic-partial.xml");
        input.Status.Should().Be(InputStatus.Partial); input.Deadlocks.Single().Index.Should().Be(2);
        var vm = new DeadlockWorkspaceViewModel(); vm.Begin(input, input.Deadlocks[0]);
        var analysis = new DeadlockAnalysisService().Analyze(input.Deadlocks[0].Document);
        vm.Complete(input.Deadlocks[0].Document, analysis); vm.SelectProcess(analysis.Processes.Single(p => p.Id == "a"));
        vm.SourceSummary.Should().Contain("synthetic-partial.xml").And.Contain("死锁事件 2");
        vm.SqlEvidenceSource.Should().Contain("synthetic-partial.xml").And.Contain("event[2]").And.Contain("inputbuf");
        vm.Context.Should().Contain("Partial");
        vm.Clear(); vm.SourceSummary.Should().NotContain("synthetic-partial.xml");
    }
}
