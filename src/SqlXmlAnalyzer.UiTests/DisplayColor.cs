using System.Runtime.InteropServices;
namespace SqlXmlAnalyzer.UiTests;

public sealed record ColorQuery(string QueryState, string ColorState, int Win32Error, object[] Targets);
public static class DisplayColor
{
    [StructLayout(LayoutKind.Sequential)] private struct Luid { public uint Low; public int High; }
    // DISPLAYCONFIG_PATH_INFO: source (20), target (48), flags (4).
    [StructLayout(LayoutKind.Explicit, Size = 72)] private struct DisplayPath
    { [FieldOffset(20)] public Luid TargetAdapter; [FieldOffset(28)] public uint TargetId; }
    [StructLayout(LayoutKind.Sequential)] private struct AdvancedColor
    { public uint Type, Size; public Luid Adapter; public uint Id, Flags, Encoding, BitsPerChannel; }
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint paths, [Out] DisplayPath[] pathInfo, ref uint modes, nint modeInfo, nint topology);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref AdvancedColor color);

    public static ColorQuery Classify(int error, bool[]? advancedColorEnabled, object[]? targets = null) => error != 0
        ? new(error == 5 ? "ACCESS_DENIED" : "UNAVAILABLE", "UNKNOWN", error, targets ?? [])
        : advancedColorEnabled == null || advancedColorEnabled.Length == 0
            ? new("SUCCESS", "UNKNOWN", 0, targets ?? [])
            : new("SUCCESS", advancedColorEnabled.Any(x => x) ? "ADVANCED_COLOR_ENABLED; SDR_NOT_CONFIRMED" : "SDR", 0, targets ?? []);

    public static ColorQuery Observe()
    {
        int error = GetDisplayConfigBufferSizes(2, out uint count, out uint modes);
        if (error != 0) return Classify(error, null);
        if (count is 0 or > 256 || modes is 0 or > 4096) return Classify(0, null);
        var paths = new DisplayPath[count];
        nint buffer = Marshal.AllocHGlobal(checked((int)modes * 64)); // DISPLAYCONFIG_MODE_INFO union size from Windows SDK.
        try
        {
            error = QueryDisplayConfig(2, ref count, paths, ref modes, buffer, 0);
            if (error != 0) return Classify(error, null); // Display changes are reported; no unbounded topology retry.
            var enabled = new List<bool>(); var targets = new List<object>();
            foreach (var path in paths.Take((int)count))
            {
                var color = new AdvancedColor { Type = 9, Size = (uint)Marshal.SizeOf<AdvancedColor>(), Adapter = path.TargetAdapter, Id = path.TargetId };
                error = DisplayConfigGetDeviceInfo(ref color);
                targets.Add(new { AdapterLow = path.TargetAdapter.Low, AdapterHigh = path.TargetAdapter.High, path.TargetId,
                    Win32Error = error, Flags = error == 0 ? (uint?)color.Flags : null, BitsPerChannel = error == 0 ? (uint?)color.BitsPerChannel : null });
                if (error != 0) return Classify(error, null, targets.ToArray());
                enabled.Add((color.Flags & 2) != 0);
            }
            return Classify(0, enabled.ToArray(), targets.ToArray());
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
