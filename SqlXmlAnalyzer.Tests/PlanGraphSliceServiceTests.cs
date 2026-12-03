using FluentAssertions;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanGraphSliceServiceTests
{
    [Theory]
    [InlineData(20)]
    [InlineData(64)]
    public void SmallDeepPlan_RetainsEveryOperatorWithoutDepthBoundaries(int count)
    {
        var snapshot = new PlanGraphSnapshot(Enumerable.Range(0, count).Select(index => Node(index, index == 0 ? null : index - 1)));
        var slice = new PlanGraphSliceService().Create(snapshot, Key(0));
        slice.Keys.Should().Equal(Enumerable.Range(0, count).Select(Key));
        slice.Boundaries.Should().BeEmpty();
        slice.HiddenDescendantCount.Should().Be(0);
    }

    [Fact]
    public void SixtyFiveNodePlan_StillUsesTheLargePlanDepthLimit()
    {
        var snapshot = new PlanGraphSnapshot(Enumerable.Range(0, 65).Select(index => Node(index, index == 0 ? null : index - 1)));
        var slice = new PlanGraphSliceService().Create(snapshot, Key(0));
        slice.Keys.Should().HaveCount(4);
        slice.Boundaries.Should().ContainSingle().Which.HiddenNodeCount.Should().Be(61);
    }

    private static readonly PlanQueryPlanKey QueryPlan = new(new(new("slice-document", 0), 0), 0);
    private static PlanOperatorKey Key(int index) => new(QueryPlan, index.ToString(), index);
    private static PlanGraphSnapshotNode Node(int index, int? parent) => new(Key(index), parent.HasValue ? Key(parent.Value) : null,
        "Operator " + index, "Object " + index, index * 332, index * 112);

    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(5000)]
    public void DeepPlan_AdmitsRootAndThreeLevelsWithoutRecursiveTraversal(int count)
    {
        var snapshot = new PlanGraphSnapshot(Enumerable.Range(0, count).Select(index => Node(index, index == 0 ? null : index - 1)));
        var slice = new PlanGraphSliceService().Create(snapshot, Key(0));
        slice.Keys.Should().Equal(Key(0), Key(1), Key(2), Key(3));
        slice.HiddenDescendantCount.Should().Be(count - 4);
        slice.Boundaries.Should().ContainSingle().Which.Should().Be(new PlanGraphSliceBoundary(Key(3), Key(4), 1, count - 4, PlanGraphBoundaryReason.Depth));
        snapshot.Nodes.Should().HaveCount(count);
        snapshot.DescendantCounts[Key(0)].Should().Be(count - 1);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(5000)]
    public void WidePlan_PreservesXmlInputOrderAndReportsEveryUnseenSubtree(int count)
    {
        var snapshot = new PlanGraphSnapshot(Enumerable.Range(0, count).Select(index => Node(index, index == 0 ? null : 0)));
        var slice = new PlanGraphSliceService().Create(snapshot, Key(0));
        slice.Keys.Should().Equal(Enumerable.Range(0, 64).Select(Key));
        slice.Boundaries.Should().HaveCount(count - 64);
        slice.Boundaries.Select(boundary => boundary.InputOrdinal).Should().Equal(Enumerable.Range(64, count - 64));
        slice.Boundaries.Should().OnlyContain(boundary => boundary.VisibleKey == Key(0) && boundary.HiddenNodeCount == 1
            && boundary.Reason == PlanGraphBoundaryReason.Capacity);
        // Every visible operator except the root has its true parent in the same slice.
        slice.Keys.Skip(1).Should().OnlyContain(key => slice.Keys.Contains(snapshot.ByKey[key].Parent!));
    }

    [Fact]
    public void MixedTree_UsesBreadthFirstAdmissionRatherThanTakingTheXmlPrefix()
    {
        var snapshot = new PlanGraphSnapshot(new[] { Node(0, null), Node(1, 0), Node(2, 1), Node(3, 2), Node(4, 0), Node(5, 4) });
        var slice = new PlanGraphSliceService().Create(snapshot, Key(0));
        slice.Keys.Should().Equal(Key(0), Key(1), Key(4), Key(2), Key(5), Key(3));
    }

    [Fact]
    public void FoldedBranch_ReportsHiddenCountAndTemporaryRevealDoesNotChangeSavedFolds()
    {
        var snapshot = new PlanGraphSnapshot(Enumerable.Range(0, 10).Select(index => Node(index, index == 0 ? null : index - 1)));
        var collapsed = new HashSet<PlanOperatorKey> { Key(1) };
        var service = new PlanGraphSliceService();
        var before = service.Create(snapshot, Key(0), collapsed);
        before.Keys.Should().Equal(Key(0), Key(1));
        before.Boundaries.Should().ContainSingle().Which.HiddenNodeCount.Should().Be(8);
        var temporary = service.AncestorsToReveal(snapshot, Key(3), collapsed);
        service.Create(snapshot, Key(0), collapsed, temporary).Keys.Should().Equal(Enumerable.Range(0, 10).Select(Key));
        collapsed.Should().Equal(Key(1));
        service.Create(snapshot, Key(0), collapsed).Should().BeEquivalentTo(before);
    }

    [Fact]
    public void NavigatingToLeaf_ExposesItsTrueParentWithoutInventingAnEdge()
    {
        var snapshot = new PlanGraphSnapshot(new[] { Node(0, null), Node(1, 0), Node(2, 0) });
        var slice = new PlanGraphSliceService().Create(snapshot, Key(2));
        slice.Keys.Should().Equal(Key(2));
        slice.Boundaries.Should().ContainSingle().Which.Should().Be(new PlanGraphSliceBoundary(Key(2), Key(0), 0, 0, PlanGraphBoundaryReason.Parent));
    }

    [Fact]
    public void Snapshot_KeepsDisconnectedRootsSeparateAndCopiesAllValues()
    {
        var source = new List<PlanGraphSnapshotNode> { Node(0, null), Node(1, 0), Node(2, null), Node(3, 2) };
        var snapshot = new PlanGraphSnapshot(source);
        source[0] = source[0] with { X = 90000 };
        source.Clear();
        snapshot.Nodes.Should().HaveCount(4);
        snapshot.Nodes[0].X.Should().Be(0);
        snapshot.Roots.Should().Equal(Key(0), Key(2));
        new PlanGraphSliceService().Create(snapshot, Key(2)).Keys.Should().Equal(Key(2), Key(3));
    }

    [Fact]
    public void Snapshot_RejectsCyclesAndMixedQueryPlanIdentityEvenWhenNodeIdsMatch()
    {
        Action cyclic = () => new PlanGraphSnapshot(new[] { Node(0, 1), Node(1, 0) });
        cyclic.Should().Throw<ArgumentException>();
        var other = new PlanOperatorKey(new(new(new("slice-document", 0), 1), 0), "0", 0);
        Action mixed = () => new PlanGraphSnapshot(new[] { Node(0, null), new PlanGraphSnapshotNode(other, null, "Other", "", 0, 0) });
        mixed.Should().Throw<ArgumentException>();
    }
}
