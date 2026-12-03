using System.Text.Json;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

[CollectionDefinition("Runtime boundary process globals", DisableParallelization = true)]
public sealed class RuntimeBoundaryCollection;

[Collection("Runtime boundary process globals")]
public sealed class RuntimeBoundaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AutoQA-runtime-boundaries", Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _start = new(2026, 9, 23, 0, 0, 0, TimeSpan.Zero);
    private readonly DateTimeOffset _originalDeadline = RunDeadline.Current;
    public RuntimeBoundaryTests() => Directory.CreateDirectory(_root);
    private EvidenceBundle Evidence() => new(Path.Combine(_root, "output"), new() { RunId = "output", Mode = "ReviewOnly" });

    [Fact]
    public void StepDoesNotRenewItsDeadlineAcrossWaitsAndRejectsLateSuccess()
    {
        var time = new TestTime(_start);
        RunDeadline.Current = _start.AddSeconds(90);
        using var step = StepDeadline.Begin(Evidence(), 15, "Import", time);
        Assert.Equal(_start.AddSeconds(15), StepDeadline.Current!.DeadlineUtc);
        time.Now = _start.AddSeconds(14);
        Assert.Equal(_start.AddSeconds(15), step.DeadlineUtc);
        time.Now = _start.AddSeconds(16);
        Assert.Throws<ProbeIssue>(() => step.Complete());
    }

    [Fact]
    public void OverallLimitWinsAndNestedLeafCannotExtendStep()
    {
        var time = new TestTime(_start);
        RunDeadline.Current = _start.AddSeconds(8);
        var evidence = Evidence();
        using var step = StepDeadline.Begin(evidence, 15, "Import", time);
        Assert.Equal(_start.AddSeconds(8), step.DeadlineUtc);
        Assert.Throws<InvalidOperationException>(() => StepDeadline.Begin(evidence, 15, "Nested", time));
    }

    [Fact]
    public void CaptureBudgetInheritsActiveStepAndDisposeClosesObservation()
    {
        RunDeadline.Current = DateTimeOffset.UtcNow.AddSeconds(90);
        var evidence = Evidence();
        DateTimeOffset end;
        using (var step = StepDeadline.Begin(evidence, 1, "Capture"))
        {
            end = step.DeadlineUtc;
            Assert.Equal(end, RunDeadline.Within(TimeSpan.FromSeconds(12)));
            step.Complete();
        }
        Assert.Null(StepDeadline.Current);
        var record = JsonSerializer.Deserialize<ActiveStepRecord>(File.ReadAllText(Path.Combine(evidence.DirectoryPath, "active-step.json")), EvidenceBundle.Json)!;
        Assert.Equal("Completed", record.State);
        Assert.Equal(end, record.DeadlineUtc);
    }

    [Fact]
    public void SupervisorReadHandleDoesNotBlockWorkersAtomicObservationReplacement()
    {
        string file = Path.Combine(_root, "active-step.json");
        EvidenceBundle.AtomicJson(file, new { Sequence = 1 });
        using var oldObservation = SupervisorObservationFile.Open(file);
        EvidenceBundle.AtomicJson(file, new { Sequence = 2 });
        using var old = JsonDocument.Parse(oldObservation);
        Assert.Equal(1, old.RootElement.GetProperty("Sequence").GetInt32());
        using var current = SupervisorObservationFile.Read<JsonDocument>(file)!;
        Assert.Equal(2, current.RootElement.GetProperty("Sequence").GetInt32());
    }

    [Fact]
    public void SupervisorCanReadWhileAnotherCompatibleHandleHasWriteAccess()
    {
        string file = Path.Combine(_root, "active-step.json");
        EvidenceBundle.AtomicJson(file, new { Sequence = 3 });
        using var writer = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        using var current = SupervisorObservationFile.Read<JsonDocument>(file)!;
        Assert.Equal(3, current.RootElement.GetProperty("Sequence").GetInt32());
    }

    [Fact]
    public async Task ConcurrentPublicationReturnsCompleteSnapshotsOrRetainsPreviousDeadline()
    {
        string file = Path.Combine(_root, "concurrent.json");
        EvidenceBundle.AtomicJson(file, new { Sequence = 0, Detail = "snapshot-0" });
        var watchdog = new StepWatchdog("run", 10, 100, _start.AddSeconds(90), 15);
        watchdog.Observe(new("run", 10, 100, 1, "Import", _start, _start.AddSeconds(15), "Active", null), _start);
        using var begin = new ManualResetEventSlim();
        var publisher = Task.Run(() =>
        {
            begin.Wait();
            for (int sequence = 1; sequence <= 100; sequence++)
                EvidenceBundle.AtomicJson(file, new { Sequence = sequence, Detail = "snapshot-" + sequence });
        });
        begin.Set();
        try
        {
            for (int read = 0; read < 100; read++)
                try
                {
                    using var snapshot = SupervisorObservationFile.Read<JsonDocument>(file)!;
                    int sequence = snapshot.RootElement.GetProperty("Sequence").GetInt32();
                    Assert.InRange(sequence, 0, 100);
                    Assert.Equal("snapshot-" + sequence, snapshot.RootElement.GetProperty("Detail").GetString());
                }
                catch (FileNotFoundException)
                {
                    // File replacement can temporarily leave no openable path.
                    // ObserveStep preserves the previous observation in that case.
                    watchdog.CheckLast(_start.AddSeconds(1));
                    Assert.Equal(_start.AddSeconds(15), watchdog.ActiveDeadlineUtc);
                }
        }
        finally { await publisher; }
        using var final = SupervisorObservationFile.Read<JsonDocument>(file)!;
        Assert.Equal(100, final.RootElement.GetProperty("Sequence").GetInt32());
    }

    [Fact]
    public void SupervisorPersistentSharingContentionStopsAtOriginalDeadline()
    {
        string file = Path.Combine(_root, "held.json");
        EvidenceBundle.AtomicJson(file, new { Sequence = 3 });
        using var holder = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        int conflicts = 0;
        var issue = Assert.Throws<ProbeIssue>(() => SupervisorObservationFile.Read<JsonDocument>(file,
            DateTimeOffset.UtcNow.AddMilliseconds(40), _ => conflicts++));
        Assert.Contains("OBSERVATION_SHARING_CONTENTION", issue.Message);
        Assert.Equal("BLOCKED", issue.Outcome);
        Assert.InRange(conflicts, 1, 20);
        Assert.InRange(watch.ElapsedMilliseconds, 25, 500);
    }

    [Fact]
    public void ObservationPermissionAndJsonFailuresAreNeverRetriedAsSharingContention()
    {
        int conflicts = 0;
        Assert.Throws<UnauthorizedAccessException>(() => SupervisorObservationFile.Read<JsonDocument>(_root,
            DateTimeOffset.UtcNow.AddSeconds(2), _ => conflicts++));
        string file = Path.Combine(_root, "invalid.json");
        File.WriteAllText(file, "invalid JSON");
        Assert.Throws<JsonException>(() => SupervisorObservationFile.Read<JsonDocument>(file,
            DateTimeOffset.UtcNow.AddSeconds(2), _ => conflicts++));
        Assert.Equal(0, conflicts);
    }

    [Fact]
    public void ContentionCannotExtendLastKnownActiveStep()
    {
        var watchdog = new StepWatchdog("run", 10, 100, _start.AddSeconds(90), 15);
        watchdog.Observe(new("run", 10, 100, 1, "Import", _start, _start.AddSeconds(15), "Active", null), _start);
        Assert.Equal(_start.AddSeconds(15), watchdog.ActiveDeadlineUtc);
        string file = Path.Combine(_root, "held-step.json");
        EvidenceBundle.AtomicJson(file, new { Sequence = 1 });
        using var holder = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var issue = Assert.Throws<ProbeIssue>(() => SupervisorObservationFile.Read<JsonDocument>(file,
            DateTimeOffset.UtcNow.AddSeconds(1), _ => watchdog.CheckLast(_start.AddSeconds(16))));
        Assert.Contains("STEP_TIMEOUT", issue.Message);
        Assert.Equal(_start.AddSeconds(15), watchdog.ActiveDeadlineUtc);
        Assert.True(SupervisorObservationFile.IsSharingContention(new IOException("lock", unchecked((int)0x80070021))));
        Assert.False(SupervisorObservationFile.IsSharingContention(new IOException("access", unchecked((int)0x80070005))));
    }

    [Fact]
    public void SupervisorFailureStopsWriterThenPreservesNewestWorkerProgress()
    {
        var stale = Evidence();
        stale.Checkpoint();
        string originalPath = Path.Combine(stale.DirectoryPath, "results.json");
        bool stopped = false;
        var recovered = SupervisorRecovery.PreserveLatest(stale, () =>
        {
            // The terminating worker's last checkpoint must win over the
            // supervisor's empty launch-time object.
            var worker = new RunResult { RunId = stale.Result.RunId, Mode = stale.Result.Mode, CaseId = stale.Result.CaseId };
            worker.Steps.Add(new(worker.CaseId, "Import", "PASS", "NONE", "independent", "real worker observation", 1, DateTimeOffset.UtcNow, []));
            EvidenceBundle.AtomicJson(originalPath, worker);
            stopped = true;
        }, DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.True(stopped);
        Assert.Equal("real worker observation", Assert.Single(recovered.Result.Steps).Actual);
        Assert.Empty(stale.Result.Steps);
        Assert.True(File.Exists(Path.Combine(stale.DirectoryPath, "worker-results-before-supervisor.json")));
        recovered.Add("Supervisor", "FAIL", "HARNESS_DEFECT", "bounded observation", "shared file could not be read");
        var published = JsonSerializer.Deserialize<RunResult>(File.ReadAllText(originalPath), EvidenceBundle.Json)!;
        Assert.Contains(published.Steps, item => item.Step == "Import" && item.Actual == "real worker observation");
        Assert.Contains(published.Steps, item => item.Step == "Supervisor" && item.Outcome == "FAIL");
    }

    [Fact]
    public void PersistentResultLockDoesNotReplaceWorkerProgressWithStaleSupervisorState()
    {
        var stale = Evidence();
        stale.Checkpoint();
        string path = Path.Combine(stale.DirectoryPath, "results.json");
        var worker = new EvidenceBundle(stale.DirectoryPath, new() { RunId = stale.Result.RunId, Mode = stale.Result.Mode, CaseId = stale.Result.CaseId });
        worker.Add("Import", "PASS", "NONE", "independent", "real observation");
        byte[] original = File.ReadAllBytes(path);
        using (var holder = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<ProbeIssue>(() => SupervisorRecovery.PreserveLatest(stale, () => { }, DateTimeOffset.UtcNow.AddMilliseconds(20)));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(stale.Result.Steps);
        Assert.False(File.Exists(Path.Combine(stale.DirectoryPath, "worker-results-before-supervisor.json")));
    }

    [Theory]
    [InlineData("not JSON")]
    [InlineData("{\"RunId\":\"other\",\"Mode\":\"ReviewOnly\"}")]
    public void InvalidWorkerProgressIsSavedRawButNeverReplaced(string original)
    {
        var stale = Evidence();
        string path = Path.Combine(stale.DirectoryPath, "results.json");
        File.WriteAllText(path, original);
        Assert.ThrowsAny<Exception>(() => SupervisorRecovery.PreserveLatest(stale, () => { }, DateTimeOffset.UtcNow.AddSeconds(1)));
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Equal(original, File.ReadAllText(Path.Combine(stale.DirectoryPath, "worker-results-before-supervisor.json")));
        Assert.Empty(stale.Result.Steps);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("pid")]
    [InlineData("start")]
    [InlineData("renewal")]
    [InlineData("expired")]
    [InlineData("reuse")]
    [InlineData("late-completion")]
    public void WatchdogRejectsWrongIdentityRenewalExpiryAndReusedSequence(string failure)
    {
        var record = new ActiveStepRecord("run", 10, 100, 1, "Import", _start, _start.AddSeconds(15), "Active", null);
        var watchdog = new StepWatchdog("run", 10, 100, _start.AddSeconds(90), 15);
        watchdog.Observe(record, _start);
        record = failure switch
        {
            "run" => record with { RunId = "other" },
            "pid" => record with { WorkerPid = 11 },
            "start" => record with { WorkerStartTicks = 101 },
            "renewal" => record with { DeadlineUtc = _start.AddSeconds(16) },
            "reuse" => record with { State = "Completed", CompletedUtc = _start.AddSeconds(1) },
            "late-completion" => record with { State = "Completed", CompletedUtc = _start.AddSeconds(16) },
            _ => record
        };
        if (failure == "reuse")
        {
            watchdog.Observe(record, _start.AddSeconds(1));
            record = record with { State = "Active", CompletedUtc = null };
        }
        Assert.Throws<ProbeIssue>(() => watchdog.Observe(record, failure == "expired" ? _start.AddSeconds(16) : _start.AddSeconds(2)));
    }

    [Fact]
    public void ReviewOutputMayNotOverlapEitherInputBeforeDirectoryCreation()
    {
        var options = new Options { Mode = "ReviewOnly", EvidencePath = Path.Combine(_root, "source"), ReviewDirectory = Path.Combine(_root, "reviews") };
        Assert.Throws<ProbeIssue>(() => ReviewWorker.ValidateOutput(options, Path.Combine(options.EvidencePath, "nested")));
        Assert.Throws<ProbeIssue>(() => ReviewWorker.ValidateOutput(options, options.ReviewDirectory));
        Assert.False(Directory.Exists(options.EvidencePath));
        Assert.False(Directory.Exists(options.ReviewDirectory));
        ReviewWorker.ValidateOutput(options, Path.Combine(_root, "derived"));
    }

    [Fact]
    public void PublicReviewEntryRejectsOutputInsideSourceBeforeWritingAnything()
    {
        string source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        string results = Path.Combine(source, "results.json");
        File.WriteAllText(results, "untouched");
        int exit = Program.Main(["--mode", "ReviewOnly", "--evidence", source,
            "--artifacts", Path.Combine(source, "derived"), "--app", Path.Combine(_root, "missing.exe")]);
        Assert.Equal(2, exit);
        Assert.Equal("untouched", File.ReadAllText(results));
        Assert.Empty(Directory.GetDirectories(source));
    }

    [Fact]
    public void MissingReviewAppRecordsConfigurationFailureBeforeWorkerOrBusinessLaunch()
    {
        // Main is a process entry point. Other in-process tests may have lazily
        // initialized Core's process-global logger before this isolated entry.
        SqlXmlAnalyzer.Logger.Shutdown();
        string source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "results.json"), "untouched");
        string output = Path.Combine(_root, "supervised-review");
        int exit = Program.Main(["--mode", "ReviewOnly", "--evidence", source, "--artifacts", output]);
        Assert.Equal(2, exit);
        string run = Assert.Single(Directory.GetDirectories(output));
        var result = JsonSerializer.Deserialize<RunResult>(File.ReadAllText(Path.Combine(run, "results.json")), EvidenceBundle.Json)!;
        Assert.Contains(result.Steps, step => step.Step == "Supervisor" && step.Outcome == "FAIL" && step.Actual.Contains("--app required"));
        Assert.Contains("HARNESS_SUPERVISOR", File.ReadAllText(Path.Combine(run, "logs", "harness-supervisor.log")));
        Assert.False(File.Exists(Path.Combine(run, "worker-gate")));
        Assert.False(File.Exists(Path.Combine(run, "owned-app.json")));
        Assert.Equal("untouched", File.ReadAllText(Path.Combine(source, "results.json")));
    }

    [Fact]
    public void StructuredInputParseErrorIsOperationalButUnknownInvariantIsFatal()
    {
        Assert.True(HarnessLog.Operational(new JsonException("invalid submitted JSON")));
        Assert.False(HarnessLog.Operational(new InvalidOperationException("unknown executor invariant")));
    }

    [Fact]
    public void ReviewPreservesAccessDiskTimeoutAndExistingFailureClassifications()
    {
        var access = ReviewWorker.ClassifyFailure(new UnauthorizedAccessException());
        Assert.Equal("BLOCKED", access.Outcome);
        Assert.Equal("ENVIRONMENT", access.Classification);
        Assert.Equal("REVIEW_ACCESS_DENIED", access.Message);
        var disk = ReviewWorker.ClassifyFailure(new IOException("disk full", unchecked((int)0x80070070)));
        Assert.Equal("REVIEW_DISK_FULL", disk.Message);
        Assert.Equal("BLOCKED", ReviewWorker.ClassifyFailure(new TimeoutException()).Outcome);
        var original = new ProbeIssue("NEEDS_REVIEW", "EVIDENCE_INSUFFICIENT", "missing human confirmation");
        Assert.Same(original, ReviewWorker.ClassifyFailure(original));
        Assert.Throws<InvalidOperationException>(() => ReviewWorker.ClassifyFailure(new InvalidOperationException("unknown")));
    }

    [Fact]
    public void ObservationRejectsMatchingValueReturnedAfterItsDeadline()
    {
        var observations = new List<StateSample>();
        Assert.Throws<ProbeIssue>(() => StateObservation.WaitFor(() =>
        {
            Thread.Sleep(40);
            return "On";
        }, "On", TimeSpan.FromMilliseconds(5), observations.Add));
        Assert.DoesNotContain(observations, item => item.Status == "MATCH");
    }

    [Fact]
    public void ObservationDoesNotStartAnotherReadAfterOverallDeadline()
    {
        RunDeadline.Current = DateTimeOffset.UtcNow.AddSeconds(-1);
        int reads = 0;
        Assert.Throws<ProbeIssue>(() => StateObservation.WaitFor(() => { reads++; return "On"; },
            "On", TimeSpan.FromSeconds(15), _ => { }));
        Assert.Equal(0, reads);
    }

    [Fact]
    public void ReviewInputSnapshotDetectsChangedAddedAndRemovedFiles()
    {
        string source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        string file = Path.Combine(source, "results.json");
        File.WriteAllText(file, "original");
        var inputs = ReviewInputSnapshot.Capture(source, null);
        File.WriteAllText(file, "changed");
        Assert.Throws<ProbeIssue>(() => inputs.Verify());
        File.WriteAllText(file, "original");
        inputs.Verify();
        File.WriteAllText(Path.Combine(source, "extra.json"), "new");
        Assert.Throws<ProbeIssue>(() => inputs.Verify());
        File.Delete(file);
        Assert.Throws<ProbeIssue>(() => inputs.Verify());
    }

    [Fact]
    public void ReviewMalformedJsonIsExpectedFailureAndDoesNotLaunchApplication()
    {
        string source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "results.json"), "not JSON");
        var evidence = Evidence();
        int exit = ReviewWorker.Run(evidence, new() { Mode = "ReviewOnly", EvidencePath = source });
        Assert.Equal(2, exit);
        Assert.Contains(evidence.Result.Steps, item => item.Step == "ReviewSource" && item.Outcome == "FAIL");
        Assert.False(File.Exists(Path.Combine(evidence.DirectoryPath, "owned-app.json")));
        Assert.False(File.Exists(Path.Combine(evidence.DirectoryPath, "fatal.json")));
        Assert.Equal("not JSON", File.ReadAllText(Path.Combine(source, "results.json")));
    }

    public void Dispose()
    {
        RunDeadline.Current = _originalDeadline;
        Directory.Delete(_root, true);
    }
    private sealed class TestTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
