using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanGraphReadingArchitectureTests
{
    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    [InlineData(5000)]
    public void Load_KeepsTheCompleteSnapshotAndLimitsCardsToAConnectedReadableBranch(int count) => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        Arrange(graph);
        await LoadWideGraph(graph, count);
        graph.OverviewSnapshot!.Nodes.Should().HaveCount(count);
        graph.Nodes.Should().HaveCount(64);
        graph.Connections.Should().HaveCount(63);
        graph.Connections.Should().OnlyContain(edge => graph.Nodes.Contains(edge.Source!) && graph.Nodes.Contains(edge.Target!));
        graph.CurrentSlice!.Boundaries.Should().HaveCount(count - 64);
        Editor(graph).ViewportZoom.Should().Be(1, "automatic branch entry preserves readable card text");
        var coordinates = graph.OverviewSnapshot.Nodes.ToDictionary(node => node.Key, node => (node.X, node.Y));
        var target = graph.AllNodes[^1];
        graph.SelectOperator(target.Identity!);
        await graph.PendingPage;
        graph.Nodes.Should().ContainSingle().Which.Should().BeSameAs(target);
        graph.Connections.Should().BeEmpty("the parent is outside this leaf branch and is represented by a boundary");
        graph.OverviewSnapshot.Nodes.Should().OnlyContain(node => coordinates[node.Key].X == node.X && coordinates[node.Key].Y == node.Y);
        graph.CurrentSlice!.Boundaries.Should().ContainSingle().Which.Reason.Should().Be(PlanGraphBoundaryReason.Parent);
    });

    [Fact]
    public void OverviewBranchBack_RestoresEachModesViewportAndSelection() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        Arrange(graph);
        await LoadWideGraph(graph, 130);
        Editor(graph).SetViewport(1.4, new Point(390, 760));
        var original = graph.SelectedNode;
        var originalSlice = graph.CurrentSlice!;
        graph.ShowOverview();
        Arrange(graph);
        var overview = (PlanGraphOverview)graph.FindName("Overview");
        var saved = new PlanGraphViewport(0.3, 430, 970);
        overview.SetViewport(saved);
        graph.SelectedNode = graph.AllNodes[90];
        await graph.ReadSelectedBranchAsync();
        Arrange(graph);
        graph.IsBranch.Should().BeTrue();
        Editor(graph).ViewportZoom.Should().Be(1);
        await graph.GoBackAsync();
        graph.IsOverview.Should().BeTrue();
        overview.Viewport.Should().Be(saved);
        graph.SelectedNode.Should().BeSameAs(graph.AllNodes[90]);
        graph.CurrentSlice!.Root.Should().Be(originalSlice.Root);
        graph.CurrentSlice.Keys.Should().Equal(originalSlice.Keys);
        graph.CurrentSlice.Boundaries.Should().Equal(originalSlice.Boundaries);
        overview.ReadingKeys.Should().BeEquivalentTo(originalSlice.Keys);
        graph.BranchAncestors.Should().BeEmpty();
        ((ListBox)graph.FindName("CrossPageSelector")).Items.Count.Should().Be(originalSlice.Boundaries.Length);
        await graph.GoBackAsync();
        Arrange(graph);
        graph.IsBranch.Should().BeTrue();
        Editor(graph).ViewportZoom.Should().Be(1.4);
        var center = PlanGraphViewportUiActionService.ViewportCenter(Editor(graph).ViewportLocation,
            new Size(Editor(graph).ActualWidth, Editor(graph).ActualHeight), Editor(graph).ViewportZoom);
        center.X.Should().BeApproximately(390, 0.01);
        center.Y.Should().BeApproximately(760, 0.01);
        graph.SelectedNode.Should().BeSameAs(original);
        graph.CanNavigateBack.Should().BeFalse();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BackToOverview_RestoresTheOriginalQueryPlanAndReadingRangeEvenDuringBranchCommit(bool waitForBranch) => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        string Query(string text) => $"<StmtSimple StatementText='{text}'><QueryPlan><RelOp NodeId='0' PhysicalOp='Concatenation'><Concat>{string.Concat(Enumerable.Range(1, 99).Select(index => $"<RelOp NodeId='{index}' PhysicalOp='Constant Scan'/>"))}</Concat></RelOp></QueryPlan></StmtSimple>";
        var input = new InputRecognitionService().Parse(PlanIdentityModelTests.Wrap(Query("SELECT 1") + Query("SELECT 2")));
        var graph = new PlanGraphControl();
        Arrange(graph);
        graph.LoadFromExecutionPlan(input.Document!, InputRecognitionService.ShowPlanNamespace);
        var originalSlice = graph.CurrentSlice!;
        graph.ShowOverview();
        var overview = (PlanGraphOverview)graph.FindName("Overview");
        var viewport = new PlanGraphViewport(0.25, 200, 400);
        overview.SetViewport(viewport);
        graph.SelectedNode = graph.AllNodes.First(node => node.Identity!.QueryPlan != originalSlice.Root.QueryPlan && node.NodeId == "90");
        var enteringBranch = graph.ReadSelectedBranchAsync();
        if (waitForBranch) await enteringBranch;

        await graph.GoBackAsync();
        await enteringBranch;

        graph.IsOverview.Should().BeTrue();
        overview.Viewport.Should().Be(viewport);
        graph.OverviewSnapshot!.Nodes.Should().HaveCount(100).And.OnlyContain(node => node.Key.QueryPlan == originalSlice.Root.QueryPlan);
        graph.CurrentSlice!.Root.Should().Be(originalSlice.Root);
        graph.CurrentSlice.Keys.Should().Equal(originalSlice.Keys);
        graph.CurrentSlice.Boundaries.Should().Equal(originalSlice.Boundaries);
        overview.ReadingKeys.Should().BeEquivalentTo(originalSlice.Keys);
        graph.BranchAncestors.Should().BeEmpty();
        ((ListBox)graph.FindName("CrossPageSelector")).Items.Count.Should().Be(originalSlice.Boundaries.Length);
        graph.Nodes.Count.Should().BeLessThanOrEqualTo(64);
        graph.PendingPage.IsCompletedSuccessfully.Should().BeTrue();
    });

    [Fact]
    public void NewerManualZoom_DuringBranchCommitWinsOverAutomaticOriginalSize() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        Arrange(graph);
        await LoadWideGraph(graph, 130);
        graph.SelectOperator(graph.AllNodes[90].Identity!);
        graph.SelectOperator(graph.AllNodes[91].Identity!);
        graph.ZoomIn();
        double zoom = Editor(graph).ViewportZoom;
        Point location = Editor(graph).ViewportLocation;
        await graph.PendingPage;
        graph.SelectedNode.Should().BeSameAs(graph.AllNodes[91]);
        graph.Nodes.Should().ContainSingle().Which.Should().BeSameAs(graph.AllNodes[91]);
        Editor(graph).ViewportZoom.Should().Be(zoom);
        Editor(graph).ViewportLocation.Should().Be(location);
    });

    [Fact]
    public void EvidenceNavigation_DoesNotPersistentlyUnfoldSavedAncestors() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        Arrange(graph);
        await LoadWideGraph(graph, 130);
        Arrange(graph);
        var root = graph.AllNodes[0];
        var button = WorkspaceAccessibility.Descendants(graph).OfType<Button>()
            .Single(button => button.Name == "CollapseNodeButton" && ReferenceEquals(button.DataContext, root));
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        await graph.PendingPage;
        root.IsCollapsed.Should().BeTrue();
        graph.Nodes.Should().ContainSingle();
        graph.SelectOperator(graph.AllNodes[90].Identity!);
        await graph.PendingPage;
        graph.SelectedNode.Should().BeSameAs(graph.AllNodes[90]);
        root.IsCollapsed.Should().BeTrue();
        await graph.GoBackAsync();
        root.IsCollapsed.Should().BeTrue();
        graph.Nodes.Should().ContainSingle().Which.Should().BeSameAs(root);
        graph.OverviewSnapshot!.Nodes.Should().HaveCount(130);
    });

    [Fact]
    public void SmallViewport_UsesSingleToolbarAndFooterRowsWithOverflow() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        graph.Measure(new Size(640, 360));
        graph.Arrange(new Rect(0, 0, 640, 360));
        await LoadWideGraph(graph, 100);
        graph.UpdateLayout();
        Editor(graph).ActualHeight.Should().BeGreaterThanOrEqualTo(360 * 0.65);
        graph.Nodes.Should().HaveCount(64);
        Editor(graph).ViewportZoom.Should().Be(1);
        WorkspaceAccessibility.Descendants(graph).OfType<ToolBar>().Single().ActualHeight.Should().BeLessThanOrEqualTo(40);
    });

    [Fact]
    public void ShortViewport_ReservesAtMostFiftyTwoDipForGraphCommandsAndStatus() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        graph.Measure(new Size(640, 222));
        graph.Arrange(new Rect(0, 0, 640, 222));
        graph.UpdateLayout();
        await LoadWideGraph(graph, 100);
        graph.UpdateLayout();
        graph.IsCompactGraph.Should().BeTrue();
        Editor(graph).ActualHeight.Should().BeGreaterThanOrEqualTo(170);
        ((TextBox)graph.FindName("GraphSearch")).ActualHeight.Should().Be(20);
        ((ComboBox)graph.FindName("CmbViewMode")).FontSize.Should().Be(13);
    });

    [Fact]
    public void FirstReading_WhenSmallPlanFitsAtOriginalSize_CentersTheCompleteBranch() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        Arrange(graph);
        await LoadWideGraph(graph, 2);
        var editor = Editor(graph);
        var visible = new Rect(editor.ViewportLocation, new Size(editor.ActualWidth, editor.ActualHeight));
        editor.ViewportZoom.Should().Be(1);
        foreach (var node in graph.Nodes)
            visible.Contains(new Rect(node.Location, new Size(PlanGraphNodeMetrics.Width, PlanGraphNodeMetrics.Height))).Should().BeTrue();
    });

    [Fact]
    public void LocateSelected_WhenOutsideCurrentBranch_KeepsTheReadingZoom() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        Arrange(graph);
        await LoadWideGraph(graph, 130);
        Editor(graph).SetViewport(1.7, new Point(2000, 4000));
        graph.SelectedNode = graph.AllNodes[90];
        graph.LocateSelectedNode();
        await graph.PendingPage;
        Editor(graph).ViewportZoom.Should().Be(1.7);
        graph.SelectedNode.Should().BeSameAs(graph.AllNodes[90]);
        graph.Nodes.Should().Contain(graph.SelectedNode!);
    });

    [Fact]
    public void LocateSelected_InOverviewKeepsOverviewModeAndItsZoom() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        Arrange(graph);
        await LoadWideGraph(graph, 130);
        graph.ShowOverview();
        var overview = (PlanGraphOverview)graph.FindName("Overview");
        overview.SetViewport(new(0.17, 10000, 20000));
        graph.SelectedNode = graph.AllNodes[90];
        graph.LocateSelectedNode();
        graph.IsOverview.Should().BeTrue();
        overview.Viewport.Zoom.Should().Be(0.17);
        var node = graph.OverviewSnapshot!.ByKey[graph.SelectedNode.Identity!];
        overview.Viewport.CenterX.Should().Be(node.X + PlanGraphNodeMetrics.Width / 2);
        overview.Viewport.CenterY.Should().Be(node.Y + PlanGraphNodeMetrics.Height / 2);
    });

    [Fact]
    public void Locate_WhenBackIsStillCommitting_SupersedesTheOlderSavedViewport() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        Arrange(graph);
        await LoadWideGraph(graph, 130);
        Editor(graph).SetViewport(1.7, new Point(50000, 50000));
        graph.SelectOperator(graph.AllNodes[90].Identity!);
        await graph.PendingPage;
        var back = graph.GoBackAsync();
        graph.LocateSelectedNode();
        await back;
        var editor = Editor(graph);
        editor.ViewportZoom.Should().Be(1, "the latest locate keeps the scale currently on screen, instead of applying the older saved 1.7");
        var bounds = new Rect(editor.ViewportLocation, new Size(editor.ActualWidth / editor.ViewportZoom, editor.ActualHeight / editor.ViewportZoom));
        var node = graph.SelectedNode!;
        bounds.Contains(new Point(node.Location.X + PlanGraphNodeMetrics.Width / 2, node.Location.Y + PlanGraphNodeMetrics.Height / 2)).Should().BeTrue();
    });

    [Fact]
    public void CrossQueryPlanNavigation_WithRepeatedNodeIds_KeepsSnapshotSliceAndBackIdentityTogether() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        string Query(string text) => $"<StmtSimple StatementText='{text}'><QueryPlan><RelOp NodeId='0' PhysicalOp='Concatenation'><Concat>{string.Concat(Enumerable.Range(1, 99).Select(index => $"<RelOp NodeId='{index}' PhysicalOp='Constant Scan'/>") )}</Concat></RelOp></QueryPlan></StmtSimple>";
        var input = new InputRecognitionService().Parse(PlanIdentityModelTests.Wrap(Query("SELECT 1") + Query("SELECT 2")));
        var graph = new PlanGraphControl();
        Arrange(graph);
        graph.LoadFromExecutionPlan(input.Document!, InputRecognitionService.ShowPlanNamespace);
        var first = graph.SelectedNode!;
        graph.CurrentSlice!.Boundaries.Should().NotBeEmpty();
        var other = graph.AllNodes.First(node => node.Identity!.QueryPlan != first.Identity!.QueryPlan && node.NodeId == first.NodeId);
        graph.SelectOperator(other.Identity!);
        await graph.PendingPage;
        graph.SelectedNode.Should().BeSameAs(other);
        graph.OverviewSnapshot!.Nodes.Should().OnlyContain(node => node.Key.QueryPlan == other.Identity!.QueryPlan);
        graph.CurrentSlice!.Keys.Should().OnlyContain(key => key.QueryPlan == other.Identity!.QueryPlan);
        await graph.GoBackAsync();
        graph.SelectedNode.Should().BeSameAs(first);
        graph.OverviewSnapshot!.Nodes.Should().OnlyContain(node => node.Key.QueryPlan == first.Identity!.QueryPlan);
        graph.CurrentSlice!.Keys.Should().OnlyContain(key => key.QueryPlan == first.Identity!.QueryPlan);
    });

    [Fact]
    public void FoldingCurrentRoot_PreservesItsContainerAndKeyboardFocusForTheNextCommand() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var graph = new PlanGraphControl();
        var window = new Window { Content = graph, Width = 900, Height = 600, Left = -20000, Top = 0,
            WindowStartupLocation = WindowStartupLocation.Manual, ShowInTaskbar = false };
        try
        {
            window.Show();
            window.Activate();
            await LoadWideGraph(graph, 100);
            window.UpdateLayout();
            var root = graph.AllNodes[0];
            var container = Editor(graph).ItemContainerGenerator.ContainerFromItem(root);
            var button = WorkspaceAccessibility.Descendants(container).OfType<Button>().Single(item => item.Name == "CollapseNodeButton");
            Keyboard.Focus(button);
            Keyboard.FocusedElement.Should().BeSameAs(button);
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await graph.PendingPage;
            window.UpdateLayout();
            Editor(graph).ItemContainerGenerator.ContainerFromItem(root).Should().BeSameAs(container);
            Keyboard.FocusedElement.Should().BeSameAs(button);
            root.IsCollapsed.Should().BeTrue();
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await graph.PendingPage;
            window.UpdateLayout();
            root.IsCollapsed.Should().BeFalse();
            Keyboard.FocusedElement.Should().BeSameAs(button);
        }
        finally { window.Close(); }
    });

    private static PlanGraphEditor Editor(PlanGraphControl graph) => (PlanGraphEditor)graph.FindName("Editor");
    private static void Arrange(PlanGraphControl graph)
    {
        graph.Measure(new Size(900, 600));
        graph.Arrange(new Rect(0, 0, 900, 600));
        graph.UpdateLayout();
    }

    private static async Task LoadWideGraph(PlanGraphControl graph, int count)
    {
        string leaves = string.Concat(Enumerable.Range(1, count - 1).Select(index => $"<RelOp NodeId='{index}' PhysicalOp='Constant Scan' EstimateRows='1'/>"));
        var input = new InputRecognitionService().Parse(PlanIdentityModelTests.Wrap($"<StmtSimple StatementText='SELECT 1'><QueryPlan><RelOp NodeId='0' PhysicalOp='Concatenation' EstimateRows='1'><Concat>{leaves}</Concat></RelOp></QueryPlan></StmtSimple>"));
        var operators = PlanIdentityAdapter.GetOperatorSources(input.Document!, InputRecognitionService.ShowPlanNamespace);
        var prepared = new PlanGraphLoadUiActionService().Load(input.Document!, InputRecognitionService.ShowPlanNamespace,
            new ObservableCollection<PlanNodeViewModel>(), new ObservableCollection<ConnectionViewModel>(),
            graph.CaptureLoadOptions(operators, null, [], CancellationToken.None));
        await graph.ApplyPreparedAsync(input.Document!, InputRecognitionService.ShowPlanNamespace, prepared, CancellationToken.None);
    }
}
