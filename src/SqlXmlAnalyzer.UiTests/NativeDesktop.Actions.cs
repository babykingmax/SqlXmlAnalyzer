using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SqlXmlAnalyzer.UiTests;

public static partial class NativeDesktop
{
    [DllImport("user32.dll")] public static extern uint GetDoubleClickTime();
    [DllImport("user32.dll", SetLastError = true)] public static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SendMessageTimeout(nint hwnd, uint message, nint wparam, nint lparam, uint flags, uint timeout, out nint result);

    public static bool BeginBorderResize(CaptureIdentity identity, Rectangle before, int shrinkPixels, Action<string, object>? record = null)
    {
        var border = new System.Drawing.Point(before.Right - 1, before.Top + before.Height / 2);
        nint packed = (nint)((border.X & 0xffff) | ((border.Y & 0xffff) << 16));
        nint sent = SendMessageTimeout((nint)identity.Hwnd, 0x84, 0, packed, 2, 200, out var hit); // WM_NCHITTEST only.
        record?.Invoke("resize-hit-test", new { Point = border, Result = hit.ToInt64(), Succeeded = sent != 0, Error = sent == 0 ? Marshal.GetLastWin32Error() : 0 });
        if (sent == 0 || hit != 11) return false; // HTRIGHT; no guessed border gesture.
        Deliver(identity, () =>
        {
            if (!GetWindowRect((nint)identity.Hwnd, out var current) || current.Rectangle != before)
                throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "RESIZE_WINDOW_CHANGED");
            return NativeGestures.Drag(OwnedPoint(identity, new(border.X, border.Y, 1, 1)), new(border.X - shrinkPixels, border.Y), SystemInformation.VirtualScreen);
        }, true, record);
        return true;
    }

    public static NativeContinuousDelivery? ResizeContinuously(CaptureIdentity identity, Rectangle before, int shrinkPixels,
        Action<int, Rectangle> observe, Action<string, object>? record = null)
    {
        var backend = new Win32InputBackend();
        return Gestures.ExecuteContinuous(identity, backend, GetDoubleClickTime(), InputDeadlineMilliseconds(), () =>
        {
            StepDeadline.ThrowIfExpired();
            if (!GetWindowRect((nint)identity.Hwnd, out var current) || current.Rectangle != before)
                throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "RESIZE_WINDOW_CHANGED");
            var border = new System.Drawing.Point(before.Right - 1, before.Top + before.Height / 2);
            nint packed = (nint)((border.X & 0xffff) | ((border.Y & 0xffff) << 16));
            nint sent = SendMessageTimeout((nint)identity.Hwnd, 0x84, 0, packed, 2, 200, out var hit);
            record?.Invoke("resize-hit-test", new { Point = border, Result = hit.ToInt64(), Succeeded = sent != 0, Error = sent == 0 ? Marshal.GetLastWin32Error() : 0 });
            if (sent == 0 || hit != 11) return null; // The true current border must return HTRIGHT.
            var start = OwnedPoint(identity, new(border.X, border.Y, 1, 1));
            var destinations = Enumerable.Range(1, 3).Select(index => new System.Drawing.Point(start.X - shrinkPixels * index / 3, start.Y)).ToArray();
            int previousWidth = before.Width;
            return NativeContinuousGesture.Execute(identity, start, destinations, SystemInformation.VirtualScreen, backend, index =>
            {
                Rectangle actual;
                do
                {
                    StepDeadline.ThrowIfExpired();
                    var input = backend.Observe(identity);
                    NativeInput.Check(identity, input with { HeldKeys = input.HeldKeys.Where(key => key != 1).ToArray() });
                    if (!GetWindowRect((nint)identity.Hwnd, out var rect)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    actual = rect.Rectangle;
                    if (actual.Width < previousWidth) break;
                    Thread.Sleep(20);
                } while (true);
                previousWidth = actual.Width; observe(index, actual);
            }, StepDeadline.ThrowIfExpired, record);
        }, record);
    }

    private sealed class Win32InputBackend : INativeInputBackend
    {
        public int LastError { get; private set; }
        public NativeInputState Observe(CaptureIdentity target)
        {
            var identity = WindowFrameCapture.Identity((nint)target.Hwnd, target.ProcessId);
            var environment = ObserveEnvironment(includeDisplay: false);
            uint thread = GetWindowThreadProcessId((nint)target.Hwnd, out _);
            var gui = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
            int focusPid = 0;
            if (GetGUIThreadInfo(thread, ref gui)) { GetWindowThreadProcessId(gui.Focus, out uint pid); focusPid = (int)pid; }
            int[] held = new[] { 1, 2, 4, 0x10, 0x11, 0x12, 0x5B, 0x5C }
                .Where(key => (GetAsyncKeyState(key) & 0x8000) != 0).ToArray();
            return new(identity, GetForegroundWindow().ToInt64(), focusPid, (bool)environment["NativeInputPreflightReady"]!, held);
        }
        public uint Send(NativeEvent[] events, bool cleanup)
        {
            var inputs = events.Select(e => e.Kind is "Key" or "Unicode"
                ? new Input { Type = 1, Data = new() { Keyboard = new() { Key = e.Kind == "Key" ? e.Code : (ushort)0, Scan = e.Kind == "Unicode" ? e.Code : (ushort)0, Flags = e.Flags } } }
                : new Input { Data = new() { Mouse = new() { X = e.Kind == "Move" ? e.X : 0, Y = e.Y,
                    Data = e.Kind == "Wheel" ? unchecked((uint)e.X) : 0, Flags = e.Flags } } }).ToArray();
            uint count = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
            LastError = Marshal.GetLastWin32Error(); return count;
        }
    }

    private static Point Target(CaptureIdentity identity, Rectangle bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) throw new ProbeIssue("FAIL", "UNCONFIRMED", "INPUT_EMPTY_BOUNDS");
        var point = new Point { X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2 };
        if (!SystemInformation.VirtualScreen.Contains(point.X, point.Y)) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "INPUT_OFFSCREEN");
        GetWindowThreadProcessId(WindowFromPoint(point), out uint pid);
        if (pid != identity.ProcessId) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "INPUT_POINT_FOREIGN_WINDOW");
        return point;
    }
    private sealed class NativeClock : INativeClock
    {
        public long NowMilliseconds => Environment.TickCount64;
        public void Wait(int milliseconds) => Thread.Sleep(milliseconds);
    }
    private static readonly NativeGestureRunner Gestures = new(new NativeClock());
    private static long InputDeadlineMilliseconds()
    {
        var end = RunDeadline.Min(RunDeadline.Current, StepDeadline.Current?.DeadlineUtc ?? RunDeadline.Current);
        return checked(Environment.TickCount64 + (long)Math.Max(0, (end - DateTimeOffset.UtcNow).TotalMilliseconds));
    }
    private static NativeDelivery Deliver(CaptureIdentity identity, Func<NativeEvent[]> build, bool button,
        Action<string, object>? record, bool transition = false) => Gestures.Execute(identity, build, new Win32InputBackend(),
            button, GetDoubleClickTime(), InputDeadlineMilliseconds(), record, transition);
    private static System.Drawing.Point OwnedPoint(CaptureIdentity identity, Rectangle bounds)
    { var p = Target(identity, bounds); return new(p.X, p.Y); }
    public static NativeDragThreshold DragThreshold(CaptureIdentity identity)
    {
        uint systemDpi = GetDpiForSystem(), windowDpi = GetDpiForWindow((nint)identity.Hwnd);
        if (systemDpi == 0 || systemDpi != windowDpi)
            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "DRAG_WPF_SYSTEM_AND_WINDOW_DPI_DIFFER; threshold units not established");
        return new(GetSystemMetrics(68) * 96d / systemDpi, GetSystemMetrics(69) * 96d / systemDpi, windowDpi);
    }
    public static NativeDelivery Click(CaptureIdentity identity, Rectangle bounds, Action<string, object>? record = null, bool expectedWindowTransition = false, Func<Rectangle>? liveBounds = null) =>
        Deliver(identity, () => NativeGestures.Click(OwnedPoint(identity, liveBounds?.Invoke() ?? bounds), SystemInformation.VirtualScreen), true, record, expectedWindowTransition);
    public static NativeDelivery DoubleClick(CaptureIdentity identity, Rectangle bounds, Action<string, object>? record = null, Func<Rectangle>? liveBounds = null) =>
        Deliver(identity, () => NativeGestures.Click(OwnedPoint(identity, liveBounds?.Invoke() ?? bounds), SystemInformation.VirtualScreen, true), true, record);
    public static NativeDelivery Drag(CaptureIdentity identity, Rectangle bounds, System.Drawing.Point destination, Action<string, object>? record = null, Func<Rectangle>? liveBounds = null) =>
        Deliver(identity, () => NativeGestures.Drag(OwnedPoint(identity, liveBounds?.Invoke() ?? bounds),
            OwnedPoint(identity, new Rectangle(destination.X, destination.Y, 1, 1)), SystemInformation.VirtualScreen), true, record);
    public static NativeDelivery Wheel(CaptureIdentity identity, Rectangle bounds, int delta, Action<string, object>? record = null, Func<Rectangle>? liveBounds = null) =>
        Deliver(identity, () => NativeGestures.Wheel(OwnedPoint(identity, liveBounds?.Invoke() ?? bounds), SystemInformation.VirtualScreen, delta), false, record);
    public static NativeDelivery Keys(CaptureIdentity identity, ushort[] keys, Action<string, object>? record = null) =>
        Deliver(identity, () => NativeGestures.Keys(keys), false, record);
    public static NativeDelivery TypeText(CaptureIdentity identity, string text, Action<string, object>? record = null) =>
        Deliver(identity, () => NativeGestures.Text(text), false, record);
}
