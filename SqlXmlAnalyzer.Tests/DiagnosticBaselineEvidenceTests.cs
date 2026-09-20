using System.Xml.Linq;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Comparison;
using SqlXmlAnalyzer.Core.Configuration;
using SqlXmlAnalyzer.Core.Rules;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class DiagnosticBaselineEvidenceTests
{
    [Fact]
    public void Compare_LegacyHighCostChangeIsEvidenceChanged()
    {
        var before = Capture(Constant("0", "1"), new HighCostOperatorRule());
        var after = Capture(Constant("0", "5"), new HighCostOperatorRule());
        AssertChange(before, after, "EvidenceChanged");
    }

    [Fact]
    public void Compare_HighCostFormattingAndNodeRenumberingRemainUnchanged()
    {
        var before = Capture(Constant("0", "1"), new HighCostOperatorRule());
        var after = Capture(Constant("99", "1.0000"), new HighCostOperatorRule(), sql: " select  @p , @q /* presentation */");
        AssertChange(before, after, "Unchanged");
    }

    [Fact]
    public void Compare_TiedHighCostOperatorsCompareTheActuallySelectedTopFive()
    {
        string Operators(int nodeOffset, bool reverse = false)
        {
            IEnumerable<int> indices = Enumerable.Range(1, 6);
            if (reverse) indices = indices.Reverse();
            string children = string.Concat(indices.Select(i => Scan((i + nodeOffset).ToString(), "T" + i, "1")
                .Replace("EstimateRows=\"1\"", "EstimateRows=\"1\" EstimateCPU=\"1\" EstimateIO=\"0\" EstimatedTotalSubtreeCost=\"1\"", StringComparison.Ordinal)));
            return $"<RelOp NodeId='{nodeOffset}' PhysicalOp='Nested Loops' LogicalOp='Inner Join'><NestedLoops>{children}</NestedLoops></RelOp>";
        }
        var before = Capture(Operators(0), new HighCostOperatorRule());
        var renumbered = Capture(Operators(20), new HighCostOperatorRule());
        var otherTopFive = Capture(Operators(20, reverse: true), new HighCostOperatorRule());
        AssertChange(before, renumbered, "Unchanged");
        AssertChange(before, otherTopFive, "EvidenceChanged");
    }

    [Fact]
    public void Compare_ParameterValuesRemainAssociatedWithTheirNames()
    {
        var before = Capture(Parameters("3", "4") + Constant(), new ParameterSniffingRule());
        var after = Capture(Parameters("4", "3") + Constant(), new ParameterSniffingRule());
        AssertChange(before, after, "EvidenceChanged");
    }

    [Fact]
    public void Compare_ParameterOrderAndEquivalentLiteralRenderingRemainUnchanged()
    {
        var before = Capture(Parameters("3", "4") + Constant(), new ParameterSniffingRule());
        var after = Capture(Parameters("((+003))", "(+004)", reverse: true) + Constant("81"), new ParameterSniffingRule());
        AssertChange(before, after, "Unchanged");
    }

    [Fact]
    public void Compare_UnsupportedParameterTypePreservesObservedLiteralChanges()
    {
        var before = Capture(Parameters("first", "second", dataType: "unknown") + Constant(), new ParameterSniffingRule());
        var after = Capture(Parameters("second", "first", dataType: "unknown") + Constant(), new ParameterSniffingRule());
        AssertChange(before, after, "EvidenceChanged");
    }

    [Theory]
    [InlineData("CustomerType", "customertype")]
    [InlineData("[Customer Type]", "[CustomerType]")]
    public void Compare_UnknownParameterTypesPreserveTheirIdentifierSpelling(string firstType, string secondType)
    {
        var before = Capture(Parameters("first", "second", dataType: firstType) + Constant(), new ParameterSniffingRule());
        var after = Capture(Parameters("first", "second", dataType: secondType) + Constant(), new ParameterSniffingRule());
        AssertChange(before, after, "EvidenceChanged");
    }

    [Fact]
    public void Compare_OperatorMetricsRemainAssociatedWithSemanticOperators()
    {
        var before = Capture(Parameters("3", "4") + Join("1000", "2000"), new ParameterSniffingRule());
        var after = Capture(Parameters("3", "4") + Join("2000", "1000"), new ParameterSniffingRule());
        AssertChange(before, after, "EvidenceChanged");
    }

    [Fact]
    public void Compare_OperatorMetricsIgnoreNodeRenumbering()
    {
        var before = Capture(Parameters("3", "4") + Join("1000", "2000"), new ParameterSniffingRule());
        var after = Capture(Parameters("3", "4") + Join("1000", "2000", nodeOffset: 10), new ParameterSniffingRule());
        AssertChange(before, after, "Unchanged");
    }

    [Fact]
    public void Compare_StatisticsChangeIsEvidenceChanged()
    {
        var before = Capture(Statistics("2000", "10") + Constant(), new StatsUsageRule());
        var after = Capture(Statistics("4000", "15") + Constant(), new StatsUsageRule());
        AssertChange(before, after, "EvidenceChanged");
    }

    [Fact]
    public void Compare_StatisticsNumericRenderingRemainsUnchanged()
    {
        var before = Capture(Statistics("2000", "10") + Constant(), new StatsUsageRule());
        var after = Capture(Statistics("02000", "10.0") + Constant("7"), new StatsUsageRule());
        AssertChange(before, after, "Unchanged");
    }

    [Fact]
    public void Compare_OtherLegacyRulesCaptureSourceFactsInsteadOfOnlySourceLocation()
    {
        var before = Capture(Scan("1", "T", "1", "2000"), new TableScanRule());
        var after = Capture(Scan("1", "T", "1", "4000"), new TableScanRule());
        AssertChange(before, after, "EvidenceChanged");
    }

    [Fact]
    public void Compare_LegacySourceFactsIgnoreNodeIdsSqlPresentationAndAttributeOrder()
    {
        string scan = Scan("1", "T", "1", "2000");
        var before = Capture(scan, new TableScanRule());
        var after = Capture(scan.Replace("NodeId=\"1\" PhysicalOp=\"Table Scan\"", "PhysicalOp=\"Table Scan\" NodeId=\"44\"", StringComparison.Ordinal),
            new TableScanRule(), sql: "SELECT /* comment */ @p,@q");
        AssertChange(before, after, "Unchanged");
    }

    [Fact]
    public void Compare_LegacyScopeCapturesParentStatementFactsReadByCacheRule()
    {
        var before = Capture(Constant(), new CacheAndRecompileRule(), statementAttributes: "StatementOptmLevel='FULL' StatementSubTreeCost='100'");
        var after = Capture(Constant(), new CacheAndRecompileRule(), statementAttributes: "StatementOptmLevel='FULL' StatementSubTreeCost='200'");
        AssertChange(before, after, "EvidenceChanged");
    }

    [Fact]
    public void Compare_LegacyScopeIgnoresTypedScalarRenderingButPreservesExpressionFacts()
    {
        string Operator(string rendering, string constant) => $"""
            <RelOp NodeId="0" PhysicalOp="Constant Scan" LogicalOp="Constant Scan"><ConstantScan>
              <DefinedValues><DefinedValue><ScalarOperator ScalarString="{rendering}"><Const ConstValue="{constant}"/></ScalarOperator></DefinedValue></DefinedValues>
            </ConstantScan></RelOp>
            """;
        var before = Capture(Operator("(1)", "(1)"), new LegacyScopeRule());
        var rendered = Capture(Operator("(( 1 ))", "(1)"), new LegacyScopeRule());
        var changed = Capture(Operator("(2)", "(2)"), new LegacyScopeRule());
        AssertChange(before, rendered, "Unchanged");
        AssertChange(before, changed, "EvidenceChanged");
    }

    [Fact]
    public void Compare_LegacyScopeRetainsScalarTextWhenTypedStructureIsUnknown()
    {
        string Operator(string rendering) => $"""
            <RelOp NodeId="0" PhysicalOp="Constant Scan" LogicalOp="Constant Scan"><ConstantScan>
              <DefinedValues><DefinedValue><ScalarOperator ScalarString="{rendering}"><FutureExpression/></ScalarOperator></DefinedValue></DefinedValues>
            </ConstantScan></RelOp>
            """;
        AssertChange(Capture(Operator("first"), new LegacyScopeRule()), Capture(Operator("second"), new LegacyScopeRule()), "EvidenceChanged");
    }

    [Fact]
    public void Compare_LegacyScopeKeepsParameterAssociationsWhenContainerOrderChanges()
    {
        var before = Capture(Parameters("3", "4") + Constant(), new LegacyScopeRule());
        var reordered = Capture(Parameters("3", "4", reverse: true) + Constant(), new LegacyScopeRule());
        var swapped = Capture(Parameters("4", "3") + Constant(), new LegacyScopeRule());
        AssertChange(before, reordered, "Unchanged");
        AssertChange(before, swapped, "EvidenceChanged");
    }

    [Fact]
    public void Compare_LegacyDocumentScopeKeepsSqlAssociatedWithEachStatementsFacts()
    {
        XDocument Document(string firstSql, string secondSql) => SafeXmlHelper.ParseSafe($"""
            <ShowPlanXML xmlns="{InputRecognitionService.ShowPlanNamespace}"><BatchSequence><Batch><Statements>
              <StmtSimple StatementText="{firstSql}"><QueryPlan>{Constant("0", "1")}</QueryPlan></StmtSimple>
              <StmtSimple StatementText="{secondSql}"><QueryPlan>{Constant("0", "2")}</QueryPlan></StmtSimple>
            </Statements></Batch></BatchSequence></ShowPlanXML>
            """);
        var before = CaptureDocument(Document("SELECT @p", "SELECT @q"), new LegacyScopeRule(RuleScope.Plan));
        var after = CaptureDocument(Document("SELECT @q", "SELECT @p"), new LegacyScopeRule(RuleScope.Plan));
        AssertChange(before, after, "EvidenceChanged");
    }

    private static void AssertChange(DiagnosticBaseline before, DiagnosticBaseline after, string kind)
    {
        before.Entries.Should().ContainSingle();
        after.Entries.Should().ContainSingle();
        var comparison = DiagnosticBaselineComparer.Compare(before, after);
        comparison.Complete.Should().BeTrue();
        comparison.ExitCode.Should().Be(0);
        comparison.Changes.Should().ContainSingle(c => c.Kind == kind);
    }

    private static DiagnosticBaseline Capture(string query, IPlanAnalyzerRule rule, string sql = "SELECT @p, @q", string statementAttributes = "")
    {
        var document = SafeXmlHelper.ParseSafe($"""
            <ShowPlanXML xmlns="{InputRecognitionService.ShowPlanNamespace}"><BatchSequence><Batch><Statements>
              <StmtSimple StatementText="{sql}" {statementAttributes}><QueryPlan>{query}</QueryPlan></StmtSimple>
            </Statements></Batch></BatchSequence></ShowPlanXML>
            """);
        return CaptureDocument(document, rule);
    }

    private static DiagnosticBaseline CaptureDocument(XDocument document, IPlanAnalyzerRule rule)
    {
        var model = PlanIdentityAdapter.GetDocument(document)!;
        var engine = new RuleEngine(configuration: RuleConfigurationDocument.Defaults);
        engine.RegisterRule(rule);
        var report = engine.AnalyzePlanDetailed(document, document.Root!.Name.Namespace, model);
        report.HasFailures.Should().BeFalse();
        return DiagnosticBaselineCapture.Create([new("input", document, model, report)], RuleConfigurationDocument.Defaults.Fingerprint,
            engine.RegisteredRules.ToDictionary(r => r.RuleId, r => r.Metadata.Version));
    }

    private static string Constant(string node = "0", string cost = "1") => $"""
        <RelOp NodeId="{node}" PhysicalOp="Constant Scan" LogicalOp="Constant Scan" EstimateCPU="{cost}" EstimateIO="0" EstimatedTotalSubtreeCost="{cost}"><ConstantScan/></RelOp>
        """;

    private static string Parameters(string first, string second, bool reverse = false, string dataType = "int")
    {
        string p = $"<ColumnReference Column='@p' ParameterDataType='{dataType}' ParameterCompiledValue='1' ParameterRuntimeValue='{first}'/>";
        string q = $"<ColumnReference Column='@q' ParameterDataType='{dataType}' ParameterCompiledValue='2' ParameterRuntimeValue='{second}'/>";
        return "<ParameterList>" + (reverse ? q + p : p + q) + "</ParameterList>";
    }

    private static string Join(string first, string second, int nodeOffset = 0) => $"""
        <RelOp NodeId="{nodeOffset}" PhysicalOp="Nested Loops" LogicalOp="Inner Join"><NestedLoops>
          {Scan((nodeOffset + 1).ToString(), "T", first)}{Scan((nodeOffset + 2).ToString(), "U", second)}
        </NestedLoops></RelOp>
        """;

    private static string Scan(string node, string table, string actual, string estimate = "1") => $"""
        <RelOp NodeId="{node}" PhysicalOp="Table Scan" LogicalOp="Table Scan" EstimateRows="{estimate}" TableCardinality="{estimate}">
          <RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="{actual}" ActualExecutions="1"/></RunTimeInformation>
          <TableScan><Object Server="[s]" Database="[d]" Schema="[dbo]" Table="[{table}]"/></TableScan>
        </RelOp>
        """;

    private static string Statistics(string modifications, string sampling) => $"""
        <OptimizerStatsUsage><StatisticsInfo Database="[d]" Schema="[dbo]" Table="[T]" Statistics="[IX_T]"
            ModificationCount="{modifications}" SamplingPercent="{sampling}"/></OptimizerStatsUsage>
        """;

    private sealed class LegacyScopeRule(RuleScope scope = RuleScope.QueryPlan) : IPlanAnalyzerRule
    {
        public string RuleId => "RULE_LEGACY_BASELINE_EVIDENCE_TEST";
        public string Name => "Legacy evidence test";
        public string Description => "Exercises a legacy QueryPlan source scope without using display text.";
        public RuleMetadata Metadata => new(RuleId, RuleCategory.AntiPattern, scope, "Info", Description);
        public AnalysisResult Analyze(XElement relOp, XNamespace ns) => new()
            { RuleId = RuleId, Title = "Legacy fixture", Message = "Display-only explanation", Severity = "Info" };
    }
}
