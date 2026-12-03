namespace SqlXmlAnalyzer.Core.Diagnostics;

/// <summary>Does not take the Logger lock, format exceptions, or invoke a reporter.</summary>
public static class EmergencyLog
{
    private static readonly object FileGate = new();
    private static int _stderrWriting;
    private static readonly AutoResetEvent StderrAvailable = new(false);
    private static Thread? _stderrWorker;
    private static StderrRecord? _pendingStderr;
    public static bool Write(string eventId, Guid? incidentId = null) => WriteTo(eventId, incidentId, null);

    internal static bool WriteTo(string eventId, Guid? incidentId, string? directory)
    {
        var context = LogContext.Current;
        string line = $"[ERROR] {DateTimeOffset.UtcNow:O} SchemaVersion=1 EventId={LogContext.Identifier(eventId)} PID={Environment.ProcessId} Thread={Environment.CurrentManagedThreadId} Module={context.Module} OperationId={context.OperationId:D} IncidentId={incidentId ?? context.IncidentId:D} 日志写入失败；诊断输出降级";
        return PersistAndMirror(line, directory);
    }

    /// <summary>The original record has already been sanitized by Logger; keep its severity and correlation identity.</summary>
    internal static bool WriteRecord(string line, string reason, bool mirror = true) => PersistAndMirror(
        SafeLogText.Bound(line, SafeLogText.MaximumBytes - 256) + " FallbackReason=" + LogContext.Identifier(reason), null, mirror);

    private static bool PersistAndMirror(string line, string? directory, bool mirror = true)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        bool saved = false;
        // A concurrent emergency record gets a short chance to persist instead of being dropped immediately.
        // This lock is independent of Logger and is never held while waiting for stderr.
        if (Monitor.TryEnter(FileGate, 50))
        {
            try
            {
                directory ??= System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SqlXmlAnalyzer", "emergency");
                LogStorage.EnsureNoLinks(directory);
                DiagnosticFileAccess.CreatePrivateDirectory(directory);
                string path = System.IO.Path.Combine(directory, $"emergency-{Environment.ProcessId}.txt");
                LogStorage.EnsureNoLinks(path);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                if (stream.Length < 1024 * 1024)
                {
                    using var writer = new StreamWriter(stream);
                    writer.WriteLine(line);
                    writer.Flush();
                    stream.Flush(true);
                    saved = true;
                }
            }
            catch { /* No recursive logging; false means no persistence was achieved. */ }
            finally { Monitor.Exit(FileGate); }
        }
        if (mirror)
        {
            int remaining = Math.Clamp(50 - (int)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0, 50);
            TryWriteStderr(line, remaining);
        }
        return saved;
    }

    /// <summary>Reuse one worker without queueing behind a stalled stderr. The caller waits at most 50 ms.</summary>
    internal static bool TryWriteStderr(string line, int waitMilliseconds = 50)
    {
        if (Interlocked.CompareExchange(ref _stderrWriting, 1, 0) != 0) return false;
        bool dispatched = false;
        try
        {
            var record = new StderrRecord(Console.Error, line);
            if (_stderrWorker == null)
            {
                var worker = new Thread(WriteStderr) { IsBackground = true, Name = "SqlXmlAnalyzer stderr" };
                // This long-lived worker must not retain the first caller's async operation or reporter state.
                if (ExecutionContext.IsFlowSuppressed()) worker.Start();
                else { using (ExecutionContext.SuppressFlow()) worker.Start(); }
                _stderrWorker = worker;
            }
            Volatile.Write(ref _pendingStderr, record);
            StderrAvailable.Set();
            dispatched = true;
            return record.Completion.Task.Wait(waitMilliseconds) && record.Completion.Task.Result;
        }
        catch
        {
            if (!dispatched) Volatile.Write(ref _stderrWriting, 0);
            return false;
        }
    }

    internal static void FlushStderr()
    {
        try { Volatile.Read(ref _pendingStderr)?.Completion.Task.Wait(50); }
        catch { /* Flushing a degraded sink cannot prevent process shutdown. */ }
    }

    private static void WriteStderr()
    {
        while (true)
        {
            StderrAvailable.WaitOne();
            var record = Volatile.Read(ref _pendingStderr);
            if (record == null) continue;
            bool written = false;
            try { record.Writer.WriteLine(record.Line); written = true; }
            catch { /* Sink failures never recurse into Logger from its output worker. */ }
            finally
            {
                Volatile.Write(ref _pendingStderr, null);
                Volatile.Write(ref _stderrWriting, 0);
                record.Completion.TrySetResult(written);
            }
        }
    }

    private sealed class StderrRecord(TextWriter writer, string line)
    {
        public TextWriter Writer { get; } = writer;
        public string Line { get; } = line;
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
