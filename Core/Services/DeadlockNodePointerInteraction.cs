using System;
using System.Windows;

namespace SqlXmlAnalyzer.Core.Services;

internal enum DeadlockPointerAction { None, Select, Drag, OpenEvidence }

internal sealed class DeadlockNodePointerInteraction
{
    private Point _pressedAt;
    private bool _pressed;
    private bool _dragging;

    public DeadlockPointerAction Press(Point viewportPoint, int clickCount)
    {
        Cancel();
        if (clickCount == 2) return DeadlockPointerAction.OpenEvidence;
        _pressed = true;
        _pressedAt = viewportPoint;
        return DeadlockPointerAction.None;
    }

    public DeadlockPointerAction Move(Point viewportPoint, double horizontalThreshold, double verticalThreshold)
    {
        if (!_pressed) return DeadlockPointerAction.None;
        _dragging |= Math.Abs(viewportPoint.X - _pressedAt.X) > horizontalThreshold ||
            Math.Abs(viewportPoint.Y - _pressedAt.Y) > verticalThreshold;
        return _dragging ? DeadlockPointerAction.Drag : DeadlockPointerAction.None;
    }

    public DeadlockPointerAction Release()
    {
        var action = _pressed && !_dragging ? DeadlockPointerAction.Select : DeadlockPointerAction.None;
        Cancel();
        return action;
    }

    public void Cancel() { _pressed = false; _dragging = false; }
}
