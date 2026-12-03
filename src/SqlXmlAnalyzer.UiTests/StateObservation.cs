using System.Diagnostics;

namespace SqlXmlAnalyzer.UiTests;

public sealed record StateSample(DateTimeOffset TimestampUtc, double ElapsedMs, string Expected,
    string? Actual, string Status, string? ExceptionType = null, int? HResult = null, string? Error = null);

public static class StateObservation
{
    // The delegate must locate and read the live element each time. No input belongs in this loop.
    public static string WaitFor(Func<string> readCurrent, string expected, TimeSpan timeout,
        Action<StateSample> record, int pollMilliseconds = 100)
    {
        var clock = Stopwatch.StartNew();
        DateTimeOffset deadline = RunDeadline.Within(timeout);
        string? last = null;
        double lastRecorded = -500;
        int recorded = 0;
        while (true)
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                record(new(DateTimeOffset.UtcNow, clock.Elapsed.TotalMilliseconds, expected, last, "TIMEOUT"));
                throw new ProbeIssue("FAIL", "UNCONFIRMED", $"TIMEOUT: Theme toggle state transition; expected={expected}; actual={last}; elapsedMs={clock.Elapsed.TotalMilliseconds:F0}");
            }
            string actual;
            try { actual = readCurrent(); }
            catch (Exception exception)
            {
                record(new(DateTimeOffset.UtcNow, clock.Elapsed.TotalMilliseconds, expected, last,
                    "READ_ERROR", exception.GetType().FullName, exception.HResult, exception.Message));
                throw; // Preserve the actual UIA/provider error instead of turning it into a timeout.
            }
            double elapsed = clock.Elapsed.TotalMilliseconds;
            bool expired = DateTimeOffset.UtcNow >= deadline;
            bool success = !expired && actual == expected;
            if (success || expired || (recorded < 40 && (actual != last || elapsed - lastRecorded >= 500)))
            {
                record(new(DateTimeOffset.UtcNow, elapsed, expected, actual, success ? "MATCH" : expired ? "TIMEOUT" : "WAITING"));
                recorded++; lastRecorded = elapsed;
            }
            last = actual;
            if (success) return actual;
            if (expired) throw new ProbeIssue("FAIL", "UNCONFIRMED", $"TIMEOUT: Theme toggle state transition; expected={expected}; actual={actual}; elapsedMs={elapsed:F0}");
            Thread.Sleep(Math.Min(pollMilliseconds, Math.Max(1, (int)(deadline - DateTimeOffset.UtcNow).TotalMilliseconds)));
        }
    }
}

public sealed record CaptureDeadline(string RunId, string Operation, DateTimeOffset StartedUtc, DateTimeOffset DeadlineUtc)
{
    public bool IsExpired(DateTimeOffset now) => now >= DeadlineUtc;
}
