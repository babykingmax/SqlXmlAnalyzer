using FluentAssertions;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Services;
using System.Windows;
using System.Windows.Controls;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanGraphBreadcrumbTests
{
    [Fact]
    public void AncestorPath_HandlesFiveThousandLevelsAndKeepsRepeatedNodeIdsDistinct()
    {
        var plan = new PlanQueryPlanKey(new(new("breadcrumb", 0), 0), 0);
        PlanOperatorKey Key(int index) => new(plan, "7", index);
        var snapshot = new PlanGraphSnapshot(Enumerable.Range(0, 5000).Select(index => new PlanGraphSnapshotNode(
            Key(index), index == 0 ? null : Key(index - 1), "Compute Scalar", "", 0, 0)));
        var path = PlanGraphControl.BuildAncestorPath(snapshot, Key(4999));
        path.Should().Equal(Enumerable.Range(0, 4999).Select(Key));
        path.Select(key => key.NodeId).Distinct().Should().ContainSingle().Which.Should().Be("7");
        path.Select(key => key.OperatorOrdinal).Distinct().Should().HaveCount(4999);
    }

    [Fact]
    public void SearchableAncestorEntry_UsesFullIdentityAndBackRestoresTheOriginalBranchViewport() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        const int count = 100;
        string chain = string.Concat(Enumerable.Repeat("<RelOp NodeId='7' PhysicalOp='Compute Scalar'><ComputeScalar>", count - 1))
            + "<RelOp NodeId='7' PhysicalOp='Constant Scan'/>"
            + string.Concat(Enumerable.Repeat("</ComputeScalar></RelOp>", count - 1));
        var input = new InputRecognitionService(options: new DocumentReadOptions { MaxDepth = 256 }).Parse(PlanIdentityModelTests.Wrap(
            $"<StmtSimple StatementText='SELECT 1'><QueryPlan>{chain}</QueryPlan></StmtSimple>"));
        input.Status.Should().Be(InputStatus.Success, "the deep fixture explicitly allows its 200 XML nesting levels");
        input.Document.Should().NotBeNull();
        var graph = new PlanGraphControl();
        graph.Measure(new Size(900, 600));
        graph.Arrange(new Rect(0, 0, 900, 600));
        graph.LoadFromExecutionPlan(input.Document!, InputRecognitionService.ShowPlanNamespace);
        var leaf = graph.AllNodes[^1];
        graph.SelectOperator(leaf.Identity!);
        await graph.PendingPage;
        graph.BranchAncestors.Should().Equal(graph.AllNodes.Take(count - 1).Select(node => node.Identity!));
        graph.BreadcrumbDescription.Should().StartWith("… › ");
        var editor = (PlanGraphEditor)graph.FindName("Editor");
        var savedCenter = new Point(400, 600);
        editor.SetViewport(1.7, savedCenter);

        var ancestor = graph.AllNodes[25];
        ((TextBox)graph.FindName("BoundarySearch")).Text = "第 26 层";
        var selector = (ListBox)graph.FindName("CrossPageSelector");
        selector.Items.Count.Should().Be(1, "the full ancestry can be searched without rendering a row of 99 buttons");
        selector.SelectedIndex = 0;
        await graph.PendingPage;
        graph.SelectedNode.Should().BeSameAs(ancestor);
        graph.CurrentSlice!.Root.Should().Be(ancestor.Identity);
        graph.CurrentSlice.Boundaries.Where(boundary => boundary.Reason == PlanGraphBoundaryReason.Parent)
            .Should().ContainSingle().Which.DestinationKey.Should().Be(graph.AllNodes[24].Identity);
        graph.Connections.Should().OnlyContain(edge => graph.OverviewSnapshot!.ByKey[edge.Source!.Identity!].Parent == edge.Target!.Identity);

        await graph.GoBackAsync();
        graph.SelectedNode.Should().BeSameAs(leaf);
        graph.CurrentSlice!.Root.Should().Be(leaf.Identity);
        editor.ViewportZoom.Should().Be(1.7);
        var restoredCenter = PlanGraphViewportUiActionService.ViewportCenter(editor.ViewportLocation,
            new Size(editor.ActualWidth, editor.ActualHeight), editor.ViewportZoom);
        restoredCenter.X.Should().BeApproximately(savedCenter.X, 0.001);
        restoredCenter.Y.Should().BeApproximately(savedCenter.Y, 0.001);
    });
}
