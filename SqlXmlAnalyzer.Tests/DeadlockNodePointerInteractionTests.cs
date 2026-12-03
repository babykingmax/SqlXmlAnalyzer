using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class DeadlockNodePointerInteractionTests
{
    [Fact]
    public void ClickJitterAndDrag_HaveSeparateSelectionAndMovementOutcomes()
    {
        var gesture = new DeadlockNodePointerInteraction();
        gesture.Press(new Point(10, 10), 1).Should().Be(DeadlockPointerAction.None);
        gesture.Move(new Point(14, 14), 4, 4).Should().Be(DeadlockPointerAction.None);
        gesture.Release().Should().Be(DeadlockPointerAction.Select);
        gesture.Press(new Point(10, 10), 1);
        gesture.Move(new Point(15, 10), 4, 4).Should().Be(DeadlockPointerAction.Drag);
        gesture.Move(new Point(10, 10), 4, 4).Should().Be(DeadlockPointerAction.Drag);
        gesture.Release().Should().Be(DeadlockPointerAction.None);
    }

    [Fact]
    public void DoubleClickOpensOnce_AndCaptureLossCancelsSelection()
    {
        var gesture = new DeadlockNodePointerInteraction();
        gesture.Press(new Point(), 1);
        gesture.Release().Should().Be(DeadlockPointerAction.Select);
        gesture.Press(new Point(), 2).Should().Be(DeadlockPointerAction.OpenEvidence);
        gesture.Move(new Point(30, 30), 4, 4).Should().Be(DeadlockPointerAction.None);
        gesture.Release().Should().Be(DeadlockPointerAction.None);
        gesture.Press(new Point(), 1); gesture.Cancel();
        gesture.Release().Should().Be(DeadlockPointerAction.None);
    }

    [Fact]
    public void KeyboardNodeSelectionUsesExactObject_AndStaleNodesCannotSelectAnotherEvent() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var (_, analysis, _) = DeadlockWorkspaceUxTests.Open();
        var processes = new ListView { ItemsSource = analysis.Processes };
        var resources = new ListView { ItemsSource = analysis.Resources };
        var canvas = new Canvas();
        var card = new Border(); canvas.Children.Add(card);
        var positions = new Dictionary<string, Point> { ["proc_id_b"] = new(20, 30) };
        object? selected = analysis.Processes.Single(p => p.Id == "a");
        int opens = 0;
        new DeadlockNodeInteractionBinder(new DeadlockNodeDragService(), new DeadlockGraphSelectionService())
            .Attach(card, "proc_id_b", canvas, positions, new Dictionary<string, (string, string)>(), processes, resources,
                _ => throw new InvalidOperationException("Keyboard selection must not move a node."), () => opens++, target => selected = target);
        void Key(Key key) => card.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, new HwndSourceForTests(), 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
        Key(System.Windows.Input.Key.Space);
        selected.Should().BeSameAs(analysis.Processes.Single(p => p.Id == "b"));
        opens.Should().Be(0); positions["proc_id_b"].Should().Be(new Point(20, 30));
        Key(System.Windows.Input.Key.Enter); opens.Should().Be(1);
        var (_, next, _) = DeadlockWorkspaceUxTests.Open();
        processes.ItemsSource = next.Processes; resources.ItemsSource = next.Resources;
        selected = null;
        Key(System.Windows.Input.Key.Enter);
        selected.Should().BeNull(); opens.Should().Be(1);
        return Task.CompletedTask;
    });

    private sealed class HwndSourceForTests : PresentationSource
    {
        public override System.Windows.Media.Visual? RootVisual { get; set; }
        public override bool IsDisposed => false;
        protected override System.Windows.Media.CompositionTarget? GetCompositionTargetCore() => null;
    }
}
