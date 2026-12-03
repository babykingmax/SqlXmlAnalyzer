using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace SqlXmlAnalyzer.UiTests;

public static partial class NativeDesktop
{
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct Rect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle Rectangle => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput
    { public int X, Y; public uint Data, Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion
    { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyboardInput Keyboard; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput
    { public ushort Key, Scan; public uint Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Input
    { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Sequential)] private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretRect;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint threadId);
    [DllImport("user32.dll")] private static extern nint GetProcessWindowStation();
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool GetUserObjectInformation(nint handle, int index, StringBuilder? text, uint length, out uint needed);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)] public static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetClientRect(nint window, out Rect rect);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(nint token, int tokenClass, nint info, int length, out int needed);
    [DllImport("advapi32.dll")] private static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("advapi32.dll")] private static extern nint GetSidSubAuthority(nint sid, uint index);
    [DllImport("kernel32.dll")] internal static extern bool CloseHandle(nint handle);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool WTSQuerySessionInformation(nint server, int session, int infoClass, out nint buffer, out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint memory);

    private static string DesktopName(nint handle)
    {
        var text = new StringBuilder(256);
        return GetUserObjectInformation(handle, 2, text, 512, out _) ? text.ToString() : $"ERROR:{Marshal.GetLastWin32Error()}";
    }

    public static object Integrity(Process process)
    {
        if (!OpenProcessToken(process.Handle, 8, out var token)) return new { Error = Marshal.GetLastWin32Error() };
        try
        {
            GetTokenInformation(token, 25, 0, 0, out int length);
            var memory = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenInformation(token, 25, memory, length, out _)) return new { Error = Marshal.GetLastWin32Error() };
                nint sid = Marshal.ReadIntPtr(memory);
                uint rid = (uint)Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)Marshal.ReadByte(GetSidSubAuthorityCount(sid)) - 1));
                return new { Rid = rid, Level = rid >= 0x4000 ? "System" : rid >= 0x3000 ? "High" : rid >= 0x2000 ? "Medium" : "Low" };
            }
            finally { Marshal.FreeHGlobal(memory); }
        }
        finally { CloseHandle(token); }
    }

    public static Dictionary<string, object?> ObserveEnvironment(bool includeDisplay = true)
    {
        using var process = Process.GetCurrentProcess();
        nint input = OpenInputDesktop(0, false, 1); // Read object names only; never switch desktops or alter ACLs.
        int inputError = input == 0 ? Marshal.GetLastWin32Error() : 0;
        string? inputName = input == 0 ? null : DesktopName(input);
        if (input != 0) CloseDesktop(input);
        string currentName = DesktopName(GetThreadDesktop(GetCurrentThreadId()));
        bool cursor = GetCursorPos(out _);
        int cursorError = cursor ? 0 : Marshal.GetLastWin32Error();
        int? connection = null;
        int connectionError = 0;
        if (WTSQuerySessionInformation(0, process.SessionId, 8, out nint info, out _))
        { try { connection = Marshal.ReadInt32(info); } finally { WTSFreeMemory(info); } }
        else connectionError = Marshal.GetLastWin32Error();
        string station = DesktopName(GetProcessWindowStation());
        var observation = new DesktopObservation(connection, connectionError, input != 0, inputError, inputName, currentName, station, cursor, cursorError);
        var failures = DesktopPreflight.Failures(observation);
        return new()
        {
            ["TimestampUtc"] = DateTimeOffset.UtcNow, ["OS"] = RuntimeInformation.OSDescription,
            ["Runtime"] = RuntimeInformation.FrameworkDescription, ["Architecture"] = RuntimeInformation.ProcessArchitecture.ToString(),
            ["ProcessId"] = process.Id, ["SessionId"] = process.SessionId,
            ["User"] = WindowsIdentity.GetCurrent().Name, ["Integrity"] = Integrity(process),
            ["UserInteractive"] = Environment.UserInteractive, ["WtsConnectionState"] = connection,
            ["WtsQueryError"] = connectionError, ["DesktopObservation"] = observation, ["UnmetConditions"] = failures,
            ["WtsStateLegend"] = "0=Active, 1=Connected, 4=Disconnected; null=query unavailable",
            ["RemoteSession"] = GetSystemMetrics(0x1000) != 0,
            ["InputDesktopAccessible"] = input != 0, ["InputDesktopError"] = inputError,
            ["InputDesktop"] = inputName, ["CurrentDesktop"] = currentName,
            ["WindowStation"] = station,
            ["GetCursorPosSucceeded"] = cursor, ["GetCursorPosError"] = cursorError,
            ["NativeInputPreflightReady"] = failures.Length == 0,
            ["DisplayColor"] = includeDisplay ? DisplayColor.Observe() : null,
            ["SystemDpi"] = GetDpiForSystem(), ["SystemScalePercent"] = GetDpiForSystem() / 96.0 * 100,
            ["Screens"] = Screen.AllScreens.Select(x => new { x.DeviceName, x.Primary, x.Bounds, x.WorkingArea }).ToArray(),
            ["DisplayKind"] = "Reported by OS; physical versus virtual hardware not verified",
            ["Theme"] = "NOT_OBSERVED", ["RenderEnvironment"] = "Production WPF renderer; GPU/render tier not independently observed",
            ["Window"] = null, ["Clipboard"] = "Not touched by M0"
        };
    }

    public static object WindowMetrics(nint window)
    {
        if (!GetWindowRect(window, out var outer) || !GetClientRect(window, out var client)) throw new Win32Exception(Marshal.GetLastWin32Error());
        uint dpi = GetDpiForWindow(window);
        return new { Handle = window.ToInt64(), OuterPixels = outer.Rectangle, ClientPixels = client.Rectangle,
            WindowDpi = dpi, WindowScalePercent = dpi / 96.0 * 100,
            ClientDip = new { Width = client.Rectangle.Width * 96.0 / dpi, Height = client.Rectangle.Height * 96.0 / dpi } };
    }

    public static void RequireInputDesktop()
    {
        var environment = ObserveEnvironment();
        DesktopPreflight.Require((DesktopObservation)environment["DesktopObservation"]!);
    }

    public static void RequireForeground(nint window, int pid)
    {
        RequireInputDesktop();
        nint foreground = GetForegroundWindow();
        GetWindowThreadProcessId(foreground, out uint actual);
        if (foreground != window || actual != pid)
            throw new ProbeIssue("BLOCKED", "ENVIRONMENT", $"Foreground lost: expected HWND={window}, PID={pid}; actual HWND={foreground}, PID={actual}. No input sent.");
    }

    public static object InputContext(nint window)
    {
        nint foreground = GetForegroundWindow();
        uint foregroundThread = GetWindowThreadProcessId(foreground, out uint foregroundPid);
        uint targetThread = GetWindowThreadProcessId(window, out uint targetPid);
        object Gui(uint thread)
        {
            var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
            bool ok = GetGUIThreadInfo(thread, ref info);
            int? error = ok ? null : Marshal.GetLastWin32Error();
            return new { Available = ok, Win32Error = error, ActiveHwnd = info.Active.ToInt64(), FocusHwnd = info.Focus.ToInt64(), CaptureHwnd = info.Capture.ToInt64(), info.Flags };
        }
        bool cursorOk = GetCursorPos(out var cursor);
        int? cursorError = cursorOk ? null : Marshal.GetLastWin32Error();
        nint hit = cursorOk ? WindowFromPoint(cursor) : 0;
        GetWindowThreadProcessId(hit, out uint hitPid);
        return new { TimestampUtc = DateTimeOffset.UtcNow, TargetHwnd = window.ToInt64(), TargetPid = targetPid,
            ForegroundHwnd = foreground.ToInt64(), ForegroundPid = foregroundPid,
            ForegroundGui = Gui(foregroundThread), TargetGui = Gui(targetThread),
            Cursor = new { Available = cursorOk, Win32Error = cursorError, cursor.X, cursor.Y, HitHwnd = hit.ToInt64(), HitPid = hitPid },
            LeftButtonDown = (GetAsyncKeyState(1) & 0x8000) != 0, RightButtonDown = (GetAsyncKeyState(2) & 0x8000) != 0,
            ShiftDown = (GetAsyncKeyState(0x10) & 0x8000) != 0, ControlDown = (GetAsyncKeyState(0x11) & 0x8000) != 0, AltDown = (GetAsyncKeyState(0x12) & 0x8000) != 0 };
    }

    public static object Click(nint window, int pid, Rectangle bounds, Action<string, object>? record = null, long? expectedStartTicks = null, Func<Rectangle>? liveBounds = null)
    {
        var identity = WindowFrameCapture.Identity(window, pid);
        if (expectedStartTicks != null && identity.ProcessStartTicks != expectedStartTicks)
            throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "INPUT_PROCESS_REUSED");
        return Click(identity, bounds, record, liveBounds: liveBounds);
    }
    public static object Capture(nint window, int pid, string path)
    {
        RequireForeground(window, pid);
        if (!GetWindowRect(window, out var rect)) throw new Win32Exception(Marshal.GetLastWin32Error());
        Rectangle crop = rect.Rectangle;
        crop.Inflate(-12, -12); // Exclude transparent WPF outer shadows, never desktop surroundings.
        if (crop.Width < 40 || crop.Height < 40 || !SystemInformation.VirtualScreen.Contains(crop))
            throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "Target window crop is outside screen or too small");
        var transparentOverlaps = new List<object>();
        bool verifyEveryPixel = false;
        // Rectangle overlap alone is insufficient for per-pixel-alpha layered windows.
        // Microsoft documents alpha-zero hit-test pass-through; WS_EX_TRANSPARENT is excluded
        // because it can pass input through while still painting visible foreign content.
        for (nint other = GetWindow(window, 3); other != 0; other = GetWindow(other, 3))
        {
            if (!IsWindowVisible(other) || IsIconic(other) || !GetWindowRect(other, out var otherRect)) continue;
            if (DwmGetWindowAttribute(other, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) continue;
            GetWindowThreadProcessId(other, out uint otherPid);
            if (otherPid != pid && crop.IntersectsWith(otherRect.Rectangle))
            {
                long style = GetWindowLongPtr(other, -20).ToInt64();
                if ((style & 0x80000) == 0 || (style & 0x20) != 0)
                    throw new ProbeIssue("BLOCKED", "ENVIRONMENT", $"Foreign window PID={otherPid}, HWND={other}, ExStyle={style} overlaps target crop; transparency not proven, screenshot not saved");
                verifyEveryPixel = true;
                transparentOverlaps.Add(new { Handle = other.ToInt64(), Pid = otherPid, ExStyle = style, Bounds = otherRect.Rectangle });
            }
        }
        long checkedPixels = 0;
        var hitTestTimer = Stopwatch.StartNew();
        if (verifyEveryPixel)
            for (int y = crop.Top; y < crop.Bottom; y++)
            {
                if (hitTestTimer.Elapsed.TotalSeconds > 12) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "Layered-window pixel ownership check exceeded 12 seconds; screenshot not saved");
                for (int x = crop.Left; x < crop.Right; x++)
                {
                    GetWindowThreadProcessId(WindowFromPoint(new() { X = x, Y = y }), out uint hitPid);
                    if (hitPid != pid) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", $"WindowFromPoint at ({x},{y}) hit PID={hitPid}, expected={pid}; this is input hit testing, not composite pixel attribution; desktop screenshot not saved");
                    checkedPixels++;
                }
            }
        using var bitmap = new Bitmap(crop.Width, crop.Height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.CopyFromScreen(crop.Location, System.Drawing.Point.Empty, crop.Size, CopyPixelOperation.SourceCopy);
        RequireForeground(window, pid);
        var colors = new HashSet<int>();
        for (int y = 0; y < bitmap.Height; y += Math.Max(1, bitmap.Height / 100))
            for (int x = 0; x < bitmap.Width; x += Math.Max(1, bitmap.Width / 100)) colors.Add(bitmap.GetPixel(x, y).ToArgb());
        if (colors.Count < 16) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", $"Capture appears blank: only {colors.Count} sampled colors; no visual pass");
        bitmap.Save(path, ImageFormat.Png);
        return new { Path = Path.GetFileName(path), SHA256 = EvidenceBundle.Hash(path), TimestampUtc = DateTimeOffset.UtcNow,
            Mechanism = "Graphics.CopyFromScreen (screen pixels, not offscreen render)", TargetPid = pid,
            CropPixels = crop, DistinctSampledColors = colors.Count, BaselineStatus = "PENDING_APPROVAL",
            TransparentLayeredOverlaps = transparentOverlaps, OwnershipCheckedPixels = checkedPixels,
            OwnershipCheckMs = hitTestTimer.Elapsed.TotalMilliseconds,
            OcclusionMethod = "Conservative Z-order and WindowFromPoint guard; hit testing does not establish composite pixel color ownership or absence of visual occlusion", CaptureKind = "Graphics.CopyFromScreen desktop pixels" };
    }
}
