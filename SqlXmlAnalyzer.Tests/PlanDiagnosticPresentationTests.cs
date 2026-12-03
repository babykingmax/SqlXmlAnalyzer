using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Rules;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Core.ViewModels;
using SqlXmlAnalyzer.Services;
using static SqlXmlAnalyzer.Tests.Rules.DiagnosticProtocolTests;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanDiagnosticPresentationTests
{
    [Fact]
    public void DesktopProjection_DoesNotAttachBroadFindingsToFirstNodeOrChangeTheReport()
    {
        var document = TwoPlans();
        var engine = Engine(
            BroadRule("TEST_DOC", RuleScope.Plan), BroadRule("TEST_STMT", RuleScope.Statement), BroadRule("TEST_QP", RuleScope.QueryPlan),
            new NativeRule("TEST_NODE", context => context.Operator!.Key.QueryPlan.Statement.StatementOrdinal == 1
                ? RuleEvaluation.Hit(Observation(context, code: "node-only")) : RuleEvaluation.NoHit()),
            new NativeRule("TEST_FAIL", _ => throw new InvalidOperationException("synthetic failed check")));
        var report = engine.AnalyzePlanDetailed(document, Ns);
        string serialized = JsonSerializer.Serialize(report);
        var operators = report.Context.Model.Operators.ToArray();
        var projection = PlanDiagnosticPresentationIndex.For(report);
        var first = projection.ForOperator(operators[0].Key);
        var second = projection.ForOperator(operators[1].Key);
        first.OwnedFindings.Should().ContainSingle().Which.SemanticCode.Should().Be("node-only");
        first.EvidenceRelatedFindings.Should().HaveCount(3);
        second.OwnedFindings.Should().BeEmpty();
        second.EvidenceRelatedFindings.Should().HaveCount(3);
        second.HighestSeverity.Should().BeNull("failed checks are not SQL diagnostic severity");
        second.OwnedCheckRuns.Should().Contain(run => run.Status == RuleRunStatus.Failed);
        projection.ForOperator(operators[0].Key with { OperatorOrdinal = 999 }).OwnedFindings.Should().BeEmpty();
        PlanDiagnosticPresentationIndex.For(report).Should().BeSameAs(projection);
        JsonSerializer.Serialize(report).Should().Be(serialized);

        var builder = new PlanGraphNodeUiActionService();
        var node = builder.CreateNodeFromRelOp(PlanIdentityAdapter.GetDocument(document)!.GetOperatorSource(operators[1].Key)!, Ns, 10, 1000, report);
        node.DiagnosticCount.Should().Be(0);
        node.TopDiagnosticSummary.Should().BeEmpty();
        node.NodeSeverity.Should().Be("Info");
        node.OperatorDiagnostics!.EvidenceRelatedFindings.Should().HaveCount(3);
        JsonSerializer.Serialize(report).Should().Be(serialized);
    }

    [Fact]
    public void NativeOperatorWarnings_RemainVisibleWithoutBorrowingQueryPlanWarnings()
    {
        var document = SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap("""
            <StmtSimple><QueryPlan><Warnings><MemoryGrantWarning GrantWarningKind="Excessive Grant"/></Warnings>
              <RelOp NodeId="0" PhysicalOp="Nested Loops"><Warnings><NoJoinPredicate/></Warnings></RelOp>
            </QueryPlan></StmtSimple>
            """));
        var report = Engine().AnalyzePlanDetailed(document, Ns);
        var element = document.Descendants(Ns + "RelOp").Single();
        var node = new PlanGraphNodeUiActionService().CreateNodeFromRelOp(element, Ns, 10, 1000, report);
        node.Warnings.Should().Contain("NoJoinPredicate").And.NotContain("Excessive Grant");
        node.NodeSeverity.Should().Be("Warning", "native warnings protect a branch from smart collapse");
        node.DiagnosticCount.Should().Be(0);
        var workspace = new PlanWorkspaceViewModel();
        workspace.Open(document, report, []);
        workspace.ScopeWarnings.Should().ContainSingle().Which.Should().Contain("查询计划").And.Contain("MemoryGrantWarning");
    }

    [Fact]
    public void ClickingNodeWithFinding_ShowsFactsUntilTheUserChoosesADiagnostic()
    {
        var document = TwoPlans();
        var report = Engine(new NativeRule("TEST_NODE", context => RuleEvaluation.Hit(Observation(context)))).AnalyzePlanDetailed(document, Ns);
        var workspace = new PlanWorkspaceViewModel();
        workspace.Open(document, report, []);
        workspace.SelectedIssue = workspace.Findings.Single();
        workspace.HasDiagnosticDetails.Should().BeTrue();
        workspace.NavigateOperator(workspace.Selection!.Operators.Single());
        workspace.DetailsKind.Should().Be(PlanDetailsKind.Operator);
        workspace.SelectedIssue.Should().BeNull();
        workspace.DetailTitle.Should().Be("Index Seek");
        workspace.OperatorFindings.Should().ContainSingle();
        workspace.HasDiagnosticDetails.Should().BeFalse();
        workspace.HasDetailReasons.Should().BeFalse();
        workspace.HasDetailRecommendations.Should().BeFalse();
        workspace.HasEvidence.Should().BeFalse();
        workspace.DetailFacts.Should().Contain(fact => fact.Name == "实际输出行数（每次执行）");
        workspace.SelectedIssue = workspace.Findings.Single();
        workspace.DetailsKind.Should().Be(PlanDetailsKind.Diagnostic);
        workspace.HasDiagnosticEvidence.Should().BeTrue();
        workspace.HasSelectedEvidence.Should().BeFalse();
        workspace.SelectedEvidence = workspace.Evidence.Single();
        workspace.HasSelectedEvidence.Should().BeTrue();
    }

    [Fact]
    public void IndexCard_UsesStructuredColumnsWhileKeepingOriginalDdl()
    {
        var document = TwoPlans();
        const string ddl = "CREATE NONCLUSTERED INDEX [IX_very_long_generated_identifier] ON [db.one].[sales].[Order.Detail] ([K]]x]) INCLUDE ([V]]x]);";
        var engine = Engine(new NativeRule("TEST_INDEX", context => RuleEvaluation.Hit(new DiagnosticProposal(
            "INDEX_SQL_CANDIDATE", "智能索引与 T-SQL 关联建议", ddl, IssueSeverity.Warning)
        {
            Scope = RuleScope.Statement,
            Evidence = [new("Target", "[db.one].[sales].[Order.Detail]", "StatementText", context.Location),
                new("Column[0]/EQUALITY", "K]x", "StatementText", context.Location),
                new("Column[1]/INCLUDE", "V]x", "StatementText", context.Location)]
        }), RuleScope.Statement));
        var report = engine.AnalyzePlanDetailed(document, Ns);
        var workspace = new PlanWorkspaceViewModel();
        workspace.Open(document, report, []);
        var issue = workspace.Findings.Single();
        issue.ObjectLabel.Should().Contain("Order.Detail");
        issue.EvidenceSummary.Should().Contain("[K]]x]").And.Contain("[V]]x]").And.Contain("SQL 语法推导").And.NotContain("CREATE NONCLUSTERED");
        issue.ScopeLabel.Should().Be("语句 1");
        issue.Diagnostic!.Summary.Should().Be(ddl);
        issue.Details.Should().Contain(ddl);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NodeWithoutFindings_KeepsIncompleteChecksAndHealthLimitVisible(bool failed)
    {
        var document = TwoPlans();
        var report = Engine(new NativeRule("TEST_INCOMPLETE", _ => failed
            ? throw new InvalidOperationException("synthetic failed check")
            : RuleEvaluation.Skipped("RULE_MISSING_EVIDENCE", "未采集运行证据"))).AnalyzePlanDetailed(document, Ns);
        var workspace = new PlanWorkspaceViewModel();
        workspace.Open(document, report, []);
        workspace.NavigateOperator(workspace.Selection!.Operators.Single());

        workspace.OperatorFindings.Should().BeEmpty();
        workspace.OperatorStatusSummary.Should().Contain("0 个所属问题").And.Contain("当前范围检查")
            .And.Contain(failed ? "1 项检查失败" : "1 项未执行").And.Contain("检查未完成").And.Contain("不代表计划健康");
        workspace.HasDetailReasons.Should().BeFalse("the status summary does not create a diagnostic form");
    }

    [Fact]
    public void SqlIndexCard_QuotesRealProducerColumnNamesOnlyOnce()
    {
        var document = IndexTargetIdentityTests.Fixture();
        var report = Engine(new SargableIndexRecommendationRule()).AnalyzePlanDetailed(document, Ns);
        string original = JsonSerializer.Serialize(report);
        var workspace = new PlanWorkspaceViewModel();
        workspace.Open(document, report, []);
        var issue = workspace.Findings.Single(finding => finding.Diagnostic?.SemanticCode == "INDEX_SQL_CANDIDATE");

        issue.Evidence.Should().Contain(evidence => evidence.Name.StartsWith("Column[", StringComparison.Ordinal) && evidence.Value == "[K]");
        issue.EvidenceSummary.Should().Contain("[K]").And.Contain("[R]]ange]").And.Contain("[V]")
            .And.NotContain("[[K]]]").And.NotContain("[[R]]]]ange]]]").And.NotContain("[[V]]]");
        issue.Details.Should().Contain(issue.Diagnostic!.Summary);
        JsonSerializer.Serialize(report).Should().Be(original);
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData("invalid", 10)]
    [InlineData(null, 0)]
    [InlineData("invalid", 0)]
    public void ActualRowsRemainVisibleWhenOnlyTheEstimateIsUnavailable(string? estimate, int actualRows)
    {
        string estimateAttribute = estimate == null ? "" : $" EstimateRows='{estimate}'";
        var document = SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap(
            $"<StmtSimple><QueryPlan><RelOp NodeId='0' PhysicalOp='Constant Scan'{estimateAttribute}>" +
            $"<RunTimeInformation><RunTimeCountersPerThread Thread='0' ActualRows='{actualRows}' ActualExecutions='1'/></RunTimeInformation>" +
            "</RelOp></QueryPlan></StmtSimple>"));
        var report = Engine().AnalyzePlanDetailed(document, Ns);
        var element = document.Descendants(Ns + "RelOp").Single();
        var node = new PlanGraphNodeUiActionService().CreateNodeFromRelOp(element, Ns, 10, 1000, report);
        node.ViewMode = DiagramViewMode.Rows;
        var workspace = new PlanWorkspaceViewModel();
        workspace.Open(document, report, []);
        workspace.NavigateOperator(element);

        node.HasComparableRows.Should().BeFalse();
        node.ComparableActualRows.Should().Be(actualRows, "the actual column sort value does not depend on the estimate");
        node.ComparableActualRowsDisplay.Should().Be(actualRows.ToString());
        node.PrimaryDisplayValue.Should().Be($"实 {actualRows} / 估 N/A · N/A");
        node.RowEstimateRatio.Should().BeNull();
        workspace.DetailFacts.Single(fact => fact.Name == "实际输出行数（每次执行）").Value.Should().Be($"{actualRows} 行/次");
        workspace.DetailFacts.Single(fact => fact.Name == "估算输出行数（每次执行）").Value.Should()
            .Contain(estimate == null ? "未采集" : "无效");
    }

    [Fact]
    public void NonSargableCard_ShowsTheRealRuleExpressionInsteadOfAnUnresolvedIndexCandidate()
    {
        var document = SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap("""
            <StmtSimple StatementText="SELECT Name, Age FROM Users WHERE UserID = 123 AND UPPER(Email) = 'TEST@TEST.COM'">
              <QueryPlan><RelOp NodeId="1" PhysicalOp="Index Scan" LogicalOp="Index Scan" EstimateRows="100">
                <IndexScan><Object Database="[TestDb]" Schema="[dbo]" Table="[Users]"/></IndexScan>
                <OutputList><ColumnReference Table="[Users]" Column="Email"/></OutputList>
              </RelOp></QueryPlan>
            </StmtSimple>
            """));
        var report = Engine(new SargableIndexRecommendationRule()).AnalyzePlanDetailed(document, Ns);
        string original = JsonSerializer.Serialize(report);
        var workspace = new PlanWorkspaceViewModel();
        workspace.Open(document, report, []);
        var issue = workspace.Findings.Single(finding => finding.Diagnostic?.SemanticCode == "INDEX_NON_SARGABLE_EXPRESSION");
        var expression = issue.Evidence.Single(evidence => evidence.Name == "Expression").Value!;

        expression.Should().ContainEquivalentOf("UPPER");
        issue.EvidenceSummary.Should().Contain(expression).And.Contain("语法候选")
            .And.NotContain("索引候选").And.NotContain("尚未唯一确认");
        issue.Details.Should().Contain(issue.Diagnostic!.Summary);
        JsonSerializer.Serialize(report).Should().Be(original);
    }

    [Fact]
    public void OperatorScope_WithUnresolvableCompleteKey_IsNotAConfirmedNode()
    {
        var document = TwoPlans();
        var original = Engine(new NativeRule("TEST_NODE", context => RuleEvaluation.Hit(Observation(context)))).AnalyzePlanDetailed(document, Ns);
        var first = original.Diagnostics.First();
        var unresolved = first.Location with { Operator = first.Location.Operator! with { OperatorOrdinal = 999 } };
        var diagnostic = new PlanDiagnostic("unresolved", new("test", "Orphan", "unknown operator", IssueSeverity.Warning) { Scope = RuleScope.Operator },
            unresolved, first.Origins, []);
        var report = new PlanDiagnosticReport(original.Context, [], [diagnostic]);
        var workspace = new PlanWorkspaceViewModel();
        workspace.Open(document, report, []);
        workspace.Findings.Single().ScopeLabel.Should().Be("算子范围待确认");
        PlanDiagnosticPresentationIndex.For(report).ForOperator(first.Location.Operator).OwnedFindings.Should().BeEmpty();
    }

    [Fact]
    public void CapturedIndexCard_ResolvesOnlyExactTargetAndScopeAndReportsAmbiguousCandidates()
    {
        var document = IndexTargetIdentityTests.Fixture();
        var model = PlanIdentityAdapter.GetDocument(document)!;
        var indexes = PlanDiagnosticAnalyzer.ExtractMissingIndexes(document, Ns);
        var source = Engine(new MissingIndexRule()).AnalyzePlanDetailed(document, Ns);
        var original = source.Diagnostics.Single();
        var first = indexes[0];
        var op = model.Operators.First(item => item.Key.QueryPlan == first.Location!.QueryPlan);
        var scopedDiagnostic = new PlanDiagnostic("index-scoped", new("captured-index", "索引建议", original.Summary, IssueSeverity.Warning) { Scope = RuleScope.QueryPlan },
            first.Location!, original.Origins, op.Objects);
        var scopedReport = new PlanDiagnosticReport(source.Context, [], [scopedDiagnostic]);
        var workspace = new PlanWorkspaceViewModel();
        workspace.Open(document, scopedReport, indexes);
        var issue = workspace.Findings.Single();
        issue.EvidenceSummary.Should().Contain("[Order.Detail]").And.Contain("[K]").And.Contain("[R]]ange]").And.Contain("[V]")
            .And.Contain("SQL Server 优化器建议").And.NotContain("CREATE");
        issue.Details.Should().Contain(original.Summary);

        // Same local table name, but other schema/database or QueryPlan, cannot be borrowed.
        var wrongSchema = new MissingIndexSuggestion { ObjectIdentity = indexes[1].ObjectIdentity, Location = first.Location, KeyColumns = indexes[1].KeyColumns };
        var wrongDatabase = new MissingIndexSuggestion { ObjectIdentity = indexes[2].ObjectIdentity, Location = first.Location, KeyColumns = indexes[2].KeyColumns };
        var wrongQueryPlan = new MissingIndexSuggestion { ObjectIdentity = first.ObjectIdentity, Location = indexes[3].Location, KeyColumns = first.KeyColumns };
        workspace.Open(document, scopedReport, [wrongSchema, wrongDatabase, wrongQueryPlan]);
        workspace.Findings.Single().EvidenceSummary.Should().Contain("尚未唯一确认");
        workspace.Open(document, scopedReport, [first, first]);
        workspace.Findings.Single().EvidenceSummary.Should().Contain("2 项索引候选");

        var unresolved = new PlanDiagnostic("index-unresolved", new("INDEX_TARGET_UNRESOLVED", "索引目标待确认", "原始证据", IssueSeverity.Warning) { Scope = RuleScope.QueryPlan },
            first.Location!, original.Origins, []);
        workspace.Open(document, new PlanDiagnosticReport(source.Context, [], [unresolved]), indexes);
        workspace.Findings.Single().EvidenceSummary.Should().Contain("未生成可应用的索引 DDL");
    }

    private static NativeRule BroadRule(string id, RuleScope scope) => new(id, context =>
        RuleEvaluation.Hit(new DiagnosticProposal(id, id, "broad diagnostic", IssueSeverity.Warning)
        {
            Scope = scope,
            Evidence = context.Analysis.Model.Operators.Where(op => scope == RuleScope.Plan
                || scope == RuleScope.Statement && op.Key.QueryPlan.Statement == context.Location.Statement
                || scope == RuleScope.QueryPlan && op.Key.QueryPlan == context.Location.QueryPlan)
                .Select(op => new DiagnosticEvidence("operator", op.Key.NodeId, "RelOp", op.Location)).ToArray()
        }), scope);

    private static XDocument TwoPlans() => SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap(string.Concat(Enumerable.Range(1, 2).Select(_ => """
        <StmtSimple StatementText="SELECT 1"><QueryPlan><RelOp NodeId="0" PhysicalOp="Index Seek" EstimateRows="1">
        <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="0" ActualExecutions="1"/></RunTimeInformation>
        </RelOp></QueryPlan></StmtSimple>
        """))));
}
