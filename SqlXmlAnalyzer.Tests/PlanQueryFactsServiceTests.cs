using System.Xml.Linq;
using System.Xml.Schema;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanQueryFactsServiceTests
{
    private static readonly XNamespace Ns = InputRecognitionService.ShowPlanNamespace;

    [Fact]
    public void Read_DuplicateOrMissingParameterIdentityDoesNotConfirmDifferences()
    {
        var facts = Read("""
            <ParameterList>
              <ColumnReference Column="@p" ParameterDataType="int" ParameterCompiledValue="1" ParameterRuntimeValue="2"/>
              <ColumnReference Column="@p" ParameterDataType="int" ParameterCompiledValue="3" ParameterRuntimeValue="4"/>
              <ColumnReference ParameterDataType="int" ParameterCompiledValue="5" ParameterRuntimeValue="6"/>
            </ParameterList>
            """);
        facts.Parameters.Should().HaveCount(3).And.OnlyContain(p => p.Comparison == ParameterComparison.Unknown);
        facts.Parameters.Select(p => p.IdentityState).Should().Equal(PlanMetricState.Ambiguous, PlanMetricState.Ambiguous, PlanMetricState.Missing);
        facts.Parameters.Select(p => p.CompiledValue.RawValue).Should().Equal("1", "3", "5");
        facts.Parameters.Select(p => p.RuntimeValue.RawValue).Should().Equal("2", "4", "6");
        facts.Parameters.Should().OnlyContain(p => p.CompiledValue.State == ParameterValueState.Available && p.RuntimeValue.State == ParameterValueState.Available);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    public void Read_MissingOrBlankParameterNameKeepsValuesButCannotConfirmAComparison(string? name)
    {
        var parameter = new XElement(Ns + "ColumnReference",
            new XAttribute("ParameterDataType", "int"), new XAttribute("ParameterCompiledValue", "1"), new XAttribute("ParameterRuntimeValue", "2"));
        if (name != null) parameter.SetAttributeValue("Column", name);
        var fact = Read(new XElement(Ns + "ParameterList", parameter).ToString()).Parameters.Single();
        fact.IdentityState.Should().Be(PlanMetricState.Missing);
        fact.Comparison.Should().Be(ParameterComparison.Unknown);
        fact.CompiledValue.RawValue.Should().Be("1");
        fact.RuntimeValue.RawValue.Should().Be("2");
    }

    [Fact]
    public void Read_DoesNotInventCaseInsensitiveParameterIdentityWithoutCollationEvidence()
    {
        var facts = Read("""
            <ParameterList>
              <ColumnReference Column="@p" ParameterDataType="int" ParameterCompiledValue="1" ParameterRuntimeValue="2"/>
              <ColumnReference Column="@P" ParameterDataType="int" ParameterCompiledValue="3" ParameterRuntimeValue="4"/>
            </ParameterList>
            """);
        facts.Parameters.Should().HaveCount(2).And.OnlyContain(p => p.IdentityState == PlanMetricState.Available && p.Comparison == ParameterComparison.Different);
    }

    [Fact]
    public void Read_DuplicateIdentityIsUncertainEvenWhenOneRowsValuesAreEqual()
    {
        var facts = Read("""
            <ParameterList><ColumnReference Column="@p" ParameterDataType="int" ParameterCompiledValue="1" ParameterRuntimeValue="1"/></ParameterList>
            <ParameterList><ColumnReference Column="@p" ParameterDataType="int" ParameterCompiledValue="2" ParameterRuntimeValue="3"/></ParameterList>
            """);
        facts.Parameters.Should().HaveCount(2).And.OnlyContain(p => p.IdentityState == PlanMetricState.Ambiguous && p.Comparison == ParameterComparison.Unknown);
    }

    [Fact]
    public void Read_NumericSpellingDifferencesAreEqualAndWaitsBelongToTheirQueryPlan()
    {
        var facts = Read("""
            <ParameterList><ColumnReference Column="@p" ParameterDataType="int" ParameterCompiledValue="(0001)" ParameterRuntimeValue="(+1)"/></ParameterList>
            <WaitStats><Wait WaitType="FUTURE_WAIT" WaitTimeMs="12"/></WaitStats>
            """);
        facts.Parameters.Should().ContainSingle().Which.Comparison.Should().Be(ParameterComparison.Equal);
        var wait = facts.Waits.Should().ContainSingle().Subject;
        wait.WaitType.Should().Be("FUTURE_WAIT");
        wait.TotalMilliseconds.Value.Should().Be(12);
        wait.WaitCount.State.Should().Be(PlanMetricState.Missing);
        wait.Location.QueryPlan.Should().Be(facts.Location.QueryPlan);
        wait.Location.Operator.Should().BeNull();
    }

    [Fact]
    public void SyntheticFixture_MatchesOfficialSchemaAndKeepsRepeatedNodeIdsSeparate()
    {
        var source = SafeXmlHelper.ParseSafe(InputRecognitionTests.Fixture("enh_a01_parameter_wait_facts.sqlplan"));
        var schema = new XmlSchemaSet { XmlResolver = null };
        using var schemaReader = SafeXmlHelper.ParseSafe(InputRecognitionTests.Fixture("showplanxml-sql2019.xsd")).CreateReader();
        schema.Add(Ns.NamespaceName, schemaReader);
        var errors = new List<string>();
        source.Validate(schema, (_, error) => errors.Add(error.Message));
        errors.Should().BeEmpty();
        var facts = new PlanQueryFactsService().Read(PlanIdentityAdapter.GetDocument(source)!);
        facts.Should().HaveCount(2);
        facts[0].Parameters.Single().Comparison.Should().Be(ParameterComparison.Equal);
        facts[1].Parameters.First().Comparison.Should().Be(ParameterComparison.Different);
        facts[0].Waits.Select(wait => wait.WaitType).Should().Equal("PAGEIOLATCH_SH", "FUTURE_ENGINE_WAIT");
        facts[1].Waits.Single().WaitType.Should().Be("LCK_M_S");
        facts.SelectMany(fact => fact.Parameters).Should().OnlyContain(parameter => parameter.IdentityState == PlanMetricState.Available);
        facts.Select(fact => fact.Location.QueryPlan).Should().OnlyHaveUniqueItems();
        facts.SelectMany(fact => fact.Waits).Should().OnlyContain(wait => wait.Location.Operator == null);
    }

    [Theory]
    [InlineData("int", "(1)", "(+0001)", ParameterComparison.Equal)]
    [InlineData("bigint", "9223372036854775807", "(9223372036854775806)", ParameterComparison.Different)]
    [InlineData("decimal(38,0)", "99999999999999999999999999999999999999", "99999999999999999999999999999999999998", ParameterComparison.Different)]
    [InlineData("decimal(38,38)", "0.00000000000000000000000000000000000001", "0.00000000000000000000000000000000000002", ParameterComparison.Different)]
    [InlineData("numeric(10,3)", "(-0001.200)", "-1.2", ParameterComparison.Equal)]
    [InlineData("float", "(1.00E+2)", "100", ParameterComparison.Equal)]
    [InlineData("real", "(-0.00)", "0", ParameterComparison.Equal)]
    [InlineData("float", "0E+9", "0", ParameterComparison.Equal)]
    [InlineData("nvarchar(20)", "N'O''Brien'", "'O''Brien'", ParameterComparison.Equal)]
    [InlineData("varchar(20)", "'NULL'", "NULL", ParameterComparison.Different)]
    [InlineData("varbinary(4)", "0xffAA", "0xFFaa", ParameterComparison.Equal)]
    [InlineData("uniqueidentifier", "'00112233-AABB-CCDD-EEFF-001122334455'", "'00112233-aabb-ccdd-eeff-001122334455'", ParameterComparison.Equal)]
    [InlineData("date", "'2026-09-19'", "'20260919'", ParameterComparison.Equal)]
    [InlineData("date", "'09/10/2026'", "'10/09/2026'", ParameterComparison.Unknown)]
    [InlineData("user_defined_type", "(1)", "(2)", ParameterComparison.Unknown)]
    [InlineData(null, "(1)", "(2)", ParameterComparison.Unknown)]
    [InlineData("int", "NULL", "(null)", ParameterComparison.Equal)]
    [InlineData("int", "NULL", "(0)", ParameterComparison.Different)]
    public void Read_TypedValuesUseSafeCanonicalRepresentations(string? type, string compiled, string runtime, ParameterComparison comparison)
    {
        var parameter = Parameter(type, compiled, runtime);
        parameter.Comparison.Should().Be(comparison);
        parameter.CompiledValue.RawValue.Should().Be(compiled);
        parameter.RuntimeValue.RawValue.Should().Be(runtime);
    }

    [Theory]
    [InlineData("tinyint", "256")]
    [InlineData("tinyint", "-1")]
    [InlineData("int", "2147483648")]
    [InlineData("bigint", "9223372036854775808")]
    [InlineData("decimal(5,2)", "1000.00")]
    [InlineData("decimal(38,38)", "0.000000000000000000000000000000000000001")]
    [InlineData("float", "NaN")]
    [InlineData("float", "Infinity")]
    [InlineData("float", "1E-999")]
    [InlineData("real", "1E99")]
    [InlineData("bit", "2")]
    [InlineData("nvarchar(10)", "N'bro'ken'")]
    [InlineData("binary(2)", "0x0xz1")]
    [InlineData("int", "1 + 2")]
    [InlineData("int", "")]
    public void Read_MalformedTypedValuesRemainInvalidAndNeverBecomeZero(string type, string runtime)
    {
        var value = Parameter(type, "(1)", runtime);
        value.RuntimeValue.State.Should().Be(ParameterValueState.Invalid);
        value.RuntimeValue.CanonicalValue.Should().BeNull();
        value.Comparison.Should().Be(ParameterComparison.Unknown);
    }

    [Fact]
    public void Read_MissingRuntimeIsDifferentFromNullAndEmptyLiteral()
    {
        Parameter("int", "1", null).RuntimeValue.State.Should().Be(ParameterValueState.Missing);
        Parameter("int", "1", "NULL").RuntimeValue.State.Should().Be(ParameterValueState.Null);
        Parameter("int", "1", "").RuntimeValue.State.Should().Be(ParameterValueState.Invalid);
        Parameter("nvarchar(10)", "N''", "''").RuntimeValue.Should().Be(new ParameterValue(ParameterValueState.Available, "''", "", "string"));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1.5")]
    [InlineData("18446744073709551616")]
    public void Read_InvalidWaitCountersDoNotEraseOtherValidFacts(string value)
    {
        var facts = Read($"<WaitStats><Wait WaitType='FUTURE_WAIT' WaitTimeMs='{value}' WaitCount='{value}'/><Wait WaitType='LCK_M_S' WaitTimeMs='18446744073709551615' WaitCount='0'/></WaitStats>");
        facts.Waits[0].TotalMilliseconds.State.Should().Be(PlanMetricState.Invalid);
        facts.Waits[0].TotalMilliseconds.Value.Should().BeNull();
        facts.Waits[0].WaitCount.State.Should().Be(PlanMetricState.Invalid);
        facts.Waits[1].TotalMilliseconds.Value.Should().Be(18446744073709551615m);
        facts.Waits[1].WaitCount.Value.Should().Be(0);
    }

    [Fact]
    public void Read_DoesNotReadForeignInternalOrNestedQueryPlanEvidence()
    {
        var source = SafeXmlHelper.ParseSafe($"""
            <ShowPlanXML xmlns="{Ns}"><BatchSequence><Batch><Statements><StmtSimple><QueryPlan>
              <ParameterList><ColumnReference Column="@outer" ParameterDataType="int" ParameterCompiledValue="1" ParameterRuntimeValue="2"/></ParameterList>
              <WaitStats><Wait WaitType="OUTER_WAIT" WaitTimeMs="1"/></WaitStats>
              <InternalInfo><ParameterList><ColumnReference Column="@internal"/></ParameterList></InternalInfo>
              <ParameterList xmlns="urn:foreign"><ColumnReference Column="@foreign"/></ParameterList>
              <RelOp NodeId="0"><QueryPlan><WaitStats><Wait WaitType="NESTED_WAIT" WaitTimeMs="9"/></WaitStats>
                <ParameterList><ColumnReference Column="@nested"/></ParameterList><RelOp NodeId="0"/>
              </QueryPlan></RelOp>
            </QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>
            """);
        var facts = new PlanQueryFactsService().Read(PlanIdentityAdapter.GetDocument(source)!);
        facts[0].Parameters.Select(parameter => parameter.Name).Should().Equal("@outer");
        facts[0].Waits.Select(wait => wait.WaitType).Should().Equal("OUTER_WAIT");
        facts[1].Parameters.Select(parameter => parameter.Name).Should().Equal("@nested");
        facts[1].Waits.Select(wait => wait.WaitType).Should().Equal("NESTED_WAIT");
    }

    [Fact]
    public void Read_RejectsOversizedEvidenceWithoutReturningATruncatedValue()
    {
        Action read = () => Parameter("nvarchar(max)", "N'a'", "N'" + new string('x', PlanQueryFactsService.MaximumLiteralCharacters) + "'");
        read.Should().Throw<DocumentBudgetExceededException>().Which.Budget.Should().Be("QueryFactLiteralCharacters");
    }

    [Fact]
    public void Read_RejectsTooManyFacts()
    {
        Action read = () => Read("<WaitStats>" + string.Concat(Enumerable.Repeat("<Wait WaitType='W' WaitTimeMs='0'/>", PlanQueryFactsService.MaximumFacts + 1)) + "</WaitStats>");
        read.Should().Throw<DocumentBudgetExceededException>().Which.Budget.Should().Be("QueryFacts");
    }

    [Fact]
    public void Read_ObservesCancellationAndRejectsStaleSourceIdentity()
    {
        var source = SafeXmlHelper.ParseSafe($"<ShowPlanXML xmlns='{Ns}'><BatchSequence><Batch><Statements><StmtSimple><QueryPlan/></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>");
        var document = PlanIdentityAdapter.GetDocument(source)!;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Action readCancelled = () => new PlanQueryFactsService().Read(document, cancellation.Token);
        readCancelled.Should().Throw<OperationCanceledException>();
        source.Descendants(Ns + "QueryPlan").Single().SetAttributeValue("MemoryGrant", "1");
        Action readStale = () => new PlanQueryFactsService().Read(document);
        readStale.Should().Throw<System.IO.InvalidDataException>().WithMessage("PLAN_SOURCE_CHANGED*");
    }

    private static PlanParameterFact Parameter(string? type, string? compiled, string? runtime)
    {
        var parameter = new XElement(Ns + "ColumnReference", new XAttribute("Column", "@p"));
        if (type != null) parameter.SetAttributeValue("ParameterDataType", type);
        if (compiled != null) parameter.SetAttributeValue("ParameterCompiledValue", compiled);
        if (runtime != null) parameter.SetAttributeValue("ParameterRuntimeValue", runtime);
        return Read(new XElement(Ns + "ParameterList", parameter).ToString()).Parameters.Single();
    }

    private static PlanQueryFacts Read(string body)
    {
        var document = SafeXmlHelper.ParseSafe($"<ShowPlanXML xmlns='{Ns}'><BatchSequence><Batch><Statements><StmtSimple><QueryPlan>{body}</QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>");
        return new PlanQueryFactsService().Read(PlanIdentityAdapter.GetDocument(document)!).Single();
    }
}
