using System.IO;
using System.Text.Json;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.CrashProbe;

internal static class ReliabilityFatalProbes
{
    internal static int BlockedStderr(string directory)
    {
        Logger.Initialize(customLogFilePath: Path.Combine(directory, "fatal.log"));
        Console.SetError(new BlockingWriter());
        new FatalExceptionBoundary().Handle(new InvalidOperationException("fatal with blocked stderr"),
            "Probe.BlockedStderr", () => { }, Environment.Exit);
        return 90;
    }

    internal static int StopHang(string directory)
    {
        try { throw new InvalidOperationException("fatal command shutdown stalled"); }
        catch (Exception exception)
        {
            new FatalExceptionBoundary().Handle(exception,
                "Probe.StopHang", () =>
                {
                    File.WriteAllText(Path.Combine(directory, "stop-entered"), "entered");
                    Thread.Sleep(Timeout.Infinite);
                }, Environment.Exit);
        }
        return 91;
    }

    internal static int PromotedFatal(string directory)
    {
        var reporter = new UnexpectedErrorReporter(new WindowsMiniDumpWriter(), Path.Combine(directory, "original-incident"));
        var exception = new InvalidOperationException("original propagated fault");
        using var operation = LogContext.BeginOperation("Probe.Original");
        var initial = reporter.Report(exception, "Probe.Original");
        new FatalExceptionBoundary(reporter).Handle(new AggregateException(exception), "Probe.Fatal", () => { }, _ => { });
        var fatal = reporter.Report(exception, "After.Fatal");
        File.WriteAllText(Path.Combine(directory, "promotion.json"), JsonSerializer.Serialize(new { Initial = initial, Fatal = fatal }));
        return 1;
    }

    private sealed class BlockingWriter : StringWriter
    { public override void WriteLine(string? value) => Thread.Sleep(Timeout.Infinite); }
}
