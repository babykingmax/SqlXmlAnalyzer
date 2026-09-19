using FluentAssertions;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Analysis;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanGraphPagingTests
{
    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(5000)]
    public void BranchBoundaries_KeepEveryOperatorReachableWithoutDisconnectedPages(int total)
    {
        var plan = new Core.Models.PlanQueryPlanKey(new(new("navigation", 0), 0), 0);
        Core.Models.PlanOperatorKey Key(int index) => new(plan, index.ToString(), index);
        var snapshot = new PlanGraphSnapshot(Enumerable.Range(0, total).Select(index => new PlanGraphSnapshotNode(
            Key(index), index == 0 ? null : Key(index - 1), "Scan", "", index * 332, 0)));
        var pending = new Queue<Core.Models.PlanOperatorKey>();
        var reached = new HashSet<Core.Models.PlanOperatorKey>();
        pending.Enqueue(Key(0));
        var service = new PlanGraphSliceService();
        while (pending.TryDequeue(out var root))
        {
            var slice = service.Create(snapshot, root);
            slice.Keys.Length.Should().BeLessThanOrEqualTo(64);
            reached.UnionWith(slice.Keys);
            foreach (var boundary in slice.Boundaries.Where(boundary => boundary.Reason != PlanGraphBoundaryReason.Parent))
                pending.Enqueue(boundary.DestinationKey);
        }
        reached.Should().BeEquivalentTo(Enumerable.Range(0, total).Select(Key));
    }

    [Fact]
    public void ReusedDiagnostics_AcceptInjectedBuilderForTheSameSourceSnapshot()
    {
        var input = PlanAnalysisSourceTests.Input("select 1");
        var report = new SqlXmlAnalysisEngine(planBuilder: new PlanDocumentBuilder()).AnalyzeInput(input);
        report.InputStatus.Should().Be(InputStatus.Success);
        var reused = SqlXmlAnalysisEngine.FromDiagnostics(input, report.Plan!, report.Diagnostics!);
        reused.Plan.Should().BeSameAs(report.Plan);
        reused.Diagnostics.Should().BeSameAs(report.Diagnostics);
    }

    [Fact]
    public void ReusedDiagnostics_RejectForeignDocumentOrChangedSource()
    {
        var a = PlanAnalysisSourceTests.Input("select 1"); var b = PlanAnalysisSourceTests.Input("select 2");
        var analyzed = new SqlXmlAnalysisEngine().AnalyzeInput(a);
        Action foreign = () => SqlXmlAnalysisEngine.FromDiagnostics(b, analyzed.Plan!, analyzed.Diagnostics!);
        foreign.Should().Throw<System.IO.InvalidDataException>();
        a.Document!.Root!.SetAttributeValue("changed", "yes");
        Action changed = () => SqlXmlAnalysisEngine.FromDiagnostics(a, analyzed.Plan!, analyzed.Diagnostics!);
        changed.Should().Throw<System.IO.InvalidDataException>();
    }
}
