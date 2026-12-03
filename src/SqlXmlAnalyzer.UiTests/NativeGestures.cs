namespace SqlXmlAnalyzer.UiTests;

// Coordinates are physical UIA coordinates; only drag displacement crosses the DIP boundary.
public sealed record NativeDragThreshold(double HorizontalDip, double VerticalDip, uint WindowDpi)
{
    public double HorizontalPixels => HorizontalDip * WindowDpi / 96d;
    public double VerticalPixels => VerticalDip * WindowDpi / 96d;
    public bool Exceeded(double xPixels, double yPixels)
    {
        if (WindowDpi == 0 || HorizontalDip <= 0 || VerticalDip <= 0)
            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "DRAG_UNITS_UNCONFIRMED");
        return Math.Abs(xPixels) > HorizontalPixels || Math.Abs(yPixels) > VerticalPixels;
    }
}

public static class NativeGestures
{
    public static NativeEvent[] Click(Point point, Rectangle screen, bool twice = false) => twice
        ? [NativeEvent.Move(point, screen), NativeEvent.Button(false), NativeEvent.Button(true), NativeEvent.Button(false), NativeEvent.Button(true)]
        : [NativeEvent.Move(point, screen), NativeEvent.Button(false), NativeEvent.Button(true)];
    public static NativeEvent[] Drag(Point start, Point destination, Rectangle screen)
    {
        var events = new List<NativeEvent> { NativeEvent.Move(start, screen), NativeEvent.Button(false) };
        for (int i = 1; i <= 6; i++) events.Add(NativeEvent.Move(new(start.X + (destination.X - start.X) * i / 6,
            start.Y + (destination.Y - start.Y) * i / 6), screen));
        events.Add(NativeEvent.Button(true)); return events.ToArray();
    }
    public static NativeEvent[] Wheel(Point point, Rectangle screen, int delta) => [NativeEvent.Move(point, screen), NativeEvent.Wheel(delta)];
    public static NativeEvent[] Keys(ushort[] keys) => keys.Select(k => NativeEvent.Key(k, false)).Concat(keys.Reverse().Select(k => NativeEvent.Key(k, true))).ToArray();
    public static NativeEvent[] Text(string text) => text.SelectMany(c => new[] { NativeEvent.Unicode(c, false), NativeEvent.Unicode(c, true) }).ToArray();
}

public interface INativeClock
{
    long NowMilliseconds { get; }
    void Wait(int milliseconds);
}

public sealed class NativeGestureRunner(INativeClock clock)
{
    private long? _lastButtonAttempt;
    public NativeDelivery Execute(CaptureIdentity target, Func<NativeEvent[]> buildAtDelivery, INativeInputBackend backend,
        bool buttonGesture, uint doubleClickMilliseconds, long deadlineMilliseconds, Action<string, object>? record = null,
        bool expectedWindowTransition = false)
    {
        Prepare(target, backend, buttonGesture, doubleClickMilliseconds, deadlineMilliseconds);
        var events = buildAtDelivery(); // Rechecks ownership after any isolation wait.
        record?.Invoke("gesture-contract", new { DoubleClickMilliseconds = doubleClickMilliseconds,
            ButtonGesture = buttonGesture, InjectedEvents = events.Length,
            HandlerInvocationCount = "NOT_OBSERVABLE", DeadlineMilliseconds = deadlineMilliseconds });
        try { return NativeInput.Execute(target, events, backend, record, expectedWindowTransition); }
        finally { if (buttonGesture) _lastButtonAttempt = clock.NowMilliseconds; }
    }
    public T ExecuteContinuous<T>(CaptureIdentity target, INativeInputBackend backend, uint doubleClickMilliseconds,
        long deadlineMilliseconds, Func<T> gesture, Action<string, object>? record = null)
    {
        Prepare(target, backend, true, doubleClickMilliseconds, deadlineMilliseconds);
        record?.Invoke("gesture-contract", new { DoubleClickMilliseconds = doubleClickMilliseconds, ButtonGesture = true,
            Gesture = "One continuously held native drag; intermediate state readbacks", HandlerInvocationCount = "NOT_OBSERVABLE", DeadlineMilliseconds = deadlineMilliseconds });
        try { return gesture(); }
        finally { _lastButtonAttempt = clock.NowMilliseconds; }
    }
    private void Prepare(CaptureIdentity target, INativeInputBackend backend, bool buttonGesture, uint doubleClickMilliseconds, long deadlineMilliseconds)
    {
        NativeInput.Check(target, backend.Observe(target));
        if (buttonGesture && doubleClickMilliseconds == 0)
            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "DOUBLE_CLICK_TIME_UNAVAILABLE");
        if (buttonGesture && _lastButtonAttempt is long last)
        {
            long ready = checked(last + doubleClickMilliseconds + 1);
            if (ready >= deadlineMilliseconds) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "INPUT_GESTURE_DEADLINE");
            while (clock.NowMilliseconds < ready)
            {
                NativeInput.Check(target, backend.Observe(target));
                clock.Wait((int)Math.Min(20, ready - clock.NowMilliseconds));
            }
        }
        if (clock.NowMilliseconds >= deadlineMilliseconds) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "INPUT_GESTURE_DEADLINE");
        NativeInput.Check(target, backend.Observe(target));
    }
}
