using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SqlXmlAnalyzer.UiTests;

public sealed record CaptureIdentity(int ProcessId, long ProcessStartTicks, long Hwnd);
public sealed record CaptureObservation(string Stage, string Outcome, double ElapsedMs, DateTimeOffset TimestampUtc,
    string? ExceptionType = null, int? HResult = null, string? CancellationReason = null, double? PhaseDurationMs = null);
public sealed record CapturedWindow(CaptureIdentity Identity, long FrameQpcTicks, long OperationQpcTicks,
    int ContentWidth, int ContentHeight, int DiscardedStaleFrames, int Resizes, string Path, string SHA256,
    string CaptureKind = WindowFrameCapture.Kind, string VisualReview = "NEEDS_REVIEW",
    string Limitation = "HWND compositor frame; does not establish desktop visibility, HDR fidelity or UX acceptance");

// The replaceable boundary is the OS/GPU frame source, not the capture policy.
public interface IWindowFrameSource : IDisposable
{
    Size PoolSize { get; }
    IWindowFrame? Next();
    void Resize(Size size);
}
public interface IWindowFrame : IDisposable
{
    long Timestamp { get; }
    Size ContentSize { get; }
    Task SaveAsync(string path, CancellationToken token, Action<string> stage);
}

public static class RunDeadline
{
    public static DateTimeOffset Current { get; set; } = DateTimeOffset.MaxValue;
    public static DateTimeOffset Within(TimeSpan limit) => Min(Min(Current, StepDeadline.Current?.DeadlineUtc ?? DateTimeOffset.MaxValue), DateTimeOffset.UtcNow.Add(limit));
    public static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
}

public static class CapturePipeline
{
    public static async Task<CapturedWindow> CaptureAsync(
        Func<CancellationToken, Action<string>, Task<IWindowFrameSource>> create,
        Func<CaptureIdentity> observeIdentity, CaptureIdentity expected, string path, long operationTicks,
        DateTimeOffset deadline, Action<CaptureObservation> record)
    {
        var watch = Stopwatch.StartNew();
        string phase = "Identity";
        double? phaseStart = null;
        string temporary = path + ".partial-" + Guid.NewGuid().ToString("N");
        var localEnd = DateTimeOffset.UtcNow.AddSeconds(12);
        var end = RunDeadline.Min(deadline, localEnd);
        using var timeout = new CancellationTokenSource();
        var remaining = end - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) timeout.Cancel(); else timeout.CancelAfter(remaining);
        var token = timeout.Token;
        void Stage(string value)
        {
            token.ThrowIfCancellationRequested();
            EndStage();
            phase = value;
            phaseStart = watch.Elapsed.TotalMilliseconds;
            record(new(phase, "START", watch.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow));
        }
        void EndStage()
        {
            if (phaseStart is not double start) return;
            record(new(phase, "END", watch.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow, PhaseDurationMs: watch.Elapsed.TotalMilliseconds - start));
            phaseStart = null;
        }
        void Identity()
        {
            if (observeIdentity() != expected) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "CAPTURE_IDENTITY_CHANGED");
        }
        try
        {
            Stage("Identity"); Identity();
            using var source = await create(token, Stage).ConfigureAwait(false);
            int stale = 0, resizes = 0;
            Stage("WaitFrame");
            while (true)
            {
                token.ThrowIfCancellationRequested(); Identity();
                using var frame = source.Next();
                if (frame == null) { await Task.Delay(20, token).ConfigureAwait(false); continue; }
                Stage("FrameReceived");
                if (!WindowFrameCapture.IsFresh(frame.Timestamp, operationTicks))
                { stale++; Stage("DiscardStaleFrame"); Stage("WaitFrame"); continue; }
                var size = frame.ContentSize;
                if (size.Width <= 0 || size.Height <= 0)
                    throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "CAPTURE_EMPTY_CONTENT");
                if (size != source.PoolSize)
                {
                    // No checked-out buffer may survive a pool recreation.
                    frame.Dispose(); Stage("ResizePool"); source.Resize(size); resizes++;
                    Stage("WaitFrame"); continue;
                }
                await frame.SaveAsync(temporary, token, Stage).ConfigureAwait(false);
                Stage("ValidatePng");
                using (var bitmap = new Bitmap(temporary))
                    if (bitmap.Size != size) throw new InvalidDataException("CAPTURE_PNG_DIMENSIONS");
                Identity(); Stage("Publish");
                string hash = EvidenceBundle.Hash(temporary);
                token.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: false);
                var result = new CapturedWindow(expected, frame.Timestamp, operationTicks, size.Width, size.Height,
                    stale, resizes, System.IO.Path.GetFileName(path), hash);
                EndStage();
                record(new("Published", "PASS", watch.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow));
                return result;
            }
        }
        catch (Exception error)
        {
            string? canceled = error is OperationCanceledException ? deadline <= localEnd ? "RunDeadline" : "Capture12Seconds" : null;
            record(new(phase, "ERROR", watch.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow, error.GetType().FullName, error.HResult, canceled,
                phaseStart is double start ? watch.Elapsed.TotalMilliseconds - start : null));
            if (error is ProbeIssue) throw;
            if (error is OperationCanceledException)
                throw new ProbeIssue("BLOCKED", "UNCONFIRMED", $"CAPTURE_TIMEOUT Stage={phase}; Deadline={canceled}");
            if (error is UnauthorizedAccessException)
                throw new ProbeIssue("BLOCKED", "ENVIRONMENT", $"CAPTURE_ACCESS_DENIED Stage={phase}; HRESULT=0x{error.HResult:X8}");
            string? environmentKind = error.HResult switch
            {
                unchecked((int)0x887A0005) => "DeviceRemoved", unchecked((int)0x887A0006) => "DeviceHung",
                unchecked((int)0x887A0007) => "DeviceReset", unchecked((int)0x80070005) => "AccessDenied",
                unchecked((int)0x80070070) or unchecked((int)0x80070027) => "DiskFull", _ => null
            };
            if (environmentKind != null)
                throw new ProbeIssue("BLOCKED", "ENVIRONMENT", $"CAPTURE_{environmentKind} Stage={phase}; HRESULT=0x{error.HResult:X8}");
            if (error is IOException or COMException or ArgumentException)
                throw new ProbeIssue("FAIL", error is InvalidDataException ? "HARNESS_DEFECT" : "UNCONFIRMED",
                    $"CAPTURE_ERROR Stage={phase}; Kind={HarnessDumpValidation.FailureKind(error)}; HRESULT=0x{error.HResult:X8}");
            throw; // Unknown errors must reach the harness fatal boundary.
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { HarnessLog.ErrorOnce(error, "CAPTURE_PARTIAL_CLEANUP"); }
        }
    }
}
