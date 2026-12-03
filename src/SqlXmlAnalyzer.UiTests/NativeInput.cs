namespace SqlXmlAnalyzer.UiTests;

public sealed record NativeEvent(string Kind, int X, int Y, ushort Code, uint Flags)
{
    public static NativeEvent Key(ushort code, bool up) => new("Key", 0, 0, code, up ? 2u : 0u);
    public static NativeEvent Unicode(char code, bool up) => new("Unicode", 0, 0, code, up ? 6u : 4u);
    public static NativeEvent Button(bool up) => new("Mouse", 0, 0, 0, up ? 4u : 2u);
    public static NativeEvent Wheel(int delta) => new("Wheel", delta, 0, 0, 0x800);
    public static NativeEvent Move(Point point, Rectangle virtualScreen)
    {
        if (virtualScreen.Width < 2 || virtualScreen.Height < 2 || !virtualScreen.Contains(point))
            throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "INPUT_POINT_OUTSIDE_DESKTOP");
        return new("Move", (int)Math.Round((point.X - virtualScreen.Left) * 65535.0 / (virtualScreen.Width - 1)),
            (int)Math.Round((point.Y - virtualScreen.Top) * 65535.0 / (virtualScreen.Height - 1)), 0, 0xE001);
    }
}
public sealed record NativeInputState(CaptureIdentity Identity, long ForegroundHwnd, int FocusProcessId, bool DesktopReady, int[] HeldKeys);
public sealed record NativeDelivery(int Requested, uint Inserted, NativeInputState Before, NativeInputState? After,
    string Mechanism = "Win32.SendInput", string StateAssertion = "NOT_RUN; delivery alone is not functional success");
public interface INativeInputBackend
{
    NativeInputState Observe(CaptureIdentity target);
    uint Send(NativeEvent[] events, bool cleanup);
    int LastError { get; }
}

public static class NativeInput
{
    public static NativeDelivery Execute(CaptureIdentity target, NativeEvent[] events, INativeInputBackend backend,
        Action<string, object>? record = null, bool expectedWindowTransition = false)
    {
        if (events.Length == 0) throw new ArgumentException("Empty native input sequence");
        var before = backend.Observe(target);
        Check(target, before);
        record?.Invoke("before-send", new { Target = target, Before = before, Events = events.Select(e => new { e.Kind, e.Flags }).ToArray() });
        // Unicode text and filenames deliberately do not enter runtime logs.
        uint sent = backend.Send(events, cleanup: false);
        int error = backend.LastError;
        if (sent > events.Length) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "INPUT_INVALID_INSERTED_COUNT");
        var held = new List<NativeEvent>();
        foreach (var input in events.Take((int)sent))
        {
            if (input.Kind is "Key" or "Unicode")
            {
                if ((input.Flags & 2) == 0) held.Add(input with { Flags = input.Flags | 2 });
                else held.RemoveAll(e => e.Kind == input.Kind && e.Code == input.Code);
            }
            else if (input.Kind == "Mouse" && input.Flags == 2) held.Add(NativeEvent.Button(true));
            else if (input.Kind == "Mouse" && input.Flags == 4) held.RemoveAll(e => e.Kind == "Mouse");
        }
        try
        {
            record?.Invoke("after-send", new { Requested = events.Length, Inserted = sent, Win32Error = sent == events.Length ? (int?)null : error });
            if (sent != events.Length)
                throw new ProbeIssue("BLOCKED", "ENVIRONMENT", $"INPUT_PARTIAL {sent}/{events.Length}; Win32={error}; UIPI not inferred");
            // Only explicit open/submit-dialog actions defer the after-window assertion.
            // Their caller must wait for the exact owned dialog/parent, never infer success here.
            var after = expectedWindowTransition ? null : backend.Observe(target);
            if (after != null) Check(target, after);
            return new(events.Length, sent, before, after);
        }
        finally
        {
            if (held.Count > 0)
            {
                held.Reverse();
                uint released = backend.Send(held.ToArray(), cleanup: true);
                record?.Invoke("cleanup", new { Requested = held.Count, Inserted = released });
                if (released != held.Count) HarnessLog.Event(LogLevel.Error, "INPUT_RELEASE_FAILED", "Owned input release incomplete");
            }
        }
    }

    public static void Check(CaptureIdentity expected, NativeInputState actual)
    {
        if (actual.Identity != expected) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "INPUT_IDENTITY_CHANGED");
        if (!actual.DesktopReady || actual.ForegroundHwnd != expected.Hwnd || actual.FocusProcessId != expected.ProcessId)
            throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "INPUT_DESKTOP_FOREGROUND_OR_FOCUS");
        if (actual.HeldKeys.Length != 0) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "INPUT_USER_KEY_HELD");
    }
}
