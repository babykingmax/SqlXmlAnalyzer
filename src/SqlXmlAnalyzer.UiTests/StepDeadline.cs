using System.Diagnostics;

namespace SqlXmlAnalyzer.UiTests;

public sealed record ActiveStepRecord(string RunId, int WorkerPid, long WorkerStartTicks, long Sequence,
    string StepId, DateTimeOffset StartedUtc, DateTimeOffset DeadlineUtc, string State, DateTimeOffset? CompletedUtc);

// One scope per observable leaf operation. Repeated waits share its immutable end.
public sealed class StepDeadline : IDisposable
{
    private static readonly AsyncLocal<StepDeadline?> Active = new();
    private static long _sequence;
    private readonly EvidenceBundle _evidence;
    private readonly TimeProvider _time;
    private ActiveStepRecord _record;
    private bool _completed;
    private bool _disposed;
    public static StepDeadline? Current => Active.Value;
    public DateTimeOffset DeadlineUtc => _record.DeadlineUtc;

    private StepDeadline(EvidenceBundle evidence, int seconds, string stepId, TimeProvider time)
    {
        _evidence = evidence; _time = time;
        DateTimeOffset now = time.GetUtcNow();
        using var process = Process.GetCurrentProcess();
        _record = new(evidence.Result.RunId, Environment.ProcessId, process.StartTime.ToUniversalTime().Ticks,
            Interlocked.Increment(ref _sequence), stepId, now, RunDeadline.Min(RunDeadline.Current, now.AddSeconds(seconds)), "Active", null);
        Publish();
    }

    public static StepDeadline Begin(EvidenceBundle evidence, int seconds, string stepId, TimeProvider? time = null)
    {
        if (Current != null) throw new InvalidOperationException("Nested leaf step would obscure the active deadline");
        if (seconds is < 1 or > 60 || string.IsNullOrWhiteSpace(stepId)) throw new ArgumentException("Invalid leaf step deadline");
        var scope = new StepDeadline(evidence, seconds, stepId, time ?? TimeProvider.System);
        Active.Value = scope;
        return scope;
    }

    public static void ThrowIfExpired()
    {
        if (Current is { } step) step.Check();
        else if (DateTimeOffset.UtcNow >= RunDeadline.Current)
            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "RUN_TIMEOUT: operation completed outside overall deadline");
    }

    private DateTimeOffset Check()
    {
        DateTimeOffset now = _time.GetUtcNow();
        if (now >= DeadlineUtc)
            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "STEP_TIMEOUT: " + _record.StepId + "; late success rejected");
        return now;
    }

    public void Complete()
    {
        if (_disposed || _completed) throw new InvalidOperationException("Step completion must occur exactly once");
        DateTimeOffset completedUtc = Check();
        _record = _record with { State = "Completed", CompletedUtc = completedUtc };
        _completed = true;
        Publish();
    }

    private void Publish()
    {
        _evidence.Write("active-step.json", _record);
        File.AppendAllText(Path.Combine(_evidence.DirectoryPath, "logs", "step-deadlines.jsonl"),
            System.Text.Json.JsonSerializer.Serialize(_record) + Environment.NewLine);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Active.Value = null;
        if (!_completed)
        {
            _record = _record with { State = "Failed", CompletedUtc = _time.GetUtcNow() };
            Publish();
        }
    }
}

// Supervisor-side validation persists between polls, so a worker cannot renew or
// recycle a sequence to hide a blocked synchronous UIA call.
public sealed class StepWatchdog(string runId, int workerPid, long workerStartTicks, DateTimeOffset overallEnd, int stepSeconds)
{
    private ActiveStepRecord? _last;
    public DateTimeOffset? ActiveDeadlineUtc => _last is { State: "Active" } ? _last.DeadlineUtc : null;
    public void CheckLast(DateTimeOffset now) { if (_last != null) Observe(_last, now); }
    public void Observe(ActiveStepRecord record, DateTimeOffset now)
    {
        if (record.RunId != runId || record.WorkerPid != workerPid || record.WorkerStartTicks != workerStartTicks)
            throw Invalid("STEP_IDENTITY_CHANGED");
        if (record.Sequence < 1 || string.IsNullOrWhiteSpace(record.StepId)
            || record.DeadlineUtc > overallEnd || record.DeadlineUtc > record.StartedUtc.AddSeconds(stepSeconds)
            || record.DeadlineUtc < record.StartedUtc || record.StartedUtc > now.AddSeconds(1)
            || record.State is not ("Active" or "Completed" or "Failed"))
            throw Invalid("STEP_DEADLINE_INVALID");
        if (_last is { } last)
        {
            if (record.Sequence < last.Sequence) throw Invalid("STEP_SEQUENCE_REGRESSED");
            if (record.Sequence == last.Sequence && (record.StepId != last.StepId || record.StartedUtc != last.StartedUtc
                || record.DeadlineUtc != last.DeadlineUtc || last.State != "Active" && record != last))
                throw Invalid("STEP_SEQUENCE_RENEWED_OR_REUSED");
        }
        if (record.State == "Active" && record.CompletedUtc != null
            || record.State != "Active" && (record.CompletedUtc == null || record.CompletedUtc < record.StartedUtc))
            throw Invalid("STEP_COMPLETION_INVALID");
        if (record.State == "Active" && now >= record.DeadlineUtc || record.CompletedUtc >= record.DeadlineUtc)
            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "STEP_TIMEOUT: " + record.StepId + "; immutable leaf deadline elapsed");
        _last = record;
    }
    private static ProbeIssue Invalid(string reason) => new("FAIL", "HARNESS_DEFECT", reason);
}
