using System.Diagnostics;
using System.Text.Json;

namespace SqlXmlAnalyzer.Core.Diagnostics;

/// <summary>Owns only the helper it starts. Missing or incompatible helpers are visible failures.</summary>
public sealed class CrashCaptureSession : IDisposable
{
    public static CrashCaptureSession? Current { get; private set; }
    private readonly Process _helper;
    private readonly FileStream _lease;
    private bool _disposed;
    private bool _fatalRequested;
    public string DirectoryPath { get; }
    public Guid IncidentId { get; }
    public bool IsAvailable => !_disposed && !_helper.HasExited;
    internal void MarkFatal() => _fatalRequested = true;

    internal void LinkFatalIncident(Guid? incidentId)
    {
        MarkFatal();
        if (incidentId != null && incidentId != IncidentId)
            ExternalCrashMonitor.AtomicJson(Path.Combine(DirectoryPath, "linked-incident.json"), new { IncidentId = incidentId });
    }

    internal void BeginFatal(Exception exception, string operation)
    {
        MarkFatal();
        // Save the original failure and notify the helper before invoking any
        // application shutdown callback, which may never return. This path
        // deliberately does not depend on Logger or the reporter cache.
        ExternalCrashMonitor.AtomicJson(Path.Combine(DirectoryPath, "exception.json"), new
        {
            SchemaVersion = 1, IncidentId, OperationId = LogContext.Current.OperationId,
            TimestampUtc = DateTimeOffset.UtcNow, ProcessId = Environment.ProcessId,
            ManagedThreadId = Environment.CurrentManagedThreadId,
            Operation = LogContext.Identifier(operation), Exception = ExceptionPolicy.Details(exception),
            Terminating = true, Phase = "FatalBoundary", DumpStatus = "Pending",
            CaptureMode = "ExternalWindowsDebugger"
        });
        using var request = new FileStream(Path.Combine(DirectoryPath, "snapshot.request"), FileMode.Create, FileAccess.Write, FileShare.Read);
        request.Flush(true);
    }

    private CrashCaptureSession(Process helper, FileStream lease, string directory, Guid incidentId)
    { _helper = helper; _lease = lease; DirectoryPath = directory; IncidentId = incidentId; }

    public static CrashCaptureSession? Start(string? helperPath = null, string? root = null)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) { EmergencyLog.Write("CRASH_PLATFORM_UNSUPPORTED"); return null; }
        if (Current != null) return Current;
        Process? helper = null;
        FileStream? lease = null;
        string? directory = null;
        try
        {
            root ??= Path.Combine(Configuration.ApplicationDataPaths.Root, "dumps");
            IncidentRetention.Prune(root);
            helperPath ??= Path.Combine(AppContext.BaseDirectory, "CrashHost", "SqlXmlAnalyzer.CrashHost.exe");
            if (!File.Exists(helperPath)) throw new FileNotFoundException("Crash helper is missing.");
            Guid incident = Guid.NewGuid();
            directory = Path.Combine(root, incident.ToString("N"));
            LogStorage.EnsureNoLinks(directory);
            DiagnosticFileAccess.CreatePrivateDirectory(directory);
            lease = new FileStream(Path.Combine(directory, "active.lease"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
            using var process = Process.GetCurrentProcess();
            long ticks = process.StartTime.ToUniversalTime().Ticks;
            ExternalCrashMonitor.AtomicJson(Path.Combine(directory, "run.json"), new { Owner = "SqlXmlAnalyzer", Protocol = 1,
                IncidentId = incident, ProcessId = Environment.ProcessId, StartTicks = ticks, StartedUtc = DateTimeOffset.UtcNow });
            var info = new ProcessStartInfo(Path.GetFullPath(helperPath)) { UseShellExecute = false, CreateNoWindow = true };
            foreach (string value in new[] { "watch-v1", Environment.ProcessId.ToString(), ticks.ToString(), directory }) info.ArgumentList.Add(value);
            helper = Process.Start(info) ?? throw new IOException("Could not start crash helper.");
            var wait = Stopwatch.StartNew();
            string ready = Path.Combine(directory, "ready.json");
            while (!File.Exists(ready))
            {
                if (helper.HasExited || wait.Elapsed > TimeSpan.FromSeconds(5)) throw new IOException("Crash helper handshake failed.");
                Thread.Sleep(20);
            }
            using var metadata = JsonDocument.Parse(File.ReadAllText(ready));
            if (metadata.RootElement.GetProperty("Protocol").GetInt32() != 1 ||
                metadata.RootElement.GetProperty("ProcessId").GetInt32() != Environment.ProcessId ||
                metadata.RootElement.GetProperty("StartTicks").GetInt64() != ticks ||
                metadata.RootElement.GetProperty("CoreModuleId").GetGuid() != typeof(CrashCaptureSession).Assembly.ManifestModule.ModuleVersionId)
                throw new IOException("Crash helper identity or build version mismatch.");
            return Current = new(helper, lease, directory, incident);
        }
        catch (Exception exception)
        {
            EmergencyLog.Write("CRASH_HELPER_UNAVAILABLE");
            Logger.Event(LogLevel.Error, "CRASH_HELPER_UNAVAILABLE", "进程外崩溃捕获不可用。", exception);
            if (helper != null)
            {
                // Even a rejected handshake may belong to an attached debugger. Ask it to
                // restore its instrumentation; forcibly killing it can harm the target.
                try
                {
                    if (!helper.HasExited && directory != null)
                    {
                        File.WriteAllText(Path.Combine(directory, "stop"), "handshake rejected");
                        if (!helper.WaitForExit(3000)) EmergencyLog.Write("CRASH_HELPER_SHUTDOWN_TIMEOUT");
                    }
                }
                catch { EmergencyLog.Write("CRASH_HELPER_SHUTDOWN_FAILED"); }
                helper.Dispose();
            }
            lease?.Dispose();
            return null;
        }
    }

    public string Capture()
    {
        if (!IsAvailable) throw new IOException("External crash helper is not running.");
        string path = Path.Combine(DirectoryPath, "process.dmp");
        if (File.Exists(path)) { MinidumpValidator.Validate(path); return path; }
        string request = Path.Combine(DirectoryPath, "snapshot.request");
        using (var file = new FileStream(request, FileMode.Create, FileAccess.Write, FileShare.Read)) file.Flush(true);
        string metadata = Path.Combine(DirectoryPath, "capture.json");
        var wait = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(DirectoryPath, "snapshot.done")))
        {
            if (_helper.HasExited) throw new IOException("External crash helper exited before capture completed.");
            if (wait.Elapsed > TimeSpan.FromSeconds(31))
            {
                File.WriteAllText(Path.Combine(DirectoryPath, "snapshot.cancel"), "timed out");
                throw new TimeoutException("External capture timed out.");
            }
            Thread.Sleep(20);
        }
        using var result = JsonDocument.Parse(File.ReadAllText(metadata));
        if (result.RootElement.GetProperty("DumpStatus").GetString() != "Captured") throw new IOException("External capture did not produce a completed dump.");
        MinidumpValidator.Validate(path);
        return path;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            File.WriteAllText(Path.Combine(DirectoryPath, "stop"), "normal shutdown");
            // Do not force-kill a debugger with an installed breakpoint; it must restore it.
            if (!_helper.WaitForExit(3000)) EmergencyLog.Write("CRASH_HELPER_SHUTDOWN_TIMEOUT", IncidentId);
            else if (!_fatalRequested && !File.Exists(Path.Combine(DirectoryPath, "exception.json")) && !File.Exists(Path.Combine(DirectoryPath, "capture.json")))
                ExternalCrashMonitor.AtomicJson(Path.Combine(DirectoryPath, "completed.json"), new { CompletedUtc = DateTimeOffset.UtcNow });
        }
        catch { EmergencyLog.Write("CRASH_SESSION_CLOSE_FAILED", IncidentId); }
        finally
        {
            _lease.Dispose();
            _helper.Dispose();
            if (ReferenceEquals(Current, this)) Current = null;
            IncidentRetention.PruneAfterCompletion(DirectoryPath);
        }
    }
}
