using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Windows;
using Microsoft.Win32.SafeHandles;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.CrashProbe;

internal static class ReliabilityGapProbes
{
    internal static int ProductionWpfStartup(string directory, bool recovery = false)
    {
        string assemblyPath = File.ReadAllText(Path.Combine(directory, "product-path.txt"));
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            string path = Path.Combine(Path.GetDirectoryName(assemblyPath)!, name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
        var app = (Application)Activator.CreateInstance(assembly.GetType("SqlXmlAnalyzer.App", true)!)!;
        if (recovery)
        {
            app.GetType().GetMethod("InitializeComponent")!.Invoke(app, null);
            // Inspect and close only the test process's own recovery dialog. This
            // exercises the actual production MessageBox and subsequent startup.
            new Thread(() =>
            {
                var timer = Stopwatch.StartNew();
                bool completionRegistered = false;
                while (timer.Elapsed < TimeSpan.FromSeconds(35))
                {
                    if (File.Exists(Path.Combine(directory, "recovery-startup-completed"))) return;
                    EnumWindows((window, _) =>
                    {
                        GetWindowThreadProcessId(window, out uint owner);
                        if (owner != Environment.ProcessId) return true;
                        var title = new System.Text.StringBuilder(256);
                        GetWindowText(window, title, title.Capacity);
                        string? dialog = title.ToString() switch
                        {
                            "上次运行诊断" => "recovery",
                            "规则配置警告" => "configuration-warning",
                            _ => null
                        };
                        if (dialog == null || File.Exists(Path.Combine(directory, dialog + "-dialog.txt"))) return true;
                        var texts = new List<string>();
                        IntPtr okButton = IntPtr.Zero;
                        EnumChildWindows(window, (child, _) =>
                        {
                            var text = new System.Text.StringBuilder(2048);
                            GetWindowText(child, text, text.Capacity); texts.Add(text.ToString());
                            if (text.ToString() is "确定" or "OK" || GetDlgCtrlID(child) == 1) okButton = child;
                            return true;
                        }, IntPtr.Zero);
                        File.WriteAllText(Path.Combine(directory, dialog + "-dialog.txt"), string.Join("\n", texts));
                        if (okButton == IntPtr.Zero) throw new InvalidOperationException("Recovery dialog has no OK button.");
                        // BM_CLICK can be ignored when another application has focus.
                        // Deliver this owned button's actual BN_CLICKED command without
                        // depending on foreground activation or assuming its control ID.
                        int buttonId = GetDlgCtrlID(okButton);
                        File.WriteAllText(Path.Combine(directory, dialog + "-button-id.txt"), buttonId.ToString());
                        if (!PostMessage(window, 0x0111, new IntPtr(buttonId), okButton))
                            throw new Win32Exception(Marshal.GetLastWin32Error());
                        if (!completionRegistered) app.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
                        {
                            var startupTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                            startupTimer.Tick += (_, _) =>
                            {
                                if (app.MainWindow?.IsVisible != true) return;
                                startupTimer.Stop();
                                File.WriteAllText(Path.Combine(directory, "recovery-startup-completed"), "True");
                                app.Shutdown(0);
                            };
                            startupTimer.Start();
                        }));
                        completionRegistered = true;
                        return false;
                    }, IntPtr.Zero);
                    Thread.Sleep(25);
                }
                app.Dispatcher.BeginInvoke(new Action(() => app.Shutdown(22)));
            }) { IsBackground = true }.Start();
            return app.Run();
        }
        app.Startup += (_, _) =>
        {
            File.WriteAllText(Path.Combine(directory, "production-startup-entered"), assembly.ManifestModule.ModuleVersionId.ToString());
            throw new InvalidOperationException("synthetic production App startup initialization failure");
        };
        return app.Run();
    }

    internal static int LowMemory(string directory)
    {
        // Windows enforces a limit on this test process only. The crash helper is
        // already running outside this job; no machine-wide memory exhaustion.
        using var job = CreateJobObject(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        IntPtr reserve = VirtualAlloc(IntPtr.Zero, 16 * 1024 * 1024, 0x3000, 0x04);
        if (reserve == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var process = Process.GetCurrentProcess();
        var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = 0x100 }, ProcessMemory = (nuint)(process.PrivateMemorySize64 + 64L * 1024 * 1024) };
        if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()) || !AssignProcessToJobObject(job, process.Handle))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            AllocateBeyondLimit();
            return 20;
        }
        catch (OutOfMemoryException exception)
        {
            VirtualFree(reserve, 0, 0x8000); reserve = IntPtr.Zero;
            bool emergency = EmergencyLog.Write("REAL_PROCESS_MEMORY_LIMIT");
            File.WriteAllText(Path.Combine(directory, "memory-limit.json"), System.Text.Json.JsonSerializer.Serialize(new
            { LimitBytes = (ulong)limits.ProcessMemory, ActualAllocationFailed = true, EmergencyPersisted = emergency }));
            var report = ExceptionPolicy.Fatal(exception, "Probe.RealMemoryLimit");
            File.WriteAllText(Path.Combine(directory, "memory-report.json"), System.Text.Json.JsonSerializer.Serialize(report));
            return report.DumpCreated && emergency ? 1 : 21;
        }
        finally { if (reserve != IntPtr.Zero) VirtualFree(reserve, 0, 0x8000); }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void AllocateBeyondLimit() => GC.KeepAlive(new byte[1024 * 1024 * 1024]);

    [StructLayout(LayoutKind.Sequential)] private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint allocation, uint protection);
    [DllImport("kernel32.dll")] private static extern bool VirtualFree(IntPtr address, nuint size, uint type);
    private delegate bool WindowCallback(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, WindowCallback callback, IntPtr state);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, System.Text.StringBuilder text, int length);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr window);
}
