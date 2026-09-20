using FluentAssertions;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanVariantRelationshipIndexTests
{
    private static IReadOnlyList<PlanVariantFacts> Facts() => PlanVariantFactsTests.Fixture("Enhancement_PspRelations.sqlplan");
    private static PlanVariantSourceIdentity Identity(PlanVariantFacts fact, long query, long plan, string scope = "server-id/database-id/capture-scope") =>
        new(fact.Location.Statement!, scope, query, plan);
    private static QueryStoreVariantLink Link(long variant = 11, string scope = "server-id/database-id/capture-scope") => new(scope, 10, 100, variant);

    [Fact]
    public void Build_WithoutExplicitRelations_DoesNotMergeSameSqlHashObjectOrStatementId()
    {
        var facts = Facts();
        var index = PlanVariantRelationshipIndex.Build(facts);
        index.Relationships.Select(r => r.State).Should().Equal(PlanVariantRelationshipState.DispatcherOnly,
            PlanVariantRelationshipState.VariantOnly, PlanVariantRelationshipState.VariantOnly);
        index.Relationships.Should().OnlyContain(r => r.NavigationTargets.Count == 1);
    }

    [Theory]
    [InlineData("Enhancement_PspRelations.sqlplan")]
    [InlineData("Enhancement_OppoRelations.sqlplan")]
    public void Build_ExplicitScopedQueryStoreRelations_GivesCompleteImportedRelationshipsAndNavigation(string fixture)
    {
        var facts = PlanVariantFactsTests.Fixture(fixture);
        var identities = new[] { Identity(facts[0], 10, 100), Identity(facts[1], 11, 101), Identity(facts[2], 12, 102) };
        var index = PlanVariantRelationshipIndex.Build(facts, identities, new[] { Link(), Link(12) });
        var relation = index.Relationships.Should().ContainSingle().Which;
        relation.State.Should().Be(PlanVariantRelationshipState.Complete);
        relation.Variants.Should().HaveCount(2);
        relation.NavigationTargets.Should().HaveCount(3);
        relation.Summary.Should().Contain("不表示所有可能变体");
        index.Find(facts[2].Location.Statement!).Should().ContainSingle().Which.Should().BeSameAs(relation);
    }

    [Fact]
    public void Build_SourceScopeMismatchCannotLinkSameQueryAndPlanIds()
    {
        var facts = Facts().Take(2).ToArray();
        var identities = new[] { Identity(facts[0], 10, 100, "server-A/database-1"), Identity(facts[1], 11, 101, "server-B/database-1") };
        var index = PlanVariantRelationshipIndex.Build(facts, identities, new[] { Link(scope: "server-A/database-1") });
        index.Relationships.Should().HaveCount(2).And.NotContain(r => r.State == PlanVariantRelationshipState.Complete);
    }

    [Fact]
    public void Build_MissingParentRetainsVariantWithoutInventingNavigation()
    {
        var child = Facts()[1];
        var relation = PlanVariantRelationshipIndex.Build(new[] { child }, new[] { Identity(child, 11, 101) }, new[] { Link() }).Relationships.Single();
        relation.State.Should().Be(PlanVariantRelationshipState.VariantOnly);
        relation.Dispatcher.Should().BeNull();
        relation.NavigationTargets.Should().ContainSingle().Which.Should().Be(child.Location);
        relation.EvidenceNotes.Should().Contain(n => n.Contains("缺口"));
    }

    [Fact]
    public void Build_MissingReferencedVariantDoesNotClaimCompleteCollection()
    {
        var facts = Facts().Take(2).ToArray();
        var identities = new[] { Identity(facts[0], 10, 100), Identity(facts[1], 11, 101) };
        var relation = PlanVariantRelationshipIndex.Build(facts, identities, new[] { Link(), Link(12) }).Relationships.Single();
        relation.State.Should().Be(PlanVariantRelationshipState.Unconfirmed);
        relation.NavigationTargets.Should().HaveCount(2);
        relation.EvidenceNotes.Should().Contain(n => n.Contains("缺口"));
    }

    [Fact]
    public void Build_ChildAlsoReferencesAnAbsentParentDoesNotClaimCompleteRelationship()
    {
        var facts = Facts().Take(2).ToArray();
        var identities = new[] { Identity(facts[0], 10, 100), Identity(facts[1], 11, 101) };
        var otherParent = Link() with { ParentQueryId = 20, DispatcherPlanId = 200 };
        foreach (var links in new[] { new[] { Link(), otherParent }, new[] { otherParent, Link() } })
        {
            var relation = PlanVariantRelationshipIndex.Build(facts, identities, links).Relationships.Single();
            relation.State.Should().Be(PlanVariantRelationshipState.Unconfirmed);
            relation.NavigationTargets.Should().HaveCount(2);
            relation.EvidenceNotes.Should().Contain(n => n.Contains("缺口"));
        }
    }

    [Fact]
    public void Build_DuplicateIdentityEvidenceIsIdempotentButConflictingIdentityIsUnconfirmed()
    {
        var facts = Facts().Take(2).ToArray();
        var parent = Identity(facts[0], 10, 100);
        var child = Identity(facts[1], 11, 101);
        PlanVariantRelationshipIndex.Build(facts.Concat(facts), new[] { parent, parent, child }, new[] { Link(), Link() })
            .Relationships.Single().State.Should().Be(PlanVariantRelationshipState.Complete);
        var conflicting = PlanVariantRelationshipIndex.Build(facts, new[] { parent, parent with { PlanId = 999 }, child }, new[] { Link() });
        conflicting.Relationships.Should().Contain(r => r.State == PlanVariantRelationshipState.Unconfirmed);
        conflicting.Relationships.Should().NotContain(r => r.State == PlanVariantRelationshipState.Complete);
    }

    [Fact]
    public void Build_MultiplePlansForVariantQueryDoesNotChooseArbitrarily()
    {
        var facts = Facts();
        var identities = new[] { Identity(facts[0], 10, 100), Identity(facts[1], 11, 101), Identity(facts[2], 11, 102) };
        var index = PlanVariantRelationshipIndex.Build(facts, identities, new[] { Link() });
        index.Relationships.Should().HaveCount(3).And.OnlyContain(r => r.State == PlanVariantRelationshipState.Unconfirmed);
    }

    [Fact]
    public void Build_CancelledIndexDoesNotReturnPartialRelations()
    {
        var act = () => PlanVariantRelationshipIndex.Build(Facts(), cancellationToken: new CancellationToken(true));
        act.Should().Throw<OperationCanceledException>();
    }
}
