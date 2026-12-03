using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.UiTests;

public static class HarnessLog
{
    public const string Configuration =
#if DEBUG
        "Debug";
#else
        "Release";
#endif
    private static string _context = "Harness";
    private static readonly ConditionalWeakTable<Exception, Reported> Reports = new();
    private sealed class Reported { public int Level; }

    public static bool Enabled(LogLevel level) => level is LogLevel.Error or LogLevel.Critical
        || Configuration == "Debug" && level is LogLevel.Debug or LogLevel.Warning;

    public static void Initialize(string directory, string role, string runId, string caseId)
    {
        Environment.SetEnvironmentVariable("SQLXMLANALYZER_DATA_ROOT", Path.Combine(directory, "harness-state", role));
        _context = $"RunId={runId}; CaseId={caseId}; Role={role}; Configuration={Configuration}";
        Logger.Initialize(customLogFilePath: Path.Combine(directory, "logs", "harness-" + role + ".log"));
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception error) ErrorOnce(error, "HARNESS_UNHANDLED", fatal: true);
            Logger.Flush();
        };
    }

    public static void Event(LogLevel level, string id, string state)
    {
        if (Enabled(level)) Logger.Event(level, id, _context + "; " + state);
    }

    public static void ErrorOnce(Exception error, string phase, bool fatal = false)
    {
        var report = Reports.GetValue(error, _ => new());
        int level = fatal ? 2 : 1;
        lock (report)
        {
            if (report.Level >= level) return;
            report.Level = level;
        }
        // Exception text/SQL/XML stays in private evidence, never runtime log messages.
        Event(fatal ? LogLevel.Critical : LogLevel.Error, phase, "ExceptionType=" + error.GetType().FullName);
    }

    public static bool Operational(Exception error) => error is ProbeIssue or IOException or InvalidDataException or UnauthorizedAccessException or JsonException
        or TimeoutException or Win32Exception or COMException or ArgumentException
        || error.GetType().Namespace == "FlaUI.Core.Exceptions";

    public static void Terminate(Exception error, string directory, string phase)
    {
        ErrorOnce(error, phase, fatal: true);
        try { EvidenceBundle.AtomicJson(Path.Combine(directory, "fatal.json"), new { Phase = phase, Configuration,
            ProcessId = Environment.ProcessId, TimestampUtc = DateTimeOffset.UtcNow, Exception = error.ToString() }); }
        catch { EmergencyLog.Write("HARNESS_FATAL_METADATA_FAILED"); }
        Logger.Flush();
        // External CrashHost observes a real last-chance event; no cooperative snapshot
        // or second in-process dump writer races the attached worker monitor.
        Environment.FailFast("AutoQA executor fatal boundary: " + phase, error);
    }
}

public sealed record HarnessDumpResult(string Status, string? Reason, string? Path, string? SHA256);

public static class HarnessDumpValidation
{
    public static void Handshake(string json, int processId, long startTicks, int helperId, Guid coreModuleId)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("Protocol").GetInt32() != 1 || root.GetProperty("ProcessId").GetInt32() != processId
            || root.GetProperty("StartTicks").GetInt64() != startTicks || root.GetProperty("HelperProcessId").GetInt32() != helperId
            || root.GetProperty("CoreModuleId").GetGuid() != coreModuleId)
            throw new InvalidDataException("CRASH_HANDSHAKE_IDENTITY");
    }

    public static string FailureKind(Exception error) => error switch
    {
        UnauthorizedAccessException => "AccessDenied",
        Win32Exception native when native.NativeErrorCode == 5 => "AccessDenied",
        IOException io when (io.HResult & 0xffff) is 39 or 112 => "DiskFull",
        Win32Exception native when native.NativeErrorCode is 39 or 112 => "DiskFull",
        TimeoutException => "TimedOut",
        _ => error.GetType().Name
    };

    // The frozen Core validates before publishing. Independently reject truncated or
    // context-free files here before treating helper metadata as successful evidence.
    public static void Dump(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 32 || reader.ReadUInt32() != 0x504d444d || (reader.ReadUInt32() & 0xffff) != 0xa793)
            throw new InvalidDataException("DUMP_HEADER");
        uint count = reader.ReadUInt32(), directory = reader.ReadUInt32();
        if (count == 0 || directory < 32 || (ulong)directory + (ulong)count * 12 > (ulong)stream.Length)
            throw new InvalidDataException("DUMP_DIRECTORY");
        var types = new HashSet<uint>();
        for (uint i = 0; i < count; i++)
        {
            stream.Position = directory + i * 12L;
            uint type = reader.ReadUInt32(), size = reader.ReadUInt32(), offset = reader.ReadUInt32();
            if ((ulong)offset + size > (ulong)stream.Length) throw new InvalidDataException("DUMP_TRUNCATED");
            if (size > 0) types.Add(type);
        }
        if (!types.Contains(6) || !types.Contains(3) || !types.Contains(4)) throw new InvalidDataException("DUMP_CONTEXT_MISSING");
    }

    public static HarnessDumpResult Collect(string directory, int processId, DateTimeOffset deadline, bool timedOut)
    {
        if (timedOut) return new("TimedOut", "Run deadline expired; no late capture accepted", null, null);
        string metadata = Path.Combine(directory, "capture.json"), dump = Path.Combine(directory, "process.dmp");
        if (!File.Exists(metadata)) return new("NotRequested", "No crash capture completed", null, null);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metadata));
            var root = doc.RootElement;
            string status = root.GetProperty("DumpStatus").GetString()!;
            if (status != "Captured") return new(status, root.TryGetProperty("Failure", out var failure) ? failure.ToString() : null, null, null);
            if (root.GetProperty("ProcessId").GetInt32() != processId
                || root.GetProperty("IncidentId").GetGuid().ToString("N") != Path.GetFileName(directory)
                || root.GetProperty("CompletedUtc").GetDateTimeOffset() > deadline)
                throw new InvalidDataException("DUMP_IDENTITY_OR_DEADLINE");
            Dump(dump);
            return new("Captured", null, dump, EvidenceBundle.Hash(dump));
        }
        catch (Exception error) when (HarnessLog.Operational(error) || error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { return new("Failed", FailureKind(error), null, null); }
    }
}

// Started by the supervisor, outside the worker's KillOnClose job. The helper is
// the unchanged frozen CrashHost, not a new dump implementation.
public sealed class HarnessCrashMonitor : IDisposable
{
    private readonly Process _target;
    private readonly Process _helper;
    private readonly DateTimeOffset _deadline;
    private readonly Task<string> _stdout, _stderr;
    private bool _stopped;
    public string DirectoryPath { get; }
    public int HelperId => _helper.Id;

    private HarnessCrashMonitor(Process target, Process helper, string directory, DateTimeOffset deadline)
    {
        _target = target; _helper = helper; DirectoryPath = directory; _deadline = deadline;
        _stdout = helper.StandardOutput.ReadToEndAsync(); _stderr = helper.StandardError.ReadToEndAsync();
    }

    public static HarnessCrashMonitor Start(Process target, string helperPath, string root, DateTimeOffset deadline)
    {
        string directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        DiagnosticFileAccess.CreatePrivateDirectory(directory);
        long ticks = target.StartTime.ToUniversalTime().Ticks;
        EvidenceBundle.AtomicJson(Path.Combine(directory, "run.json"), new { Owner = "SqlXmlAnalyzer.AutoQA", Protocol = 1,
            IncidentId = Guid.ParseExact(Path.GetFileName(directory), "N"), ProcessId = target.Id, StartTicks = ticks,
            ExecutorConfiguration = HarnessLog.Configuration, StartedUtc = DateTimeOffset.UtcNow });
        var start = new ProcessStartInfo(helperPath) { UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in new[] { "watch-v1", target.Id.ToString(), ticks.ToString(), directory }) start.ArgumentList.Add(arg);
        var helper = Process.Start(start) ?? throw new IOException("CRASH_HELPER_START");
        var monitor = new HarnessCrashMonitor(target, helper, directory, deadline);
        try
        {
            DateTimeOffset handshakeDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
            string ready = Path.Combine(directory, "ready.json");
            while (!File.Exists(ready))
            {
                if (helper.HasExited) throw new IOException("CRASH_HELPER_EXITED");
                if (DateTimeOffset.UtcNow >= deadline || DateTimeOffset.UtcNow >= handshakeDeadline) throw new TimeoutException("CRASH_HANDSHAKE_TIMEOUT");
                Thread.Sleep(20);
            }
            HarnessDumpValidation.Handshake(File.ReadAllText(ready), target.Id, ticks, helper.Id,
                typeof(CrashCaptureSession).Assembly.ManifestModule.ModuleVersionId);
            return monitor;
        }
        catch
        {
            // The gated worker has not launched the app. Ending only that worker
            // makes it safe to reap a stuck/rejected debugger without leaving patches.
            if (!target.HasExited) { target.Kill(); target.WaitForExit(3000); }
            monitor.Dispose();
            throw;
        }
    }

    public bool IsAvailable => !_helper.HasExited;
    public HarnessDumpResult Complete(bool timedOut)
    {
        Dispose();
        return HarnessDumpValidation.Collect(DirectoryPath, _target.Id, _deadline, timedOut);
    }
    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        try
        {
            if (!_helper.HasExited)
            {
                File.WriteAllText(Path.Combine(DirectoryPath, "stop"), "supervisor cleanup");
                int wait = Math.Clamp((int)(_deadline - DateTimeOffset.UtcNow).TotalMilliseconds, 0, 3000);
                if (!_helper.WaitForExit(wait))
                {
                    if (!_target.HasExited) throw new IOException("CRASH_HELPER_STILL_ATTACHED");
                    _helper.Kill();
                    if (!_helper.WaitForExit(3000)) throw new IOException("CRASH_HELPER_CLEANUP_TIMEOUT");
                }
            }
            File.WriteAllText(Path.Combine(DirectoryPath, "helper.stdout.txt"), _stdout.GetAwaiter().GetResult());
            File.WriteAllText(Path.Combine(DirectoryPath, "helper.stderr.txt"), _stderr.GetAwaiter().GetResult());
            EvidenceBundle.AtomicJson(Path.Combine(DirectoryPath, "helper-completion.json"), new { HelperId,
                ExitCode = _helper.ExitCode, Exited = true, TargetExited = _target.HasExited, TimestampUtc = DateTimeOffset.UtcNow });
        }
        finally { _helper.Dispose(); }
    }
}
