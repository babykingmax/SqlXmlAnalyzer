using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SqlXmlAnalyzer.Core.Diagnostics;

public sealed record UnexpectedErrorReport(string? DumpPath, string? MetadataPath, string? Failure)
{
    public Guid? IncidentId { get; init; }
    public Guid? OperationId { get; init; }
    public Guid? PreviousIncidentId { get; init; }
    public string DumpStatus { get; init; } = DumpPath == null ? "Failed" : "Captured";
    public bool DumpCreated => DumpPath != null;
    public string Summary => DumpCreated ? $"DUMP：{DumpPath}；异常记录：{MetadataPath ?? "未生成"}" + (Failure == null ? "" : $"；{Failure}")
        : $"DUMP 生成失败：{Failure}；异常记录：{MetadataPath ?? "未生成"}";
}

public interface IUnexpectedErrorReporter
{
    UnexpectedErrorReport Report(Exception exception, string operation);
}

public interface ICrashDumpWriter
{
    void Write(string path);
}

/// <summary>Captures unexpected failures once per exception instance without hiding the original failure.</summary>
public sealed class UnexpectedErrorReporter : IUnexpectedErrorReporter
{
    public static IUnexpectedErrorReporter Shared { get; } = new UnexpectedErrorReporter(new WindowsMiniDumpWriter());
    private readonly ICrashDumpWriter _writer;
    private readonly string[] _directories;
    private readonly ConditionalWeakTable<Exception, CachedReport> _reports = new();
    private static readonly AsyncLocal<bool> Reporting = new();
    internal static readonly AsyncLocal<bool> Terminating = new();

    public UnexpectedErrorReporter(ICrashDumpWriter writer, string? directory = null)
    {
        _writer = writer;
        _directories = directory != null ? new[] { Path.GetFullPath(directory) } : new[]
        {
            Path.Combine(Configuration.ApplicationDataPaths.Root, "dumps"),
            Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer", "dumps")
        };
    }

    internal UnexpectedErrorReporter(ICrashDumpWriter writer, IReadOnlyList<string> directories)
    {
        _writer = writer;
        _directories = directories.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (_directories.Length == 0) throw new ArgumentException("At least one diagnostic directory is required.", nameof(directories));
    }

    public UnexpectedErrorReport Report(Exception exception, string operation)
    {
        ArgumentNullException.ThrowIfNull(exception);
        // A later fatal boundary must invalidate normal-session completion even
        // when the original exception already has a cached diagnostic snapshot.
        if (Terminating.Value) CrashCaptureSession.Current?.MarkFatal();
        if (Reporting.Value)
        {
            EmergencyLog.Write("DIAGNOSTIC_REENTRANCY");
            return new(null, null, "Diagnostic reentrancy suppressed.") { DumpStatus = "Suppressed" };
        }
        Exception root = exception;
        while (root.InnerException != null && (root is not AggregateException aggregate || aggregate.InnerExceptions.Count == 1)) root = root.InnerException;
        var entry = _reports.GetValue(root, _ => new CachedReport(() => Capture(exception, operation)));
        lock (entry)
        {
            bool previouslyReported = entry.Initial.IsValueCreated;
            var report = entry.Latest ?? entry.Initial.Value;
            if (!Terminating.Value) return report;
            if (!previouslyReported) return report;
            using var lease = AcquireSnapshotLease(report);
            if (lease == null) return entry.Latest = Capture(exception, operation, report.IncidentId);
            return entry.Latest = PromoteToFatal(report, operation);
        }
    }

    internal bool TryPrepareCachedFatal(Exception exception, string operation)
    {
        while (exception.InnerException != null && (exception is not AggregateException aggregate || aggregate.InnerExceptions.Count == 1))
            exception = exception.InnerException;
        if (Reporting.Value || !_reports.TryGetValue(exception, out var entry) || !entry.Initial.IsValueCreated || !Monitor.TryEnter(entry)) return false;
        try
        {
            var report = entry.Latest ?? entry.Initial.Value;
            using var lease = AcquireSnapshotLease(report);
            if (lease == null) return false;
            entry.Latest = PromoteToFatal(report, operation);
            CrashCaptureSession.Current?.LinkFatalIncident(report.IncidentId);
            return true;
        }
        finally { Monitor.Exit(entry); }
    }

    private sealed class CachedReport(Func<UnexpectedErrorReport> capture)
    {
        public Lazy<UnexpectedErrorReport> Initial { get; } = new(capture, LazyThreadSafetyMode.ExecutionAndPublication);
        public UnexpectedErrorReport? Latest { get; set; }
    }

    private static FileStream? AcquireSnapshotLease(UnexpectedErrorReport report)
    {
        FileStream? lease = null;
        try
        {
            if (report.DumpPath == null || report.MetadataPath == null) return null;
            LogStorage.EnsureNoLinks(report.MetadataPath);
            lease = new FileStream(Path.Combine(Path.GetDirectoryName(report.MetadataPath)!, "active.lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            if (!File.Exists(report.MetadataPath)) { lease.Dispose(); return null; }
            MinidumpValidator.Validate(report.DumpPath);
            return lease;
        }
        catch (Exception) { lease?.Dispose(); return null; }
    }

    private static UnexpectedErrorReport PromoteToFatal(UnexpectedErrorReport report, string operation)
    {
        if (report.MetadataPath == null) return report;
        using var context = LogContext.Push(incidentId: report.IncidentId);
        try
        {
            LogStorage.EnsureNoLinks(report.MetadataPath);
            string directory = Path.GetDirectoryName(report.MetadataPath)!;
            // The caller holds the snapshot lease throughout validation and
            // promotion, so retention cannot delete it between these steps.
            var metadata = JsonNode.Parse(File.ReadAllText(report.MetadataPath))!.AsObject();
            if (metadata["Terminating"]?.GetValue<bool>() == true) return report;
            // Remove the success marker first: a failed metadata rewrite must
            // never make recovery classify the fatal propagation as normal.
            File.Delete(Path.Combine(directory, "completed.json"));
            metadata["Terminating"] = true;
            metadata["FatalOperation"] = LogContext.Identifier(operation);
            metadata["FatalUtc"] = DateTimeOffset.UtcNow;
            ExternalCrashMonitor.AtomicJson(report.MetadataPath, metadata);
            Logger.Event(LogLevel.Critical, "INCIDENT_ESCALATED", "已记录的事故升级为进程终止；保留原始转储和异常上下文。");
            return report;
        }
        catch (Exception error)
        {
            EmergencyLog.Write("INCIDENT_ESCALATION_FAILED", report.IncidentId);
            return report with { Failure = string.Join("; ", new[] { report.Failure, "Fatal metadata update failed: " + SafeLogText.ExceptionSummary(error) }.Where(s => s != null)) };
        }
    }

    private UnexpectedErrorReport Capture(Exception exception, string operation, Guid? previousIncidentId = null)
    {
        Reporting.Value = true;
        try
        {
            var external = Terminating.Value ? CrashCaptureSession.Current : null;
            external?.MarkFatal();
            Guid id = external?.IncidentId ?? Guid.NewGuid();
            Guid? operationId = LogContext.Current.OperationId;
            using var context = LogContext.Push(incidentId: id);
            Logger.Event(Terminating.Value ? LogLevel.Critical : LogLevel.Error, "UNEXPECTED_ERROR", $"未知异常：{LogContext.Identifier(operation)}", exception);
            var errors = new List<string>();
            string? savedMetadata = null;
            var started = System.Diagnostics.Stopwatch.StartNew();
            string? externalRoot = external == null ? null : Path.GetDirectoryName(external.DirectoryPath);
            var destinations = externalRoot == null ? _directories : new[] { externalRoot }.Concat(_directories).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in destinations)
            {
                bool useExternal = external != null && string.Equals(directory, externalRoot, StringComparison.OrdinalIgnoreCase);
                string? dump = null;
                string? completedDirectory = null;
                try
                {
                    if (!useExternal) IncidentRetention.Prune(directory);
                    string incident = useExternal ? external!.DirectoryPath : Path.Combine(directory, id.ToString("N"));
                    completedDirectory = incident;
                    LogStorage.EnsureNoLinks(incident);
                    DiagnosticFileAccess.CreatePrivateDirectory(incident);
                    using var incidentLease = !useExternal ? new FileStream(Path.Combine(incident, "active.lease"), FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite) : null;
                    if (!useExternal) ExternalCrashMonitor.AtomicJson(Path.Combine(incident, "run.json"), new
                    { Owner = "SqlXmlAnalyzer", Protocol = 1, IncidentId = id, ProcessId = Environment.ProcessId });
                    string path = Path.Combine(incident, "process.dmp");
                    // Preserve the managed stack before native capture can fail or time out.
                    string metadata = Path.Combine(incident, "exception.json");
                    void SaveMetadata(string status, string? error) => ExternalCrashMonitor.AtomicJson(metadata, new
                    {
                        SchemaVersion = 1, IncidentId = id, PreviousIncidentId = previousIncidentId, OperationId = operationId, TimestampUtc = DateTime.UtcNow,
                        ProcessId = Environment.ProcessId, ManagedThreadId = Environment.CurrentManagedThreadId,
                        NativeThreadId = OperatingSystem.IsWindows() ? GetCurrentThreadId() : (uint?)null,
                        Version = typeof(UnexpectedErrorReporter).Assembly.GetName().Version?.ToString(),
                        Configuration = Logger.IsDebugMode ? "Debug" : "Release", Terminating = Terminating.Value,
                        Operation = LogContext.Identifier(operation), Exception = ExceptionPolicy.Details(exception), RequestedDumpPath = path,
                        CaptureMode = useExternal ? "ExternalWindowsDebugger" : "InProcessFallback", DumpStatus = status, Failure = error,
                        DumpKind = "Windows minidump with thread information; managed exception stack is in this sidecar"
                    });
                    SaveMetadata("Pending", null);
                    savedMetadata = metadata;
                    try
                    {
                        if (useExternal) path = external!.Capture();
                        else
                        {
                            var remaining = TimeSpan.FromSeconds(30) - started.Elapsed;
                            if (remaining <= TimeSpan.Zero) throw new TimeoutException("Incident capture budget exhausted.");
                            var writer = _writer is WindowsMiniDumpWriter ? new WindowsMiniDumpWriter(remaining) : _writer;
                            writer.Write(path);
                        }
                        MinidumpValidator.Validate(path);
                    }
                    catch (Exception captureError)
                    {
                        SaveMetadata(captureError is TimeoutException ? "TimedOut" : "Failed", ExceptionPolicy.Message(captureError));
                        throw;
                    }
                    dump = path;
                    SaveMetadata("Captured", null);
                    if (!useExternal && !Terminating.Value) ExternalCrashMonitor.AtomicJson(Path.Combine(incident, "completed.json"), new { CompletedUtc = DateTimeOffset.UtcNow });
                    return Complete(new(dump, metadata, errors.Count == 0 ? null : string.Join("; ", errors)) { IncidentId = id, OperationId = operationId, PreviousIncidentId = previousIncidentId });
                }
                catch (Exception captureError)
                {
                    // Diagnostics must never replace the application's original failure.
                    errors.Add($"{captureError.GetType().Name}: {ExceptionPolicy.Message(captureError)}");
                    if (dump != null)
                        return Complete(new(dump, savedMetadata, errors[^1]) { IncidentId = id, OperationId = operationId, PreviousIncidentId = previousIncidentId });
                    if (captureError is TimeoutException || started.Elapsed >= TimeSpan.FromSeconds(30))
                        return Complete(new(null, savedMetadata, errors[^1]) { IncidentId = id, OperationId = operationId, PreviousIncidentId = previousIncidentId, DumpStatus = "TimedOut" });
                }
                finally
                {
                    // The using declaration above releases the capture lease
                    // before this final accounting, including failed captures.
                    if (!useExternal && completedDirectory != null) IncidentRetention.PruneAfterCompletion(completedDirectory);
                }
            }
            return Complete(new(null, savedMetadata, string.Join("; ", errors)) { IncidentId = id, OperationId = operationId, PreviousIncidentId = previousIncidentId });
        }
        finally { Reporting.Value = false; }
    }

    private static UnexpectedErrorReport Complete(UnexpectedErrorReport report)
    {
        Logger.Event(report.Failure != null ? LogLevel.Error : Terminating.Value ? LogLevel.Critical : LogLevel.Debug,
            "DIAGNOSTIC_CAPTURE", $"IncidentId={report.IncidentId:D} DumpStatus={report.DumpStatus}");
        Logger.Flush();
        return report;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
