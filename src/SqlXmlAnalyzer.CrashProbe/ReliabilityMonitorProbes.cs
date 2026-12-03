using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.CrashProbe;

internal static class ReliabilityMonitorProbes
{
    public static int LockedExceptionTrace(string directory, CrashCaptureSession? session, Action recoverNativeFault)
    {
        if (session == null) return 4;

        // Keep reads available but deny the helper's append for the entire fault sequence.
        // The first-chance exception must remain recoverable even if its trace cannot be written.
        using var traceLock = new FileStream(Path.Combine(session.DirectoryPath, "exception-events.txt"),
            FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
        int handled = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try { ThrowHandledException(); }
            catch (InvalidOperationException) { handled++; }
        }
        recoverNativeFault();

        // Give an incorrectly detached helper time to exit before recording the result.
        Thread.Sleep(250);
        File.WriteAllText(Path.Combine(directory, "monitor-trace-result.json"), JsonSerializer.Serialize(new
        {
            HandledExceptions = handled,
            NativeExceptionHandled = true,
            HelperAvailable = session.IsAvailable,
            DebuggerAttached = IsDebuggerPresent(),
            IncidentId = session.IncidentId,
            ExpectedThreadId = GetCurrentThreadId()
        }));
        Environment.FailFast("synthetic fatal crash after recoverable exception trace failure");
        return 9;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowHandledException() => throw new InvalidOperationException("synthetic recoverable trace fault");

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsDebuggerPresent();

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
