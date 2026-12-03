using System.Runtime.CompilerServices;
using System.IO;
using System.Runtime.InteropServices;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.CrashProbe;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 4 && args[0] == "watch-hang-test")
            return ExternalCrashMonitor.Run(int.Parse(args[1]), long.Parse(args[2]), args[3], () =>
            {
                File.WriteAllText(Path.Combine(args[3], "capture-entered"), "entered");
                Thread.Sleep(Timeout.Infinite);
            });
        if (args.Length is not (2 or 3)) return 2;
        string directory = Path.GetFullPath(args[1]);
        Directory.CreateDirectory(directory);
        if (args[0] == "offline-workspace") Logger.Initialize(customLogFilePath: Path.Combine(directory, "application.log"));
        using var session = args.Length == 3 ? CrashCaptureSession.Start(args[2], directory) : null;
        if (args.Length == 3 && session == null) return 4;
        if (session != null) File.WriteAllText(Path.Combine(directory, "session-path.txt"), session.DirectoryPath);
        using var handlers = args.Length == 3 ? new GlobalExceptionHandlers() : null;
        File.WriteAllText(Path.Combine(directory, "probe.ready"), Environment.ProcessId.ToString());
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(Path.Combine(directory, "go")))
        {
            if (DateTime.UtcNow > deadline) return 3;
            Thread.Sleep(20);
        }
        switch (args[0])
        {
            case "offline-workspace": return OfflineWorkspaceProbe.Run(directory);
            case "locked-exception-trace": return ReliabilityMonitorProbes.LockedExceptionTrace(directory, session, () => NativeFault(handled: true));
            case "fatal-blocked-stderr": return ReliabilityFatalProbes.BlockedStderr(directory);
            case "fatal-stop-hang": return ReliabilityFatalProbes.StopHang(directory);
            case "promoted-fatal": return ReliabilityFatalProbes.PromotedFatal(directory);
            case "low-memory": return ReliabilityGapProbes.LowMemory(directory);
            case "production-wpf-startup": return ReliabilityGapProbes.ProductionWpfStartup(directory);
            case "production-wpf-recovery": return ReliabilityGapProbes.ProductionWpfStartup(directory, recovery: true);
            case "managed": new Thread(() => throw new InvalidOperationException("synthetic managed crash")).Start(); Thread.Sleep(10000); break;
            case "failfast": Environment.FailFast("synthetic FailFast crash"); break;
            case "failfast-after-childkill":
                string childDirectory = Path.Combine(directory, "owned-child");
                var childInfo = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
                if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
                    childInfo.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
                foreach (string argument in new[] { "forced", childDirectory }) childInfo.ArgumentList.Add(argument);
                using (var child = System.Diagnostics.Process.Start(childInfo)!)
                {
                    var wait = System.Diagnostics.Stopwatch.StartNew();
                    while (!File.Exists(Path.Combine(childDirectory, "probe.ready")) && wait.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(20);
                    child.Kill(); child.WaitForExit();
                }
                Environment.FailFast("synthetic FailFast after owned child termination");
                break;
            case "stack": Recurse(1); break;
            case "native": NativeFault(); break;
            case "handled-normal":
                NativeFault(handled: true);
                return 0;
            case "handled-then-failfast":
                var handledThread = new Thread(() => NativeFault(handled: true));
                handledThread.Start();
                handledThread.Join();
                File.WriteAllText(Path.Combine(directory, "expected-thread.txt"), GetCurrentThreadId().ToString());
                Environment.FailFast("fatal after a different thread handled native AV");
                break;
            case "fallback-directory":
                Directory.CreateDirectory(Path.Combine(session!.DirectoryPath, "exception.json.partial"));
                var fallback = new UnexpectedErrorReporter(new WindowsMiniDumpWriter(), Path.Combine(directory, "fallback"));
                var report = ExceptionPolicy.Fatal(new InvalidOperationException("synthetic fallback fault"), "Probe.Fallback", fallback);
                File.WriteAllText(Path.Combine(directory, "fallback-result.json"), System.Text.Json.JsonSerializer.Serialize(report));
                return report.DumpCreated ? 1 : 5;
            case "blocked-stderr":
                using (var entered = new ManualResetEventSlim())
                {
                    Console.SetError(new BlockingWriter(entered));
                    new Thread(() => Console.Error.WriteLine("block")) { IsBackground = true }.Start();
                    if (!entered.Wait(TimeSpan.FromSeconds(2))) return 6;
                    var timer = System.Diagnostics.Stopwatch.StartNew();
                    bool persisted = EmergencyLog.Write("PROBE_BLOCKED_STDERR");
                    File.WriteAllText(Path.Combine(directory, "emergency-result.txt"), $"{persisted}:{timer.ElapsedMilliseconds}");
                    // Avoid cleanup logging into the deliberately blocked sink.
                    return persisted && timer.Elapsed < TimeSpan.FromSeconds(2) ? 0 : 7;
                }
            case "normal": return 0;
            case "fatal-io": new Thread(() => throw new IOException("synthetic fatal IO")).Start(); Thread.Sleep(10000); break;
            case "fatal-cancel": new Thread(() => throw new OperationCanceledException("synthetic fatal cancellation")).Start(); Thread.Sleep(10000); break;
            case "cli":
                new FatalExceptionBoundary().Handle(new InvalidOperationException("synthetic CLI failure"), "CLI.Main", () => { }, _ => { });
                return 1;
            case "wpf":
            case "wpf-close-hang":
                var application = new System.Windows.Application();
                if (args[0] == "wpf-close-hang") application.Exit += (_, _) =>
                {
                    File.WriteAllText(Path.Combine(directory, "exit-entered"), "exit");
                    Thread.Sleep(Timeout.Infinite);
                };
                var boundary = new FatalExceptionBoundary();
                application.DispatcherUnhandledException += (_, e) =>
                {
                    e.Handled = true;
                    boundary.Handle(e.Exception, "WPF.DispatcherUnhandledException", () => { }, application.Shutdown);
                };
                application.Dispatcher.BeginInvoke(new Action(() => throw new InvalidOperationException("synthetic WPF failure")));
                return application.Run();
            case "forced": Thread.Sleep(30000); return 0;
            default: return 2;
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    private static int Recurse(int value) => value + Recurse(value + 1);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Fault();
    private static void NativeFault(bool handled = false)
    {
        // Isolated native instruction fault, not a manually constructed managed exception.
        byte[] instructions = [0x48, 0x31, 0xc0, 0x48, 0x89, 0x00, 0xc3]; // xor rax,rax; mov [rax],rax; ret
        IntPtr memory = VirtualAlloc(IntPtr.Zero, (nuint)instructions.Length, 0x3000, 0x40);
        if (memory == IntPtr.Zero) throw new InvalidOperationException("Cannot allocate native fault probe.");
        Marshal.Copy(instructions, 0, memory, instructions.Length);
        VectoredHandler handler = pointers =>
        {
            IntPtr record = Marshal.ReadIntPtr(pointers);
            if (unchecked((uint)Marshal.ReadInt32(record)) != 0xc0000005 || Marshal.ReadIntPtr(record, 16) != memory + 3) return 0;
            IntPtr context = Marshal.ReadIntPtr(pointers, IntPtr.Size);
            Marshal.WriteInt64(context, 248, (memory + 6).ToInt64()); // Skip only the probe's failing mov; execute ret.
            return -1;
        };
        IntPtr registration = handled ? AddVectoredExceptionHandler(1, handler) : IntPtr.Zero;
        if (handled && registration == IntPtr.Zero) throw new InvalidOperationException("Cannot install probe handler.");
        try { Marshal.GetDelegateForFunctionPointer<Fault>(memory)(); }
        finally { if (registration != IntPtr.Zero) RemoveVectoredExceptionHandler(registration); GC.KeepAlive(handler); VirtualFree(memory, 0, 0x8000); }
    }
    private sealed class BlockingWriter(ManualResetEventSlim entered) : StringWriter
    { public override void WriteLine(string? value) { entered.Set(); Thread.Sleep(Timeout.Infinite); } }
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate int VectoredHandler(IntPtr pointers);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern IntPtr AddVectoredExceptionHandler(uint first, VectoredHandler handler);
    [DllImport("kernel32.dll")] private static extern uint RemoveVectoredExceptionHandler(IntPtr handler);
    [DllImport("kernel32.dll")] private static extern bool VirtualFree(IntPtr address, nuint size, uint freeType);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr VirtualAlloc(IntPtr address, nuint length, uint allocation, uint protection);
}
