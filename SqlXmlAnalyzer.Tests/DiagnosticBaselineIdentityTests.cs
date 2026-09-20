using System.IO;
using System.Xml.Linq;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Comparison;
using SqlXmlAnalyzer.Core.Configuration;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Rules;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class DiagnosticBaselineIdentityTests
{
    private const string Ns = InputRecognitionService.ShowPlanNamespace;
    private static readonly IReadOnlyDictionary<string, string> Versions = new Dictionary<string, string>
        { [IdentityRule.Id] = "1.0.0" };

    [Fact]
    public void Capture_DuplicateScanIdentitiesRemainUnmatchedWhenOnlyOneBranchReportsAnIssue()
    {
        string Join(bool firstIsAffected) => $"""
            <RelOp NodeId="0" PhysicalOp="Nested Loops" LogicalOp="Inner Join"><NestedLoops>
              {Scan("1", rows: firstIsAffected ? "10000" : "1")}
              {Scan("2", rows: firstIsAffected ? "1" : "10000")}
            </NestedLoops></RelOp>
            """;
        var before = Capture(Build(Join(true)), RuleScope.Operator, onlyAffectedRows: true);
        var after = Capture(Build(Join(false)), RuleScope.Operator, onlyAffectedRows: true);
        before.Entries.Should().ContainSingle();
        after.Entries.Should().ContainSingle();
        var comparison = DiagnosticBaselineComparer.Compare(before, after);
        comparison.ExitCode.Should().Be(2);
        comparison.Complete.Should().BeFalse();
        comparison.Changes.Should().HaveCount(2).And.OnlyContain(change => change.Kind == "Unmatched");
    }

    [Theory]
    [InlineData(RuleScope.Operator)]
    [InlineData(RuleScope.QueryPlan)]
    [InlineData(RuleScope.Statement)]
    [InlineData(RuleScope.Plan)]
    public void Capture_IncompleteObjectIdentityCannotBeMatchedAcrossInputs(RuleScope scope)
    {
        var before = Capture(Build(Scan("1", database: null)), scope);
        var after = Capture(Build(Scan("81", database: null)), scope);
        var comparison = DiagnosticBaselineComparer.Compare(before, after);
        comparison.ExitCode.Should().Be(2);
        comparison.Changes.Should().OnlyContain(change => change.Kind == "Unmatched");
    }

    [Theory]
    [InlineData(RuleScope.Operator)]
    [InlineData(RuleScope.QueryPlan)]
    [InlineData(RuleScope.Statement)]
    [InlineData(RuleScope.Plan)]
    public void Capture_DispatcherAndVariantAreDifferentDiagnosticIdentities(RuleScope scope)
    {
        const string dispatcher = """
            <Dispatcher><ParameterSensitivePredicate LowBoundary="1" HighBoundary="100">
              <Predicate><ScalarOperator ScalarString="[dbo].[T].[Id]=[@p]"/></Predicate>
            </ParameterSensitivePredicate></Dispatcher>
            """;
        var parent = Capture(Build(Scan("0"), statementMetadata: dispatcher), scope);
        var variant = Capture(Build(Scan("0"), queryAttributes: "QueryVariantID='1'"), scope);
        var changes = DiagnosticBaselineComparer.Compare(parent, variant).Changes;
        changes.Should().HaveCount(2).And.NotContain(change => change.Kind == "Unchanged");
    }

    [Theory]
    [InlineData(RuleScope.Operator)]
    [InlineData(RuleScope.QueryPlan)]
    [InlineData(RuleScope.Statement)]
    [InlineData(RuleScope.Plan)]
    public void Capture_XmlVariantIdChangeDoesNotReuseAnotherVariantsDiagnostic(RuleScope scope)
    {
        var first = Capture(Build(Scan("0"), queryAttributes: "QueryVariantID='1'"), scope);
        var second = Capture(Build(Scan("0"), queryAttributes: "QueryVariantID='2'"), scope);
        var changes = DiagnosticBaselineComparer.Compare(first, second).Changes;
        changes.Should().HaveCount(2).And.NotContain(change => change.Kind == "Unchanged");
    }

    [Theory]
    [InlineData(RuleScope.Operator)]
    [InlineData(RuleScope.QueryPlan)]
    [InlineData(RuleScope.Statement)]
    [InlineData(RuleScope.Plan)]
    public void Capture_UncertainVariantIdentityCannotProduceSuccessfulMatching(RuleScope scope)
    {
        var first = Capture(Build(Scan("0"), queryAttributes: "QueryVariantID='invalid'"), scope);
        var second = Capture(Build(Scan("99"), queryAttributes: "QueryVariantID='invalid'"), scope);
        var comparison = DiagnosticBaselineComparer.Compare(first, second);
        comparison.ExitCode.Should().Be(2);
        comparison.Changes.Should().HaveCount(2).And.OnlyContain(c => c.Kind == "Unmatched");
    }

    [Fact]
    public void Capture_PlanIdentityPreservesTheAssociationBetweenSqlAndVariant()
    {
        var before = Capture(MultiStatementVariants(1, 2), RuleScope.Plan);
        var after = Capture(MultiStatementVariants(2, 1), RuleScope.Plan);
        var comparison = DiagnosticBaselineComparer.Compare(before, after);
        comparison.ExitCode.Should().Be(1);
        comparison.Changes.Should().ContainSingle(c => c.Kind == "Added" && c.Blocks);
        comparison.Changes.Should().ContainSingle(c => c.Kind == "Resolved");
    }

    [Fact]
    public void Capture_PlanIdentityIgnoresStatementOrderWithoutLosingVariantAssociation()
    {
        var beforeDocument = MultiStatementVariants(1, 2);
        var afterDocument = MultiStatementVariants(1, 2);
        var statements = afterDocument.Descendants(XName.Get("Statements", Ns)).Single();
        var children = statements.Elements().Reverse().ToArray();
        statements.RemoveNodes();
        statements.Add(children);
        var comparison = DiagnosticBaselineComparer.Compare(Capture(beforeDocument, RuleScope.Plan), Capture(afterDocument, RuleScope.Plan));
        comparison.ExitCode.Should().Be(0);
        comparison.Changes.Should().ContainSingle().Which.Kind.Should().Be("Unchanged");
    }

    private static XDocument MultiStatementVariants(int first, int second)
    {
        var document = Build(Scan("0"), queryAttributes: $"QueryVariantID='{first}'");
        var other = Build(Scan("99"), queryAttributes: $"QueryVariantID='{second}'")
            .Descendants(XName.Get("StmtSimple", Ns)).Single();
        other.SetAttributeValue("StatementText", "SELECT * FROM dbo.T WHERE Id = @other");
        document.Descendants(XName.Get("Statements", Ns)).Single().Add(new XElement(other));
        return document;
    }

    [Fact]
    public void Capture_RejectsAReportProducedForAnotherDocument()
    {
        var first = Analyze(Build(Scan("0")), RuleScope.QueryPlan);
        var second = Analyze(Build(Scan("0")), RuleScope.QueryPlan);
        Action capture = () => Create(second with { Report = first.Report });
        capture.Should().Throw<InvalidDataException>().WithMessage("BASELINE_SOURCE_MISMATCH*");
    }

    [Fact]
    public void Capture_RejectsAPlanDocumentPairedWithAnotherXmlSource()
    {
        var first = Analyze(Build(Scan("0")), RuleScope.QueryPlan);
        Action capture = () => Create(first with { Document = Build(Scan("0")) });
        capture.Should().Throw<InvalidDataException>().WithMessage("BASELINE_SOURCE_MISMATCH*");
    }

    [Fact]
    public void Capture_RejectsSourceMutationAfterTheReportWasProduced()
    {
        var capture = Analyze(Build(Scan("0")), RuleScope.Operator);
        capture.Document.Descendants(XName.Get("Object", Ns)).Single().SetAttributeValue("Table", "[Changed]");
        Action read = () => Create(capture);
        read.Should().Throw<InvalidDataException>().WithMessage("PLAN_SOURCE_CHANGED*");
    }

    [Theory]
    [InlineData(RuleScope.Operator)]
    [InlineData(RuleScope.QueryPlan)]
    [InlineData(RuleScope.Statement)]
    [InlineData(RuleScope.Plan)]
    public void Capture_ChangedPredicateConstantDoesNotMatchDespiteIdenticalSqlAndNodeId(RuleScope scope)
    {
        var before = Capture(Build(Scan("0", constant: "(1)")), scope);
        var after = Capture(Build(Scan("0", constant: "(2)")), scope);
        var changes = DiagnosticBaselineComparer.Compare(before, after).Changes;
        changes.Should().ContainSingle(change => change.Kind == "Resolved");
        changes.Should().ContainSingle(change => change.Kind == "Added");
        changes.Should().NotContain(change => change.Kind == "Unchanged");
    }

    [Theory]
    [InlineData(RuleScope.Operator)]
    [InlineData(RuleScope.QueryPlan)]
    [InlineData(RuleScope.Statement)]
    [InlineData(RuleScope.Plan)]
    public void Capture_ChangedDatabaseObjectDoesNotMatchUnqualifiedSql(RuleScope scope)
    {
        var before = Capture(Build(Scan("0", database: "[DatabaseA]")), scope);
        var after = Capture(Build(Scan("0", database: "[DatabaseB]")), scope);
        var changes = DiagnosticBaselineComparer.Compare(before, after).Changes;
        changes.Should().ContainSingle(change => change.Kind == "Resolved");
        changes.Should().ContainSingle(change => change.Kind == "Added");
        changes.Should().NotContain(change => change.Kind == "Unchanged");
    }

    [Theory]
    [InlineData(RuleScope.Operator)]
    [InlineData(RuleScope.QueryPlan)]
    [InlineData(RuleScope.Statement)]
    [InlineData(RuleScope.Plan)]
    public void Capture_NodeRenumberingAndScalarRenderingChangePreserveTypedPredicateIdentity(RuleScope scope)
    {
        var before = Capture(Build(Scan("0", scalarRendering: "[T].[Id]=(1)")), scope);
        var after = Capture(Build(Scan("99", scalarRendering: "([T].[Id] = (1))")), scope);
        var comparison = DiagnosticBaselineComparer.Compare(before, after);
        comparison.ExitCode.Should().Be(0);
        comparison.Changes.Should().ContainSingle().Which.Kind.Should().Be("Unchanged");
    }

    private static XDocument Build(string operators, string queryAttributes = "", string statementMetadata = "") =>
        SafeXmlHelper.ParseSafe($"""
            <ShowPlanXML xmlns="{Ns}"><BatchSequence><Batch><Statements>
              <StmtSimple StatementId="1" StatementText="SELECT * FROM dbo.T WHERE Id = @p">
                {statementMetadata}<QueryPlan {queryAttributes}>{operators}</QueryPlan>
              </StmtSimple>
            </Statements></Batch></BatchSequence></ShowPlanXML>
            """);

    private static string Scan(string node, string? database = "[DatabaseA]", string constant = "(1)",
        string rows = "10000", string scalarRendering = "[T].[Id]=(1)") => $"""
        <RelOp NodeId="{node}" PhysicalOp="Table Scan" LogicalOp="Table Scan" EstimateRows="1">
          <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="{rows}" ActualExecutions="1"/></RunTimeInformation>
          <TableScan>
            <Object Server="[ServerA]" {(database == null ? "" : $"Database='{database}'")} Schema="[dbo]" Table="[T]"/>
            <Predicate><ScalarOperator ScalarString="{scalarRendering}"><Compare CompareOp="EQ">
              <ScalarOperator><Identifier><ColumnReference Schema="[dbo]" Table="[T]" Column="Id"/></Identifier></ScalarOperator>
              <ScalarOperator><Const ConstValue="{constant}"/></ScalarOperator>
            </Compare></ScalarOperator></Predicate>
          </TableScan>
        </RelOp>
        """;

    private static DiagnosticBaseline Capture(XDocument document, RuleScope scope, bool onlyAffectedRows = false) =>
        Create(Analyze(document, scope, onlyAffectedRows));

    private static BaselineCapture Analyze(XDocument document, RuleScope scope, bool onlyAffectedRows = false)
    {
        var model = PlanIdentityAdapter.GetDocument(document)!;
        var engine = new RuleEngine(configuration: RuleConfigurationDocument.Defaults);
        engine.RegisterRule(new IdentityRule(scope, onlyAffectedRows));
        var report = engine.AnalyzePlanDetailed(document, document.Root!.Name.Namespace, model);
        report.FailedCount.Should().Be(0);
        return new("input", document, model, report);
    }

    private static DiagnosticBaseline Create(BaselineCapture capture) => DiagnosticBaselineCapture.Create(
        [capture], RuleConfigurationDocument.Defaults.Fingerprint, Versions);

    private sealed class IdentityRule(RuleScope scope, bool onlyAffectedRows) : IPlanAnalyzerRule
    {
        public const string Id = "RULE_BASELINE_IDENTITY_TEST";
        public string RuleId => Id;
        public string Name => "Baseline identity fixture";
        public string Description => "Publishes one fixed diagnostic at the requested public rule scope.";
        public RuleMetadata Metadata => new(Id, RuleCategory.Cardinality, scope, "Warning", Description);

        public RuleEvaluation Evaluate(RuleAnalysisContext context)
        {
            if (onlyAffectedRows && context.Facts?.OutputRows.Value != 10000m) return RuleEvaluation.NoHit();
            return RuleEvaluation.Hit(new DiagnosticProposal("TEST_IDENTITY", "Observed condition", "Synthetic evidence", IssueSeverity.Warning)
            {
                Evidence = [new("Observed", "1", "Synthetic identity fixture", context.Location)]
            });
        }
    }
}
