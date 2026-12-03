using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using FluentAssertions;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Core.ViewModels;
using SqlXmlAnalyzer.Services;
using SqlXmlAnalyzer.Views;

namespace SqlXmlAnalyzer.Tests;

// STA layout and binding checks only: these do not constitute physical DPI or mouse acceptance.
public sealed class DeadlockWorkspaceUxLayoutTests
{
    [Theory]
    [InlineData(1500, 800, false)]
    [InlineData(800, 520, true)]
    [InlineData(640, 360, true)]
    public void EvidenceAndLocalDrawersPreserveGraphSelectionAndViewport(double width, double height, bool compact) => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView(out var model);
        Arrange(view, width, height);
        var canvas = view.GraphCanvas;
        var marker = new Border(); canvas.Children.Add(marker);
        view.ScaleTransform.ScaleX = view.ScaleTransform.ScaleY = 0.75;
        view.TranslateTransform.X = 123; view.TranslateTransform.Y = -45;
        var selected = model.DeadlockWorkspace.SourceTarget;
        var tabs = (TabControl)view.FindName("EvidenceTabs");
        tabs.SelectedIndex = 1;
        var toggle = (Button)view.FindName("EvidenceToggle");
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Arrange(view, width, height); tabs.Visibility.Should().Be(Visibility.Collapsed);
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Arrange(view, width, height); tabs.ActualHeight.Should().BeGreaterThan(60);
        tabs.SelectedIndex.Should().Be(1, "reopening evidence preserves the reader's chosen tab");
        view.CanvasBorder.ActualHeight.Should().BeGreaterThan(60);
        var splitter = (GridSplitter)view.FindName("EvidenceSplitter");
        splitter.Focusable.Should().BeTrue();
        var row = (RowDefinition)view.FindName("EvidenceRow");
        // A short workspace still supports an 80 DIP reader; larger ones can allocate 140.
        // The independent minimum graph-height assertion above remains identical in every case.
        double requestedHeight = height < 400 ? 80 : 140;
        row.Height = new GridLength(requestedHeight); Arrange(view, width, height);
        tabs.ActualHeight.Should().BeApproximately(requestedHeight, 1);
        view.CanvasBorder.ActualHeight.Should().BeGreaterThan(60);
        view.ToggleLeftButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Arrange(view, width, height);
        if (compact)
        {
            ((FrameworkElement)view.FindName("ObjectPanel")).Visibility.Should().Be(Visibility.Visible);
            view.ToggleRightButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Arrange(view, width, height);
            ((FrameworkElement)view.FindName("ObjectPanel")).Visibility.Should().Be(Visibility.Collapsed);
            ((FrameworkElement)view.FindName("DetailPanel")).Visibility.Should().Be(Visibility.Visible);
        }
        view.GraphCanvas.Should().BeSameAs(canvas); canvas.Children.Contains(marker).Should().BeTrue();
        model.DeadlockWorkspace.SourceTarget.Should().BeSameAs(selected);
        view.ScaleTransform.ScaleX.Should().Be(0.75);
        view.TranslateTransform.X.Should().Be(123); view.TranslateTransform.Y.Should().Be(-45);
        return Task.CompletedTask;
    });

    [Fact]
    public void EvidenceBindingsThemeAndWrapRemainLocal_AndSelectionDoesNotPan() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView(out var model);
        Arrange(view, 1500, 800);
        var graph = new DeadlockGraphUiState();
        _ = new DeadlockWorkspaceUiActionService(model, view, graph);
        view.ScaleTransform.ScaleX = view.ScaleTransform.ScaleY = 0.6;
        view.TranslateTransform.X = 120;
        model.DeadlockWorkspace.SelectProcess(model.DeadlockWorkspace.Analysis!.Processes.Single(p => p.Id == "a"));
        Arrange(view, 1500, 800);
        var sql = (TextBox)view.FindName("SqlEvidenceReader");
        sql.Text.Should().Be("SELECT synthetic"); sql.IsReadOnly.Should().BeTrue(); sql.TextWrapping.Should().Be(TextWrapping.NoWrap);
        ((CheckBox)view.FindName("SqlWrapToggle")).IsChecked = true;
        sql.TextWrapping.Should().Be(TextWrapping.Wrap);
        WorkspaceThemeService.Apply(view.Resources, true);
        sql.Background.Should().BeSameAs(view.Resources["SurfaceBrush"]);
        sql.Foreground.Should().BeSameAs(view.Resources["TextBrush"]);
        WorkspaceThemeService.Apply(view.Resources, false);
        sql.Background.Should().BeSameAs(view.Resources["SurfaceBrush"]);
        view.ScaleTransform.ScaleX.Should().Be(0.6); view.TranslateTransform.X.Should().Be(120);
        var next = new InputRecognitionService().Parse(InputRecognitionTests.Fixture("deadlock_multiple_events.xdl"));
        model.DeadlockWorkspace.Begin(next, next.Deadlocks[1]); Arrange(view, 1500, 800);
        sql.Text.Should().Be("尚未选择对象。");
        ((TextBox)view.FindName("XmlEvidenceReader")).Text.Should().NotContain("SELECT synthetic");
        return Task.CompletedTask;
    });

    [Fact]
    public void GraphLinkKeyboardSelectionHighlightsOnlyThatLink_AndEndpointsKeepTheViewport() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView(out var model);
        Arrange(view, 1500, 800);
        var state = new DeadlockGraphUiState();
        var geometry = new DeadlockGraphGeometryService();
        var elements = new DeadlockGraphElementUiActionService(new(), new(geometry), new(new(), new()), new(), geometry,
            view.GraphCanvas, view.ProcessesList, view.ResourcesList, state, model.DeadlockWorkspace.CaptureLinkSelection, view.OpenEvidence,
            item => { if (item is DeadlockProcess p) model.DeadlockWorkspace.SelectProcess(p); else if (item is LockResource r) model.DeadlockWorkspace.SelectResource(r); });
        var renderer = new DeadlockGraphRenderUiActionService(new(), new(), new(), view.GraphCanvas, view.CanvasBorder,
            view.ScaleTransform, view.TranslateTransform, state, elements.DrawProcessNode, elements.DrawResourceNode, elements.DrawEdge, action => action(), () => { });
        renderer.Render(model.DeadlockWorkspace.Analysis!.Graph);
        _ = new DeadlockWorkspaceUiActionService(model, view, state);
        view.ScaleTransform.ScaleX = view.ScaleTransform.ScaleY = 0.8;
        view.TranslateTransform.X = 222;
        model.DeadlockWorkspace.SelectProcess(model.DeadlockWorkspace.Analysis.Processes.Single(p => p.Id == "a"));
        var row = model.DeadlockWorkspace.RelatedRelations.Single(r => r.Resource?.SourceId == "key-ac" && r.Kind.StartsWith("原始等待"));
        var edge = state.ArrowCache.Single(pair => pair.Key.EvidenceId == row.Id).Value;
        edge.Label.IsHitTestVisible.Should().BeTrue(); edge.Label.Focusable.Should().BeTrue();
        edge.Label.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
            new TestPresentationSource(), 0, System.Windows.Input.Key.Space) { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });
        model.DeadlockWorkspace.SelectedRelation.Should().BeSameAs(row);
        state.ArrowCache.Where(pair => pair.Value.Line.Effect != null).Select(pair => pair.Key.EvidenceId).Should().Equal(row.Id);
        state.NodeElements["proc_id_a"].Effect.Should().NotBeNull();
        state.NodeElements["proc_id_b"].Effect.Should().BeNull();
        model.DeadlockWorkspace.OpenRelationEndpoint(row, "Resource");
        view.ResourcesList.SelectedItem.Should().BeSameAs(row.Resource);
        view.ScaleTransform.ScaleX.Should().Be(0.8); view.TranslateTransform.X.Should().Be(222);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateOrCancelledRenderCompletionDoesNotSelectOldVictims(bool cancel) => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var view = CreateView(out var model);
        var input = new InputRecognitionService().Parse(InputRecognitionTests.Fixture("deadlock_multiple_events.xdl"));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var service = new DeadlockAnalysisUiActionService(model, view.ProcessesList, view.ResourcesList, view.PatternsListBox,
            view.GraphCanvas, view.Playback, new TabControl(), _ => { }, (_, _) => { }, new(), (_, _) => pending.Task);
        model.DeadlockWorkspace.Begin(input, input.Deadlocks[0]);
        var first = new DeadlockAnalysisService().Analyze(input.Deadlocks[0].Document);
        var applying = service.ApplyAsync(new(input.Deadlocks[0].Document, "synthetic.xdl", first), cancellation.Token);
        model.DeadlockWorkspace.Begin(input, input.Deadlocks[1]);
        var second = new DeadlockAnalysisService().Analyze(input.Deadlocks[1].Document);
        model.DeadlockWorkspace.Complete(input.Deadlocks[1].Document, second);
        model.DeadlockWorkspace.SelectProcess(second.Processes.Single(p => p.Id == "p4"));
        if (cancel) cancellation.Cancel();
        pending.SetResult();
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => applying); else await applying;
        model.DeadlockWorkspace.Analysis.Should().BeSameAs(second);
        model.DeadlockWorkspace.SourceTarget!.Process!.Id.Should().Be("p4");
        model.DeadlockWorkspace.XmlEvidence.Should().NotContain("p1");
    });

    private sealed class TestPresentationSource : PresentationSource
    {
        public override Visual? RootVisual { get; set; }
        public override bool IsDisposed => false;
        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }

    private static DeadlockWorkspaceView CreateView(out MainViewModel model)
    {
        // Match the existing isolated WPF tests: satisfy playback's app-level style
        // dependencies with sealed styles. These tests make no production-theme/DPI claim.
        var app = System.Windows.Application.Current ?? new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string key in new[] { "MaterialDesignIconButton", "MaterialDesignFlatButton", "MaterialDesignRaisedButton", "MaterialDesignOutlinedButton", "SecondaryButtonStyle" })
        {
            if (app.Resources.Contains(key)) continue;
            var style = new Style(typeof(Button)); style.Seal(); app.Resources[key] = style;
        }
        model = new MainViewModel();
        var view = new DeadlockWorkspaceView { DataContext = model };
        WorkspaceThemeService.Apply(view.Resources, false);
        var input = new InputRecognitionService().Parse(InputRecognitionTests.Fixture("imp13_overlapping_deadlock.xdl"));
        model.DeadlockWorkspace.Begin(input, input.Deadlocks[0]);
        var analysis = new DeadlockAnalysisService().Analyze(input.Deadlocks[0].Document);
        model.DeadlockWorkspace.Complete(input.Deadlocks[0].Document, analysis);
        view.ProcessesList.ItemsSource = analysis.Processes;
        view.ResourcesList.ItemsSource = analysis.Resources;
        view.PatternsListBox.ItemsSource = analysis.Patterns;
        model.DeadlockWorkspace.SelectProcess(analysis.Processes.Single(p => p.Id == "a"));
        return view;
    }

    private static void Arrange(FrameworkElement view, double width, double height)
    {
        view.Measure(new Size(width, height)); view.Arrange(new Rect(0, 0, width, height)); view.UpdateLayout();
    }
}
