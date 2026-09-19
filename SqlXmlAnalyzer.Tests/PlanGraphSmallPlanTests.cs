using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanGraphSmallPlanTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SixJoinPlan_LoadsAllTwentyOperatorsAndNineteenEdgesAtEveryDepth(bool compact) => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl { CompactNodes = compact };
        Arrange(graph);
        await Load(graph, InputRecognitionTests.Fixture("small_plan_six_left_joins.sqlplan"));
        graph.AllNodes.Should().HaveCount(20);
        graph.Nodes.Should().HaveCount(20);
        graph.Connections.Should().HaveCount(19);
        graph.CurrentSlice!.Keys.Should().BeEquivalentTo(graph.AllNodes.Select(node => node.Identity));
        graph.CurrentSlice.Boundaries.Should().BeEmpty();
        graph.CurrentSlice.HiddenDescendantCount.Should().Be(0);
        graph.Nodes.Count(node => node.PhysicalOp == "Nested Loops").Should().Be(6);
        graph.Nodes.Where(node => node.PhysicalOp == "Nested Loops").Should().OnlyContain(node => node.CompactObjectDisplay == "Left Outer Join");
        graph.Nodes.Count(node => node.PhysicalOp == "Compute Scalar").Should().Be(7);
        graph.Nodes.Count(node => node.PhysicalOp == "Clustered Index Seek").Should().Be(7);
        graph.Connections.Should().OnlyContain(edge => graph.Nodes.Contains(edge.Source!) && graph.Nodes.Contains(edge.Target!));
        graph.Nodes.Should().OnlyContain(node => node.CompactNode == compact);
        Editor(graph).ViewportZoom.Should().Be(1);
    });

    [Fact]
    public void CompactMode_KeepsFactsSelectionAndRealCardGeometryAcrossLayoutAndBack() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        Arrange(graph);
        await Load(graph, InputRecognitionTests.Fixture("small_plan_six_left_joins.sqlplan"));
        var nodes = graph.AllNodes.ToArray();
        var facts = nodes.Select(node => node.Facts).ToArray();
        graph.SelectedNode = nodes.Last();
        graph.CompactNodes = true;
        await graph.PendingPage;
        Arrange(graph);
        graph.FitCurrentGraph();
        Editor(graph).ViewportZoom.Should().Be(1, "the full compact join chain fits without shrinking text");
        graph.SelectedNode.Should().BeSameAs(nodes.Last());
        graph.Nodes.Should().HaveCount(20);
        nodes.Select(node => node.Facts).Should().Equal(facts);
        graph.CapturePreferences().CompactNodes.Should().BeTrue();
        var viewport = new Rect(Editor(graph).ViewportLocation, new Size(Editor(graph).ActualWidth, Editor(graph).ActualHeight));
        foreach (var node in nodes)
        {
            var container = (FrameworkElement)Editor(graph).ItemContainerGenerator.ContainerFromItem(node);
            container.ActualWidth.Should().Be(140);
            container.ActualHeight.Should().Be(92);
            viewport.Contains(new Rect(node.Location, container.RenderSize)).Should().BeTrue();
            var title = WorkspaceAccessibility.Descendants(container).OfType<TextBlock>().Single(text => text.Name == "CompactOperatorName");
            title.FontSize.Should().Be(13);
            title.ActualHeight.Should().BeGreaterThan(0);
        }
        foreach (var edge in graph.Connections)
        {
            edge.SourceLocation.Should().Be(new Point(edge.Source!.Location.X, edge.Source.Location.Y + 46));
            edge.TargetLocation.Should().Be(new Point(edge.Target!.Location.X + 140, edge.Target.Location.Y + 46));
        }
        graph.LayoutMode = PlanLayoutMode.Vertical;
        await graph.PendingPage;
        foreach (var edge in graph.Connections)
        {
            edge.SourceLocation.Should().Be(new Point(edge.Source!.Location.X + 70, edge.Source.Location.Y));
            edge.TargetLocation.Should().Be(new Point(edge.Target!.Location.X + 70, edge.Target.Location.Y + 92));
        }
        graph.ShowOverview();
        var overview = (PlanGraphOverview)graph.FindName("Overview");
        overview.Snapshot!.CardMetrics.Should().Be(PlanGraphNodeMetrics.Compact);
        await graph.ReadSelectedBranchAsync();
        graph.Nodes.Should().ContainSingle();
        await graph.GoBackAsync();
        graph.CurrentSlice!.Keys.Should().HaveCount(20);
        overview.ReadingKeys.Should().HaveCount(20);
        graph.CompactNodes = false;
        await graph.PendingPage;
        nodes.Should().OnlyContain(node => node.CardWidth == 260 && node.CardHeight == 88);
        graph.SelectedNode.Should().BeSameAs(nodes.Last());
    });

    [Fact]
    public void SmallForest_InitiallyIncludesEveryRootAndRestoresThemAfterBranchNavigation() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        Arrange(graph);
        await Load(graph, PlanIdentityModelTests.Wrap("<StmtSimple><QueryPlan><RelOp NodeId='0' PhysicalOp='Constant Scan'/><RelOp NodeId='0' PhysicalOp='Constant Scan'/></QueryPlan></StmtSimple>"));
        graph.Nodes.Should().HaveCount(2);
        graph.Connections.Should().BeEmpty();
        var second = graph.AllNodes[1];
        graph.SelectedNode = second;
        await graph.ReadSelectedBranchAsync();
        graph.Nodes.Should().ContainSingle().Which.Should().BeSameAs(second);
        await graph.GoBackAsync();
        graph.Nodes.Should().HaveCount(2);
        graph.CurrentSlice!.HiddenDescendantCount.Should().Be(0);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WidePlan_ShowsHiddenCountOnTheRootAndSearchableInputsWithCorrectBackState(bool compact) => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl { CompactNodes = compact };
        Arrange(graph);
        var leaves = string.Concat(Enumerable.Range(1, 99).Select(index => $"<RelOp NodeId='{index}' PhysicalOp='Constant Scan'/>"));
        await Load(graph, PlanIdentityModelTests.Wrap($"<StmtSimple><QueryPlan><RelOp NodeId='0' PhysicalOp='Concatenation'><Concat>{leaves}</Concat></RelOp></QueryPlan></StmtSimple>"));
        Arrange(graph);
        var root = graph.AllNodes[0];
        root.HiddenInputNodes.Should().Be(36);
        graph.BreadcrumbDescription.Should().Contain("36");
        graph.Nodes.Should().HaveCount(64);
        var container = (FrameworkElement)Editor(graph).ItemContainerGenerator.ContainerFromItem(root);
        container.ActualHeight.Should().Be(root.CardHeight + PlanGraphNodeMetrics.BoundaryHeight);
        var button = WorkspaceAccessibility.Descendants(container).OfType<Button>().Single(item => item.Name == "NodeBoundaryButton");
        button.Visibility.Should().Be(Visibility.Visible);
        button.Content.Should().Be("另有 36 个节点 ›");
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        try
        {
            var choices = (ListBox)graph.FindName("CrossPageSelector");
            choices.Items.Count.Should().Be(36);
            ((TextBox)graph.FindName("BoundarySearch")).Text = "#99 ";
            choices.Items.Count.Should().Be(1);
            choices.SelectedIndex = 0;
            await graph.PendingPage;
            graph.SelectedNode!.NodeId.Should().Be("99");
            graph.Nodes.Should().ContainSingle();
            await graph.GoBackAsync();
            graph.Nodes.Should().HaveCount(64);
            root.HiddenInputNodes.Should().Be(36);
            graph.CompactNodes.Should().Be(compact);
        }
        finally { ((Popup)graph.FindName("BoundaryPopup")).IsOpen = false; }
    });

    [Fact]
    public void SingleDepthBoundary_DrillsDownDirectlyAndReturnsToThePreviousBranch() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        Arrange(graph);
        string chain = "<RelOp NodeId='19' PhysicalOp='Constant Scan'/>";
        // Use the complete QueryPlan size (65), not the local branch size, to keep the large-plan limit.
        for (int id = 18; id >= 0; id--) chain = $"<RelOp NodeId='{id}' PhysicalOp='Compute Scalar'><ComputeScalar>{chain}</ComputeScalar></RelOp>";
        string siblings = string.Concat(Enumerable.Range(20, 45).Select(id => $"<RelOp NodeId='{id}' PhysicalOp='Constant Scan'/>"));
        await Load(graph, PlanIdentityModelTests.Wrap($"<StmtSimple><QueryPlan>{chain}{siblings}</QueryPlan></StmtSimple>"));
        Arrange(graph);
        var boundaryNode = graph.Nodes.Single(node => node.NodeId == "3");
        boundaryNode.HiddenInputNodes.Should().Be(16);
        var container = (FrameworkElement)Editor(graph).ItemContainerGenerator.ContainerFromItem(boundaryNode);
        WorkspaceAccessibility.Descendants(container).OfType<Button>().Single(button => button.Name == "NodeBoundaryButton")
            .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await graph.PendingPage;
        graph.CurrentSlice!.Root.NodeId.Should().Be("4");
        graph.Nodes.Should().HaveCount(4);
        await graph.GoBackAsync();
        graph.CurrentSlice!.Root.NodeId.Should().Be("0");
        graph.Nodes.Should().HaveCount(4);
    });

    private static PlanGraphEditor Editor(PlanGraphControl graph) => (PlanGraphEditor)graph.FindName("Editor");
    private static void Arrange(PlanGraphControl graph)
    {
        // Match the measured 1518 x 743 net canvas in the production 1920 x 1080 window.
        graph.Measure(new Size(1520, 819)); graph.Arrange(new Rect(0, 0, 1520, 819)); graph.UpdateLayout();
    }
    private static async Task Load(PlanGraphControl graph, string xml)
    {
        var input = new InputRecognitionService().Parse(xml);
        var ns = InputRecognitionService.ShowPlanNamespace;
        var operators = PlanIdentityAdapter.GetOperatorSources(input.Document!, ns);
        var prepared = new PlanGraphLoadUiActionService().Load(input.Document!, ns,
            new ObservableCollection<PlanNodeViewModel>(), new ObservableCollection<ConnectionViewModel>(),
            graph.CaptureLoadOptions(operators, null, [], CancellationToken.None));
        await graph.ApplyPreparedAsync(input.Document!, ns, prepared, CancellationToken.None);
    }
}
