using System.IO;
using System.Xml.Linq;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanVariantFactsTests
{
    private static readonly XNamespace Ns = InputRecognitionService.ShowPlanNamespace;
    internal static PlanDocument Document(string statements, string documentId = "variant-test") => new PlanDocumentBuilder().Build(
        SafeXmlHelper.ParseSafe($"<ShowPlanXML xmlns='{Ns}'><BatchSequence><Batch><Statements>{statements}</Statements></Batch></BatchSequence></ShowPlanXML>"),
        new(documentId, null, "synthetic.sqlplan", AnalysisDocumentKind.ExecutionPlanXml, null, null, null, null));
    internal static IReadOnlyList<PlanVariantFacts> Fixture(string name)
    {
        using var stream = typeof(PlanVariantFactsTests).Assembly.GetManifestResourceStream("SqlXmlAnalyzer.Tests.TestData." + name)!;
        var document = new PlanDocumentBuilder().Build(SafeXmlHelper.LoadSafe(stream),
            new(name, null, name, AnalysisDocumentKind.ExecutionPlanXml, null, null, null, null));
        return new PlanVariantFactsService().Read(document);
    }

    [Theory]
    [InlineData("Enhancement_PspRelations.sqlplan", PlanVariantFeature.Psp)]
    [InlineData("Enhancement_OppoRelations.sqlplan", PlanVariantFeature.Oppo)]
    public void Read_OfficialShapesKeepVariantWithDispatcherAsChild(string fixture, PlanVariantFeature feature)
    {
        var facts = Fixture(fixture);
        facts.Should().HaveCount(3);
        facts.Select(f => f.Role).Should().Equal(PlanVariantRole.Dispatcher, PlanVariantRole.Variant, PlanVariantRole.Variant);
        facts.Should().OnlyContain(f => f.Feature == feature && !f.HasConflictingEvidence);
        facts.Select(f => f.QueryVariantId).Should().Equal(null, 1, 2);
        facts.Select(f => f.Location.Statement).Distinct().Should().HaveCount(3);
        facts[1].HasDispatcher.Should().BeTrue();
        facts[1].HasSystemGeneratedHint.Should().BeTrue();
    }

    [Fact]
    public void Read_PreservesBoundaryEvidenceAndExplainsConditions()
    {
        var psp = Fixture("Enhancement_PspRelations.sqlplan")[0];
        psp.Predicates.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new PlanVariantPredicate("predicate_range", "[Synthetic].[dbo].[SyntheticItems].[CategoryId]=[@category]", "10", "1e+06", "Dispatcher/ParameterSensitivePredicate"));
        psp.Requirements.Should().Contain("160").And.Contain("配置");
        Fixture("Enhancement_OppoRelations.sqlplan")[0].Requirements.Should().Contain("170");
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("2147483648")]
    [InlineData("-1")]
    [InlineData("")]
    public void Read_InvalidVariantIdentityRemainsUnconfirmed(string raw)
    {
        var doc = Document($"<StmtSimple><Dispatcher/><QueryPlan QueryVariantID='{raw}'/></StmtSimple>");
        var facts = new PlanVariantFactsService().Read(doc).Should().ContainSingle().Which;
        facts.QueryVariantId.Should().BeNull();
        facts.QueryVariantIdRaw.Should().Be(raw);
        facts.Role.Should().Be(PlanVariantRole.Unknown);
        PlanVariantRelationshipIndex.Build(new[] { facts }).Relationships.Single().State.Should().Be(PlanVariantRelationshipState.Unconfirmed);
    }

    [Fact]
    public void Read_UnknownDispatcherFieldsAndMissingBoundariesDoNotInventData()
    {
        var doc = Document("<StmtSimple><Dispatcher><UnknownFuturePredicate Value='1'/></Dispatcher></StmtSimple><StmtSimple><Dispatcher><ParameterSensitivePredicate/></Dispatcher></StmtSimple>");
        var facts = new PlanVariantFactsService().Read(doc);
        facts[0].Feature.Should().Be(PlanVariantFeature.Unknown);
        facts[0].Predicates.Should().BeEmpty();
        facts[1].Predicates.Single().LowBoundary.Should().BeNull();
        facts[1].Predicates.Single().Expression.Should().BeNull();
    }

    [Fact]
    public void Read_DoesNotInheritChildOrForeignDispatcherEvidence()
    {
        var doc = Document("<StmtCond><Then><Statements><StmtSimple><Dispatcher/></StmtSimple></Statements></Then></StmtCond><StmtSimple><Dispatcher xmlns='urn:foreign'/><InternalInfo><Dispatcher xmlns='http://schemas.microsoft.com/sqlserver/2004/07/showplan'/></InternalInfo></StmtSimple>");
        var fact = new PlanVariantFactsService().Read(doc).Should().ContainSingle().Which;
        fact.Location.Statement!.StatementOrdinal.Should().Be(2);
    }

    [Fact]
    public void Read_ConflictingXmlAndHintIdentityNeverPicksOneAsVerified()
    {
        var doc = Document("<StmtSimple StatementText='SELECT 1 PLAN PER VALUE(ObjectID=0, QueryVariantID=2, optional_predicate(@p IS NULL))'><QueryPlan QueryVariantID='1'/></StmtSimple>");
        var fact = new PlanVariantFactsService().Read(doc).Single();
        fact.Role.Should().Be(PlanVariantRole.Unknown);
        fact.HasConflictingEvidence.Should().BeTrue();
    }

    [Fact]
    public void Read_CancellationDoesNotReturnPartialFacts()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var act = () => new PlanVariantFactsService().Read(Document("<StmtSimple><Dispatcher/></StmtSimple>"), cancel.Token);
        act.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void Read_MutatedSourceCannotReuseLocations()
    {
        var doc = Document("<StmtSimple><Dispatcher/></StmtSimple>");
        doc.GetStatementSource(doc.Statements[0].Key)!.SetAttributeValue("Changed", "true");
        var act = () => new PlanVariantFactsService().Read(doc);
        act.Should().Throw<InvalidDataException>();
    }
}
