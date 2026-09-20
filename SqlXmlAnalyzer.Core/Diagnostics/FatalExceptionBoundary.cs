namespace SqlXmlAnalyzer.Core.Diagnostics;

/// <summary>The host supplies command shutdown and termination, never a modal error loop.</summary>
public sealed class FatalExceptionBoundary
{
    private int _entered;
    private readonly IUnexpectedErrorReporter _reporter;
    public FatalExceptionBoundary() : this(UnexpectedErrorReporter.Shared) { }
    internal FatalExceptionBoundary(IUnexpectedErrorReporter reporter) => _reporter = reporter;
    // Root the timer until process exit, including asynchronous WPF Closing/OnExit work.
    private static readonly System.Collections.Concurrent.ConcurrentBag<Timer> Watchdogs = new();
    public void Handle(Exception exception, string operation, Action stopCommands, Action<int> terminate)
    {
        if (Interlocked.Exchange(ref _entered, 1) != 0) return;
        // Last-resort bound, independent of Logger/Reporter/native dump locks.
        // Exit(1) has no fatal native exception and bypasses the external
        // pre-termination capture. FailFast remains observable even when the
        // reporter or command shutdown cannot make further progress.
        Watchdogs.Add(new Timer(_ => Environment.FailFast("SqlXmlAnalyzer fatal shutdown timed out."), null,
            TimeSpan.FromSeconds(35), Timeout.InfiniteTimeSpan));
        try
        {
            try
            {
                CrashCaptureSession.Current?.MarkFatal();
                if (_reporter is not UnexpectedErrorReporter cached || !cached.TryPrepareCachedFatal(exception, operation))
                    CrashCaptureSession.Current?.BeginFatal(exception, operation);
            }
            catch { EmergencyLog.Write("FATAL_PREPARATION_FAILED"); }
            try { stopCommands(); } catch { EmergencyLog.Write("FATAL_COMMAND_SHUTDOWN_FAILED"); }
            ExceptionPolicy.Fatal(exception, operation, _reporter);
        }
        finally { terminate(1); }
    }
}
