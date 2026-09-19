using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FluentAssertions;
using Nodify;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanGraphLocalGestureTests
{
    [Fact]
    public void ControlWheel_KeepsMouseAnchorAndDoesNotChangeGlobalMappings() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var editor = Editor();
        var mapping = EditorGestures.Mappings.Editor.ZoomModifierKey;
        editor.SetViewport(0.75, new Point(800, 900));
        var pointer = new Point(130, 225);
        var anchor = new Point(editor.ViewportLocation.X + pointer.X / editor.ViewportZoom,
            editor.ViewportLocation.Y + pointer.Y / editor.ViewportZoom);
        editor.HandleGraphWheel(120, ModifierKeys.Control, pointer).Should().BeTrue();
        editor.ViewportZoom.Should().BeApproximately(0.9, 0.000001);
        var rendered = editor.ViewportTransform.Transform(anchor);
        rendered.X.Should().BeApproximately(pointer.X, 0.000001);
        rendered.Y.Should().BeApproximately(pointer.Y, 0.000001);
        EditorGestures.Mappings.Editor.ZoomModifierKey.Should().Be(mapping);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(ModifierKeys.None, false)]
    [InlineData(ModifierKeys.Shift, true)]
    public void Wheel_PansOneAxisWithoutZoom(ModifierKeys modifier, bool horizontal) => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var editor = Editor();
        editor.SetViewport(2, new Point(800, 900));
        Point start = editor.ViewportLocation;
        editor.HandleGraphWheel(120, modifier, new Point(40, 50)).Should().BeTrue();
        editor.ViewportZoom.Should().Be(2);
        editor.ViewportLocation.X.Should().BeApproximately(start.X - (horizontal ? 24 : 0), 0.000001);
        editor.ViewportLocation.Y.Should().BeApproximately(start.Y - (horizontal ? 0 : 24), 0.000001);
        return Task.CompletedTask;
    });

    [Fact]
    public void NestedListAndDropdown_KeepTheirOwnWheelHandling() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var editor = Editor();
        editor.IsNestedScrollControl(new ComboBox()).Should().BeTrue();
        editor.IsNestedScrollControl(new ListBox()).Should().BeTrue();
        editor.IsNestedScrollControl(new ScrollViewer()).Should().BeTrue();
        editor.IsNestedScrollControl(new TextBlock()).Should().BeFalse();
        return Task.CompletedTask;
    });

    [Fact]
    public void BlankDrag_OnlyCapturesAfterThresholdAndClearsPendingState() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var service = new PlanGraphPanUiActionService();
        int captures = 0;
        Point viewport = new(200, 300);
        var state = service.BeginPan(null, new Point(100, 100), () => captures++, new(false, new Point()));
        state = service.Pan(state, new Point(100.1, 100.1), viewport, 1, p => viewport = p, () => { captures++; return true; });
        captures.Should().Be(0);
        viewport.Should().Be(new Point(200, 300));
        state = service.Pan(state, new Point(140, 150), viewport, 1, p => viewport = p, () => { captures++; return true; });
        captures.Should().Be(1);
        state.IsPanning.Should().BeTrue();
        viewport.Should().Be(new Point(160, 250));
        state = service.EndPan(state, () => { });
        state.IsPending.Should().BeFalse();
        state.IsPanning.Should().BeFalse();
        var pending = service.BeginPan(null, new Point(100, 100), () => captures++, state);
        service.EndPan(pending, () => throw new InvalidOperationException("pending gestures own no capture")).IsPending.Should().BeFalse();
        return Task.CompletedTask;
    });

    [Fact]
    public void NodeFocus_SelectsFactsWithoutChangingViewport() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var graph = new PlanGraphControl();
        graph.LoadFromExecutionPlan(SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap("<StmtSimple><QueryPlan><RelOp NodeId='0' PhysicalOp='Constant Scan'/></QueryPlan></StmtSimple>")), InputRecognitionService.ShowPlanNamespace);
        graph.Measure(new Size(900, 600)); graph.Arrange(new Rect(0, 0, 900, 600)); graph.UpdateLayout();
        var editor = (PlanGraphEditor)graph.FindName("Editor");
        editor.SetViewport(1.5, new Point(1200, 1300));
        var location = editor.ViewportLocation;
        graph.SelectKeyboardNode(graph.Nodes[0]);
        graph.SelectedNode.Should().Be(graph.Nodes[0]);
        editor.ViewportZoom.Should().Be(1.5);
        editor.ViewportLocation.Should().Be(location);
        return Task.CompletedTask;
    });

    private static PlanGraphEditor Editor()
    {
        var editor = new PlanGraphEditor();
        editor.Measure(new Size(900, 600)); editor.Arrange(new Rect(0, 0, 900, 600)); editor.UpdateLayout();
        return editor;
    }
}
