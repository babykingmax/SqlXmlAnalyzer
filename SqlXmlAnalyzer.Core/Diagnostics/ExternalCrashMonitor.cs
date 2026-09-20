using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SqlXmlAnalyzer.Core.Diagnostics;

/// <summary>Windows x64 debugger loop hosted outside the failing process. No WER registry changes.</summary>
public static class ExternalCrashMonitor
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, (IntPtr Address, byte Instruction)> Breakpoints = new();
    public static int Run(int processId, long startTicks, string directory) => Run(processId, startTicks, directory, null);

    internal static int Run(int processId, long startTicks, string directory, Action? beforeNativeCapture)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException();
        using var target = Process.GetProcessById(processId);
        if (target.StartTime.ToUniversalTime().Ticks != startTicks) throw new InvalidOperationException("Target identity changed.");
        directory = Path.GetFullPath(directory);
        LogStorage.EnsureNoLinks(directory);
        DiagnosticFileAccess.CreatePrivateDirectory(directory);
        using var captureLease = new FileStream(Path.Combine(directory, "active.lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        if (!DebugActiveProcess((uint)processId)) throw new Win32Exception(Marshal.GetLastWin32Error());
        IntPtr terminationBreakpoint = IntPtr.Zero;
        byte originalInstruction = 0;
        bool initialBreakpointHandled = false;
        uint rearmThread = 0;
        bool exceptionTraceEnabled = true;
        try
        {
            // A hard-killed debugger cannot restore software breakpoints. Fail closed in
            // that case instead of leaving the target running with patched instructions.
            // Controlled shutdown always restores instrumentation and explicitly detaches.
            if (!DebugSetProcessKillOnExit(true)) throw new Win32Exception(Marshal.GetLastWin32Error());
            AtomicJson(Path.Combine(directory, "ready.json"), new { Protocol = 1, ProcessId = processId, StartTicks = startTicks,
                HelperProcessId = Environment.ProcessId, CoreModuleId = typeof(ExternalCrashMonitor).Assembly.ManifestModule.ModuleVersionId });
            while (true)
            {
                if (!WaitForDebugEventEx(out var debugEvent, 100))
                {
                    if (target.HasExited) return 0;
                    if (File.Exists(Path.Combine(directory, "stop"))) return 0;
                    if (File.Exists(Path.Combine(directory, "snapshot.request")) && !File.Exists(Path.Combine(directory, "snapshot.cancel")))
                    {
                        Capture(target, directory, null, beforeNativeCapture);
                        File.Move(Path.Combine(directory, "snapshot.request"), Path.Combine(directory, "snapshot.done"), true);
                    }
                    continue;
                }
                uint disposition = 0x00010002; // DBG_CONTINUE
                try
                {
                    if (debugEvent.Code == 1)
                    {
                        disposition = 0x80010001; // DBG_EXCEPTION_NOT_HANDLED: preserve application handlers.
                        AppendExceptionTrace(directory, debugEvent, ref exceptionTraceEnabled);
                        if (debugEvent.ExceptionCode == 0x80000004 && debugEvent.ThreadId == rearmThread && rearmThread != 0)
                        {
                            WriteInstruction(target.Handle, terminationBreakpoint, 0xcc);
                            Breakpoints[target.Id] = (terminationBreakpoint, originalInstruction);
                            rearmThread = 0;
                            disposition = 0x00010002;
                        }
                        else if (debugEvent.ExceptionCode == 0x80000003 && debugEvent.FirstChance != 0)
                        {
                            if (!initialBreakpointHandled)
                            {
                                initialBreakpointHandled = true;
                                disposition = 0x00010002;
                                var remote = target.Modules.Cast<ProcessModule>().Single(m => string.Equals(m.ModuleName, "ntdll.dll", StringComparison.OrdinalIgnoreCase));
                                IntPtr local = GetModuleHandle("ntdll.dll");
                                terminationBreakpoint = remote.BaseAddress + checked((int)(GetProcAddress(local, "NtTerminateProcess").ToInt64() - local.ToInt64()));
                                var bytes = new byte[1];
                                if (!ReadProcessMemory(target.Handle, terminationBreakpoint, bytes, 1, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
                                originalInstruction = bytes[0];
                                WriteInstruction(target.Handle, terminationBreakpoint, 0xcc);
                                Breakpoints[target.Id] = (terminationBreakpoint, originalInstruction);
                            }
                            else if (debugEvent.ExceptionAddress == terminationBreakpoint)
                            {
                                disposition = 0x00010002;
                                WriteInstruction(target.Handle, terminationBreakpoint, originalInstruction);
                                Breakpoints.TryRemove(target.Id, out _);
                                IntPtr allocation = Marshal.AllocHGlobal(1248);
                                IntPtr context = new((allocation.ToInt64() + 15) & ~15L);
                                IntPtr thread = OpenThread(0x0058, false, debugEvent.ThreadId);
                                try
                                {
                                    Marshal.Copy(new byte[1232], 0, context, 1232);
                                    Marshal.WriteInt32(context, 48, 0x0010003f);
                                    if (!GetThreadContext(thread, context)) throw new Win32Exception(Marshal.GetLastWin32Error());
                                    long handle = Marshal.ReadInt64(context, 128);
                                    uint exitCode = unchecked((uint)Marshal.ReadInt64(context, 136));
                                    Marshal.WriteInt64(context, 248, terminationBreakpoint.ToInt64()); // RIP resumes original instruction.
                                    bool terminating = handle == -1 && (exitCode & 0x80000000) != 0;
                                    if (!terminating)
                                    {
                                        // Killing a different process must not disable future crash capture.
                                        Marshal.WriteInt32(context, 68, Marshal.ReadInt32(context, 68) | 0x100);
                                        rearmThread = debugEvent.ThreadId;
                                    }
                                    if (!SetThreadContext(thread, context)) throw new Win32Exception(Marshal.GetLastWin32Error());
                                    if (terminating)
                                    {
                                        debugEvent.TerminationExitCode = exitCode;
                                        debugEvent.FirstChance = 0; // Explicit nonzero self-termination, not a handled first chance.
                                        Capture(target, directory, debugEvent, beforeNativeCapture);
                                    }
                                }
                                finally { CloseHandle(thread); Marshal.FreeHGlobal(allocation); }
                                if (rearmThread == 0) terminationBreakpoint = IntPtr.Zero;
                            }
                        }
                        // First chance is not proof of a crash: the target's handler still runs.
                        // Capture the current last-chance event, or the explicit self-termination
                        // breakpoint above. Never promote an earlier, possibly handled exception.
                        else if (debugEvent.FirstChance == 0)
                        {
                            Capture(target, directory, debugEvent, beforeNativeCapture);
                        }
                    }
                    // Windows closes CREATE_PROCESS/CREATE_THREAD process and thread
                    // handles on continued exit events. Only image handles belong to us.
                    else if ((debugEvent.Code == 3 || debugEvent.Code == 6) && debugEvent.FileHandle != IntPtr.Zero)
                        CloseHandle(debugEvent.FileHandle);
                }
                finally
                {
                    if (!ContinueDebugEvent(debugEvent.ProcessId, debugEvent.ThreadId, disposition))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                if (debugEvent.Code == 5) return 0;
                if (File.Exists(Path.Combine(directory, "stop"))) return 0;
            }
        }
        finally
        {
            if (terminationBreakpoint != IntPtr.Zero && !target.HasExited)
            {
                try { WriteInstruction(target.Handle, terminationBreakpoint, originalInstruction); } catch { }
            }
            Breakpoints.TryRemove(target.Id, out _);
            DebugActiveProcessStop((uint)processId);
            captureLease.Dispose();
            IncidentRetention.PruneAfterCompletion(directory);
        }
    }

    private static void AppendExceptionTrace(string directory, DebugEvent debugEvent, ref bool enabled)
    {
        if (!enabled) return;
        try
        {
            string path = Path.Combine(directory, "exception-events.txt");
            if (!File.Exists(path) || new FileInfo(path).Length < 65536)
                File.AppendAllText(path, $"{debugEvent.ExceptionCode:x8} firstChance={debugEvent.FirstChance}\n");
        }
        catch
        {
            // This optional trace must never change exception disposition or detach the
            // debugger. Disable it for this session so a failed sink cannot flood stderr
            // or repeatedly interrupt subsequent first-chance and fatal events.
            enabled = false;
            try { EmergencyLog.Write("CRASH_EXCEPTION_TRACE_UNAVAILABLE", IncidentIdentity(directory)); }
            catch { /* Diagnostic degradation must not prevent ContinueDebugEvent. */ }
        }
    }

    private static void WriteInstruction(IntPtr process, IntPtr address, byte instruction)
    {
        if (!VirtualProtectEx(process, address, 1, 0x40, out uint protection)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            if (!WriteProcessMemory(process, address, [instruction], 1, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            FlushInstructionCache(process, address, 1);
        }
        finally { VirtualProtectEx(process, address, 1, protection, out _); }
    }

    private static void Capture(Process target, string directory, DebugEvent? fault, Action? beforeNativeCapture)
    {
        // One incident directory belongs to one monitored process. A cooperative request and
        // the final second-chance event describe the same fatal incident, not two accidents.
        string finalPath = Path.Combine(directory, "process.dmp");
        if (File.Exists(finalPath)) return;
        string path = finalPath;
        string partial = path + ".partial";
        Guid incidentId = IncidentIdentity(directory);
        string status = "Failed";
        string? failure = null;
        var started = DateTimeOffset.UtcNow;
        // A watchdog exists outside DbgHelp's calling thread. Its fail-closed exit also
        // ends the unstable target and cannot publish a late .partial.
        using var watchdog = new Timer(_ =>
        {
            try
            {
                if (Breakpoints.TryRemove(target.Id, out var breakpoint) && !target.HasExited)
                    WriteInstruction(target.Handle, breakpoint.Address, breakpoint.Instruction);
                AtomicJson(Path.Combine(directory, "capture.json"), new { SchemaVersion = 1, IncidentId = incidentId, DumpStatus = "TimedOut" });
            }
            catch { }
            finally { Environment.Exit(124); }
        }, null, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan);
        IntPtr contextAllocation = IntPtr.Zero, record = IntPtr.Zero, pointers = IntPtr.Zero, info = IntPtr.Zero;
        try
        {
            if (fault is { } debugEvent)
            {
                contextAllocation = Marshal.AllocHGlobal(1248);
                IntPtr context = new((contextAllocation.ToInt64() + 15) & ~15L);
                Marshal.Copy(new byte[1232], 0, context, 1232);
                Marshal.WriteInt32(context, 48, 0x0010003f); // AMD64 CONTEXT_ALL
                IntPtr thread = OpenThread(0x0048, false, debugEvent.ThreadId);
                if (thread == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                try { if (!GetThreadContext(thread, context)) throw new Win32Exception(Marshal.GetLastWin32Error()); }
                finally { CloseHandle(thread); }
                IntPtr eventMemory = Marshal.AllocHGlobal(176);
                var bytes = new byte[152];
                try { Marshal.StructureToPtr(debugEvent, eventMemory, false); Marshal.Copy(eventMemory + 16, bytes, 0, bytes.Length); }
                finally { Marshal.FreeHGlobal(eventMemory); }
                record = Marshal.AllocHGlobal(152);
                Marshal.Copy(bytes, 0, record, bytes.Length);
                Marshal.WriteIntPtr(record, 8, IntPtr.Zero); // No foreign chained-record pointer.
                pointers = Marshal.AllocHGlobal(16);
                Marshal.WriteIntPtr(pointers, record);
                Marshal.WriteIntPtr(pointers, 8, context);
                info = Marshal.AllocHGlobal(Marshal.SizeOf<ExceptionInformation>());
                Marshal.StructureToPtr(new ExceptionInformation { ThreadId = debugEvent.ThreadId, Pointers = pointers }, info, false);
            }
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                beforeNativeCapture?.Invoke();
                if (!MiniDumpWriteDump(target.Handle, (uint)target.Id, stream.SafeFileHandle,
                    0x00001000 | 0x00000020, info, IntPtr.Zero, IntPtr.Zero)) throw new Win32Exception(Marshal.GetLastWin32Error());
                stream.Flush(true);
            }
            MinidumpValidator.Validate(partial);
            if (fault == null && File.Exists(Path.Combine(directory, "snapshot.cancel"))) throw new TimeoutException("Snapshot request was canceled.");
            if (new FileInfo(partial).Length > 500L * 1024 * 1024) throw new IOException("Dump exceeds the incident storage budget.");
            File.Move(partial, path);
            status = "Captured";
        }
        catch (Exception exception)
        {
            if (exception is TimeoutException) status = "TimedOut";
            failure = exception is Win32Exception native ? $"Win32:{native.NativeErrorCode}:{native.Message}" : exception.GetType().Name;
        }
        finally
        {
            foreach (IntPtr pointer in new[] { info, pointers, record, contextAllocation })
                if (pointer != IntPtr.Zero) Marshal.FreeHGlobal(pointer);
            AtomicJson(Path.Combine(directory, "capture.json"), new { SchemaVersion = 1, IncidentId = incidentId,
                ProcessId = target.Id, StartedUtc = started, CompletedUtc = DateTimeOffset.UtcNow,
                FaultThreadId = fault?.ThreadId, ExceptionCode = fault?.ExceptionCode,
                CaptureMode = fault?.TerminationExitCode > 0 ? "ExternalPreTerminationBreakpoint" : "ExternalWindowsDebugger",
                TerminationExitCode = fault?.TerminationExitCode, DumpStatus = status, Failure = failure });
        }
    }

    internal static Guid IncidentIdentity(string directory) => Guid.TryParseExact(Path.GetFileName(directory), "N", out var id) ? id : Guid.NewGuid();
    internal static void AtomicJson(string path, object value)
    {
        string temporary = path + ".partial";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, new JsonSerializerOptions { WriteIndented = true });
            stream.Flush(true);
        }
        File.Move(temporary, path, true);
    }

    [StructLayout(LayoutKind.Explicit, Size = 176)]
    private struct DebugEvent
    {
        [FieldOffset(0)] public uint Code;
        [FieldOffset(4)] public uint ProcessId;
        [FieldOffset(8)] public uint ThreadId;
        [FieldOffset(16)] public uint ExceptionCode;
        [FieldOffset(16)] public IntPtr FileHandle;
        [FieldOffset(20)] public uint ExceptionFlags;
        [FieldOffset(24)] public IntPtr ExceptionRecord;
        [FieldOffset(32)] public IntPtr ExceptionAddress;
        [FieldOffset(40)] public uint NumberParameters;
        [FieldOffset(48)] public ulong Information0;
        [FieldOffset(56)] public ulong Information1;
        [FieldOffset(64)] public ulong Information2;
        [FieldOffset(168)] public uint FirstChance;
        // Private bookkeeping in native structure padding; never used as an exception code.
        [FieldOffset(172)] public uint TerminationExitCode;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ExceptionInformation { public uint ThreadId; public IntPtr Pointers; public int ClientPointers; }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DebugActiveProcess(uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DebugActiveProcessStop(uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DebugSetProcessKillOnExit(bool kill);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WaitForDebugEventEx(out DebugEvent debugEvent, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ContinueDebugEvent(uint processId, uint threadId, uint status);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetThreadContext(IntPtr thread, IntPtr context);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetThreadContext(IntPtr thread, IntPtr context);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, nuint size, out nuint read);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, nuint size, out nuint written);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool VirtualProtectEx(IntPtr process, IntPtr address, nuint size, uint protection, out uint previous);
    [DllImport("kernel32.dll")] private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, nuint size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("Dbghelp.dll", SetLastError = true)] private static extern bool MiniDumpWriteDump(IntPtr process, uint processId, SafeFileHandle file,
        uint dumpType, IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);
}
