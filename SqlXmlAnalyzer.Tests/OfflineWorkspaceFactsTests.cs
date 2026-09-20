using System.IO;
using System.Xml.Linq;
using FluentAssertions;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Reporting;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Core.ViewModels;

namespace SqlXmlAnalyzer.Tests;

public sealed class OfflineWorkspaceFactsTests
{
    private static readonly string Ns = InputRecognitionService.ShowPlanNamespace;
    private static XDocument Plan(string statements) => SafeXmlHelper.ParseSafe($"<ShowPlanXML xmlns='{Ns}'><BatchSequence><Batch><Statements>{statements}</Statements></Batch></BatchSequence></ShowPlanXML>");
    private static PlanWorkspaceViewModel Open(XDocument document)
    {
        var diagnostics = PlanDiagnosticAnalyzer.AnalyzeDetailed(document, document.Root!.Name.Namespace);
        var vm = new PlanWorkspaceViewModel();
        vm.Open(document, diagnostics, Array.Empty<MissingIndexSuggestion>());
        return vm;
    }

    [Fact]
    public void Workspace_SwitchingStatementsKeepsParameterAndWaitEvidenceInExactScope()
    {
        var vm = Open(Plan("""
            <StmtSimple StatementText="SELECT @first"><QueryPlan><ParameterList><ColumnReference Column="@first" ParameterDataType="int" ParameterCompiledValue="(0)" ParameterRuntimeValue="NULL"/></ParameterList><WaitStats><Wait WaitType="LCK_M_S" WaitTimeMs="0" WaitCount="0"/></WaitStats><RelOp NodeId="0"/></QueryPlan></StmtSimple>
            <StmtSimple StatementText="SELECT @second"><QueryPlan><ParameterList><ColumnReference Column="@second" ParameterDataType="int" ParameterCompiledValue="(5)"/></ParameterList><RelOp NodeId="0"/></QueryPlan></StmtSimple>
            """));
        vm.ParameterFacts.Should().Contain(f => f.Name == "运行值" && f.Value == "NULL（已采集）");
        vm.WaitFacts.Should().ContainSingle().Which.Value.Should().Contain("总等待 0 ms").And.Contain("次数 0");
        vm.WaitFactsSummary.Should().Contain("不表示耗时百分比");
        vm.SelectedStatement = vm.Statements[1];
        vm.ParameterFacts.Should().Contain(f => f.Name == "@second").And.NotContain(f => f.Name == "@first");
        vm.ParameterFacts.Should().Contain(f => f.Name == "运行值" && f.Value == "未采集");
        vm.WaitFacts.Should().BeEmpty();
        vm.WaitFactsSummary.Should().Contain("缺失不等于零等待");
        vm.Clear();
        vm.ParameterFacts.Should().BeEmpty();
        vm.VariantNavigationChoices.Should().BeEmpty();
    }

    [Fact]
    public void Workspace_NavigationUsesExistingStatementSelectionWithoutInventingRelationship()
    {
        using var stream = typeof(OfflineWorkspaceFactsTests).Assembly.GetManifestResourceStream("SqlXmlAnalyzer.Tests.TestData.Enhancement_OppoRelations.sqlplan")!;
        var vm = Open(SafeXmlHelper.LoadSafe(stream));
        vm.VariantNavigationChoices.Should().HaveCount(3);
        vm.VariantRelationshipSummary.Should().Contain("仅父");
        vm.SelectedVariantNavigation = vm.VariantNavigationChoices[2];
        vm.SelectedStatement!.Statement.Key.StatementOrdinal.Should().Be(3);
        vm.Selection!.Operators.Should().ContainSingle();
        vm.VariantRelationshipSummary.Should().Contain("仅子").And.Contain("未提供已核验");
        vm.VariantFacts.Should().Contain(f => f.Name == "机制" && f.Value == "OPPO");
        vm.VariantFacts.Should().Contain(f => f.Value.Contains("optional") || f.Name == "optional_predicate");
        vm.Findings.Should().NotContain(f => f.RuleId.Contains("VARIANT"));
    }

    [Fact]
    public void Workspace_NavigationCanSwitchBatchesWithRepeatedStatementAndNodeIds()
    {
        var doc = SafeXmlHelper.ParseSafe($"""
            <ShowPlanXML xmlns="{Ns}"><BatchSequence>
            <Batch><Statements><StmtSimple StatementId="1"><Dispatcher/></StmtSimple></Statements></Batch>
            <Batch><Statements><StmtSimple StatementId="1"><QueryPlan QueryVariantID="2"><RelOp NodeId="0"/></QueryPlan></StmtSimple></Statements></Batch>
            </BatchSequence></ShowPlanXML>
            """);
        var vm = Open(doc);
        vm.SelectedVariantNavigation = vm.VariantNavigationChoices[1];
        vm.SelectedBatch!.Key.BatchOrdinal.Should().Be(2);
        vm.SelectedStatement!.Statement.Key.StatementOrdinal.Should().Be(1);
        vm.SelectedVariantNavigation!.DisplayName.Should().StartWith("B2/S1");
    }

    [Fact]
    public void Workspace_NavigationSkipsUnselectedStatementsAndQueryPlansExceedingFactBudget()
    {
        var reporter = new Rules.DiagnosticProtocolTests.RecordingReporter();
        var vm = new PlanWorkspaceViewModel(reporter);
        vm.Open(NavigationPlan(), null, []);
        var target = vm.VariantNavigationChoices.Last();

        Action navigate = () => vm.SelectedVariantNavigation = target;

        navigate.Should().NotThrow();
        vm.SelectedBatch!.Key.BatchOrdinal.Should().Be(2);
        vm.SelectedStatement.Should().Be(target.Choice);
        vm.Selection!.Choice.QueryPlan!.Key.QueryPlanOrdinal.Should().Be(2);
        vm.ParameterFacts.Should().Contain(f => f.Name == "@target");
        vm.Status.Should().NotContain("选择失败");
        reporter.Operations.Should().BeEmpty();
    }

    [Fact]
    public void Workspace_NavigationToOverBudgetTargetUsesExpectedFailureBoundary()
    {
        var reporter = new Rules.DiagnosticProtocolTests.RecordingReporter();
        var vm = new PlanWorkspaceViewModel(reporter);
        vm.Open(NavigationPlan(), null, []);
        var target = vm.VariantNavigationChoices.Single(c => c.Choice.Statement.Key.Batch.BatchOrdinal == 2
            && c.Choice.QueryPlan!.Key.QueryPlanOrdinal == 1);

        Action navigate = () => vm.SelectedVariantNavigation = target;

        navigate.Should().NotThrow();
        vm.Model.Should().BeNull();
        vm.Selection.Should().BeNull();
        vm.Statements.Should().BeEmpty();
        vm.VariantNavigationChoices.Should().BeEmpty();
        vm.Status.Should().Contain("选择失败").And.Contain("QueryFactLiteralCharacters");
        reporter.Operations.Should().BeEmpty("an input budget failure must not request a process dump");
        vm.Open(NavigationPlan(), null, []);
        vm.SelectedVariantNavigation = vm.VariantNavigationChoices.Last();
        vm.SelectedBatch!.Key.BatchOrdinal.Should().Be(2);
    }

    [Fact]
    public void Workspace_NavigationPublishesConsistentTargetAndIgnoresNotificationReentry()
    {
        var vm = new PlanWorkspaceViewModel();
        vm.Open(NavigationPlan(), null, []);
        var previous = vm.SelectedVariantNavigation!;
        var target = vm.VariantNavigationChoices.Last();
        var states = new List<(PlanBatch? Batch, PlanStatementChoice? Statement, PlanStatementChoice? Selection)>();
        var notifications = new List<string?>();
        vm.PropertyChanged += (_, args) =>
        {
            notifications.Add(args.PropertyName);
            states.Add((vm.SelectedBatch, vm.SelectedStatement, vm.Selection?.Choice));
            vm.SelectedBatch = vm.Batches[0];
            vm.SelectedStatement = vm.Statements[0];
            vm.SelectedVariantNavigation = previous;
        };

        vm.SelectedVariantNavigation = target;

        vm.SelectedVariantNavigation.Should().Be(target);
        states.Should().NotBeEmpty().And.OnlyContain(s => s.Batch!.Key == target.Choice.Statement.Key.Batch
            && s.Statement == target.Choice && s.Selection == target.Choice);
        notifications.Should().Contain(nameof(vm.SelectedBatch)).And.Contain(nameof(vm.Statements))
            .And.Contain(nameof(vm.SelectedStatement)).And.Contain(nameof(vm.SelectedVariantNavigation));
        int count = notifications.Count;
        vm.SelectedVariantNavigation = target;
        notifications.Should().HaveCount(count, "writing the current ComboBox value back must be idempotent");
    }

    [Fact]
    public void Workspace_NavigationIgnoresForeignForgedAndStaleChoices()
    {
        var vm = new PlanWorkspaceViewModel();
        vm.Open(NavigationPlan(), null, []);
        var oldTarget = vm.VariantNavigationChoices.Last();
        var foreign = new PlanWorkspaceViewModel();
        foreign.Open(NavigationPlan(), null, []);
        var selected = vm.Selection;
        vm.SelectedVariantNavigation = foreign.VariantNavigationChoices.Last();
        vm.SelectedVariantNavigation = oldTarget with { DisplayName = "forged" };
        vm.SelectedVariantNavigation = null;
        vm.Selection.Should().BeSameAs(selected);

        vm.Clear();
        vm.SelectedVariantNavigation = oldTarget;
        vm.Selection.Should().BeNull();
        vm.Open(NavigationPlan(), null, []);
        selected = vm.Selection;
        vm.SelectedVariantNavigation = oldTarget;
        vm.Selection.Should().BeSameAs(selected);
        vm.SelectedBatch!.Key.BatchOrdinal.Should().Be(1);
    }

    [Fact]
    public void Workspace_NavigationRejectsChangedSourceThroughExpectedFailureBoundary()
    {
        var reporter = new Rules.DiagnosticProtocolTests.RecordingReporter();
        var document = NavigationPlan();
        var vm = new PlanWorkspaceViewModel(reporter);
        vm.Open(document, null, []);
        var target = vm.VariantNavigationChoices.Last();
        document.Root!.SetAttributeValue("ChangedAfterAnalysis", "true");

        Action navigate = () => vm.SelectedVariantNavigation = target;

        navigate.Should().NotThrow();
        vm.Selection.Should().BeNull();
        vm.Status.Should().Contain("选择失败").And.Contain("已改变");
        reporter.Operations.Should().BeEmpty();
    }

    [Fact]
    public void Workspace_NavigationUnexpectedFailureUsesExistingDiagnosticReporter()
    {
        var reporter = new Rules.DiagnosticProtocolTests.RecordingReporter();
        var vm = new PlanWorkspaceViewModel(reporter);
        vm.Open(NavigationPlan(), null, []);
        var target = vm.VariantNavigationChoices.Last();
        bool failed = false;
        vm.PropertyChanged += (_, args) =>
        {
            if (failed || args.PropertyName != nameof(vm.SelectedStatement)) return;
            failed = true;
            throw new InvalidOperationException("Synthetic navigation failure");
        };

        Action navigate = () => vm.SelectedVariantNavigation = target;

        navigate.Should().NotThrow();
        vm.Model.Should().BeNull();
        vm.Selection.Should().BeNull();
        vm.Status.Should().Contain("Synthetic navigation failure");
        reporter.Operations.Should().ContainSingle().Which.Should().Be("IMP20.PlanWorkspace.Selection");
        vm.Open(NavigationPlan(), null, []);
        vm.SelectedVariantNavigation = vm.VariantNavigationChoices.Last();
        vm.SelectedBatch!.Key.BatchOrdinal.Should().Be(2);
    }

    private static XDocument NavigationPlan()
    {
        string oversized = new('x', PlanQueryFactsService.MaximumLiteralCharacters + 1);
        return SafeXmlHelper.ParseSafe($"""
            <ShowPlanXML xmlns="{Ns}"><BatchSequence>
              <Batch><Statements><StmtSimple StatementId="1"><Dispatcher/><QueryPlan><RelOp NodeId="0"/></QueryPlan></StmtSimple></Statements></Batch>
              <Batch><Statements>
                <StmtSimple StatementId="1"><QueryPlan><ParameterList><ColumnReference Column="@unselected_statement" ParameterDataType="nvarchar(max)" ParameterCompiledValue="{oversized}"/></ParameterList><RelOp NodeId="0"/></QueryPlan></StmtSimple>
                <StmtSimple StatementId="1">
                  <QueryPlan QueryVariantID="2"><ParameterList><ColumnReference Column="@unselected_plan" ParameterDataType="nvarchar(max)" ParameterCompiledValue="{oversized}"/></ParameterList><RelOp NodeId="0"/></QueryPlan>
                  <QueryPlan QueryVariantID="2"><ParameterList><ColumnReference Column="@target" ParameterDataType="int" ParameterCompiledValue="(7)"/></ParameterList><RelOp NodeId="0"/></QueryPlan>
                </StmtSimple>
              </Statements></Batch>
            </BatchSequence></ShowPlanXML>
            """);
    }

    [Fact]
    public void Report_ParametersWaitsAndVariantsAreClassifiedAndRedactedAcrossAllTextFormats()
    {
        var doc = Plan("""
            <StmtSimple StatementText="SELECT @PRIVATE_MARKER PLAN PER VALUE(ObjectID=123,QueryVariantID=1,optional_predicate(@PRIVATE_MARKER IS NULL))">
              <Dispatcher><OptionalParameterPredicate><Predicate><ScalarOperator ScalarString="[@PRIVATE_MARKER] IS NULL"/></Predicate></OptionalParameterPredicate></Dispatcher>
              <QueryPlan QueryVariantID="1"><ParameterList><ColumnReference Column="@PRIVATE_MARKER" ParameterDataType="nvarchar(50)" ParameterCompiledValue="N'PRIVATE_MARKER'" ParameterRuntimeValue="NULL"/></ParameterList><WaitStats><Wait WaitType="LCK_M_S" WaitTimeMs="0" WaitCount="1"/></WaitStats><RelOp NodeId="0" PhysicalOp="Table Scan" LogicalOp="Table Scan"/></QueryPlan>
            </StmtSimple>
            """);
        string before = doc.ToString();
        var raw = Open(doc).CreateReport();
        raw.Metadata.Should().Contain(f => f.Name == "WaitThresholds" && f.Category == "Configuration");
        raw.Facts.Should().Contain(f => f.Name.EndsWith("/RuntimeState") && f.Value == "Null");
        raw.Facts.Should().Contain(f => f.Name.EndsWith("/Milliseconds") && f.Value == "0");
        raw.Facts.Should().Contain(f => f.Name.EndsWith("/RelationshipState") && f.Value == "VariantOnly");
        raw.Facts.Where(f => f.Value.Contains("PRIVATE_MARKER")).Should().OnlyContain(f => f.Category == "SqlText" || f.Category == "DiagnosticText" || f.Category == "FactText");
        var preview = new ReportRedactionService().Preview(raw);
        preview.CanExport.Should().BeTrue(preview.Summary);
        foreach (var rendered in new[] { DiagnosticReportRenderer.Text(preview.Report!), DiagnosticReportRenderer.Json(preview.Report!), DiagnosticReportRenderer.Html(preview.Report!) })
            rendered.Should().NotContain("PRIVATE_MARKER");
        preview.Report!.Facts.Should().Contain(f => f.Name.EndsWith("/RuntimeState") && f.Value == "Null");
        doc.ToString().Should().Be(before);
    }

    [Fact]
    public void Report_SelectedStatementDoesNotLeakOtherParametersOrVariantPredicates()
    {
        var vm = Open(Plan("""
            <StmtSimple StatementText="SELECT @FIRST_ONLY"><QueryPlan><ParameterList><ColumnReference Column="@FIRST_ONLY" ParameterDataType="int" ParameterRuntimeValue="(7)"/></ParameterList></QueryPlan></StmtSimple>
            <StmtSimple StatementText="SELECT @SECOND_ONLY PLAN PER VALUE(ObjectID=0,QueryVariantID=1,optional_predicate(@SECOND_ONLY IS NULL))"><QueryPlan QueryVariantID="1"/></StmtSimple>
            """));
        var first = DiagnosticReportRenderer.Json(vm.CreateReport());
        first.Should().Contain("FIRST_ONLY").And.NotContain("SECOND_ONLY");
        vm.SelectedStatement = vm.Statements[1];
        var second = DiagnosticReportRenderer.Json(vm.CreateReport());
        second.Should().Contain("SECOND_ONLY").And.NotContain("FIRST_ONLY");
    }

    [Fact]
    public void Report_UnknownFutureDispatcherFieldStillBlocksRedactedExport()
    {
        var vm = Open(Plan("<StmtSimple><Dispatcher><UnreviewedOptionalField Value='PRIVATE_MARKER'/></Dispatcher></StmtSimple>"));
        new ReportRedactionService().Preview(vm.CreateReport()).CanExport.Should().BeFalse();
    }
}
