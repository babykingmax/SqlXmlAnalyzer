using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.UiTests;

public sealed class Options
{
    public string Mode { get; set; } = "Probe";
    public string? AppPath { get; set; }
    public string ArtifactsRoot { get; set; } = Path.Combine(Environment.CurrentDirectory, "artifacts", "autoqa");
    public string? RunDirectory { get; set; }
    public string? EvidencePath { get; set; }
    public string? ReviewDirectory { get; set; }
    public string? ConfigurationId { get; set; }
    public string CaseId { get; set; } = "M0-Desktop";
    public string? FixtureSet { get; set; }
    public string? ExpectedAppSha256 { get; set; }
    public int TimeoutSeconds { get; set; } = 90;
    public int StepTimeoutSeconds { get; set; } = 15;
    public bool Worker { get; set; }
    public bool AIReview { get; set; }
    public bool SelfCheckWatchdog { get; set; }
    public bool SemanticOnly { get; set; }
    public string? SelfCheck { get; set; }

    public static Options Parse(string[] args)
    {
        var result = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string Value() => ++i < args.Length ? args[i] : throw new ArgumentException("Missing value for " + args[i - 1]);
            switch (args[i])
            {
                case "--mode": result.Mode = Value(); break;
                case "--app": result.AppPath = Path.GetFullPath(Value()); break;
                case "--artifacts": result.ArtifactsRoot = Path.GetFullPath(Value()); break;
                case "--run-directory": result.RunDirectory = Path.GetFullPath(Value()); break;
                case "--evidence": result.EvidencePath = Path.GetFullPath(Value()); break;
                case "--review-directory": result.ReviewDirectory = Path.GetFullPath(Value()); break;
                case "--configuration": result.ConfigurationId = DisplayConfiguration.Parse(Value()).Id; break;
                case "--case": result.CaseId = Value(); break;
                case "--fixtures": result.FixtureSet = Path.GetFullPath(Value()); break;
                case "--expected-app-sha256": result.ExpectedAppSha256 = Value(); break;
                case "--timeout": result.TimeoutSeconds = int.Parse(Value()); break;
                case "--step-timeout": result.StepTimeoutSeconds = int.Parse(Value()); break;
                case "--worker": result.Worker = true; break;
                case "--ai-review": result.AIReview = true; break;
                case "--self-check-watchdog": result.SelfCheckWatchdog = true; break;
                case "--semantic-only": result.SemanticOnly = true; break;
                case "--self-check": result.SelfCheck = Value(); break;
                default: throw new ArgumentException("Unknown argument: " + args[i]);
            }
        }
        if (result.TimeoutSeconds is < 5 or > 600 || result.StepTimeoutSeconds is < 1 or > 60) throw new ArgumentException("Timeout range: overall 5..600s; step 1..60s");
        if (!new[] { "Probe", "Smoke", "Regression", "Matrix", "ReviewOnly", "UiaSemantic" }.Contains(result.Mode)) throw new ArgumentException("Unsupported mode");
        if (result.SemanticOnly && result.Mode != "UiaSemantic") throw new ArgumentException("--semantic-only requires --mode UiaSemantic");
        if (result.Mode == "Matrix" && result.ConfigurationId == null) throw new ArgumentException("Matrix requires --configuration");
        if (result.ConfigurationId != null && result.Mode != "Matrix") throw new ArgumentException("--configuration requires Matrix");
        if (result.ReviewDirectory != null && result.Mode != "ReviewOnly") throw new ArgumentException("--review-directory requires ReviewOnly");
        if (result.SelfCheck != null && result.SelfCheck is not ("logs" or "log-failure" or "handled" or "managed" or "failfast" or "native" or "prepare-fixtures" or "desktop-preflight" or "step-hang" or "review-boundary")) throw new ArgumentException("Unsupported harness self-check");
        if (result.SelfCheck == "review-boundary" && result.Mode != "ReviewOnly") throw new ArgumentException("review-boundary requires ReviewOnly");
        return result;
    }
}

public static class Validation
{
    public static void RequireHash(string file, string expected)
    {
        if (!File.Exists(file)) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Missing file: " + file);
        string actual = EvidenceBundle.Hash(file);
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new ProbeIssue("FAIL", "HARNESS_DEFECT", $"SHA256 mismatch for {Path.GetFileName(file)}: expected={expected}; actual={actual}");
    }

    public static void Fixtures(string manifest)
    {
        if (!File.Exists(manifest)) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Missing FixtureSet: " + manifest);
        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        var fixtures = document.RootElement.GetProperty("fixtures").EnumerateArray().ToArray();
        if (fixtures.Length == 0) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Zero fixtures in explicitly provided FixtureSet");
        foreach (var fixture in fixtures)
        {
            string root = Path.GetFullPath(Path.GetDirectoryName(manifest)!);
            string file = Path.GetFullPath(Path.Combine(root, fixture.GetProperty("path").GetString()!));
            RequireHash(file, fixture.GetProperty("sha256").GetString()!);
        }
    }
}

public static class SupervisorObservationFile
{
    // Writers publish by atomic replacement. Readers retain the old complete
    // file handle without denying that replacement or holding up the worker.
    public static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    public static T? Read<T>(string path, DateTimeOffset? deadline = null, Action<IOException>? contention = null)
    {
        byte[] bytes = ReadBytes(path, deadline, contention);
        // A malformed complete snapshot is evidence failure, never a reason to
        // retry until another writer happens to replace it with valid JSON.
        return JsonSerializer.Deserialize<T>(bytes, EvidenceBundle.Json);
    }
    public static byte[] ReadBytes(string path, DateTimeOffset? deadline = null, Action<IOException>? contention = null)
    {
        var end = RunDeadline.Min(deadline ?? RunDeadline.Current, DateTimeOffset.UtcNow.AddMilliseconds(100));
        while (true)
        {
            try
            {
                using var stream = Open(path);
                using var bytes = new MemoryStream();
                stream.CopyTo(bytes);
                return bytes.ToArray();
            }
            catch (IOException error) when (IsSharingContention(error))
            {
                contention?.Invoke(error);
                int remaining = (int)(end - DateTimeOffset.UtcNow).TotalMilliseconds;
                if (remaining <= 0) throw new ProbeIssue("BLOCKED", "UNCONFIRMED",
                    "OBSERVATION_SHARING_CONTENTION: " + Path.GetFileName(path) + "; Win32=" + (error.HResult & 0xffff) + "; original deadline retained");
                Thread.Sleep(Math.Min(10, remaining));
            }
        }
    }
    public static bool IsSharingContention(IOException error) => (error.HResult & 0xffff) is 32 or 33;
}

public static class SupervisorRecovery
{
    public static EvidenceBundle PreserveLatest(EvidenceBundle stale, Action stopOwnedProcesses, DateTimeOffset deadline)
    {
        stopOwnedProcesses();
        string path = Path.Combine(stale.DirectoryPath, "results.json");
        byte[] bytes = SupervisorObservationFile.ReadBytes(path, deadline);
        string snapshot = Path.Combine(stale.DirectoryPath, "worker-results-before-supervisor.json");
        using (var saved = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) saved.Write(bytes);
        var latest = JsonSerializer.Deserialize<RunResult>(bytes, EvidenceBundle.Json)
            ?? throw new InvalidDataException("WORKER_PROGRESS_EMPTY");
        if (latest.RunId != stale.Result.RunId || latest.Mode != stale.Result.Mode || latest.CaseId != stale.Result.CaseId)
            throw new InvalidDataException("WORKER_PROGRESS_IDENTITY_CHANGED");
        return new EvidenceBundle(stale.DirectoryPath, latest);
    }
}

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--help"))
        {
            Console.WriteLine("Harness-only: --self-check desktop-preflight --app <frozen app> --artifacts <new root>; reads session/desktop/display only; no business launch, input or capture. Read SelfCheck and desktop-preflight.json, not an M0 capability PASS.");
            Console.WriteLine("UiaSemantic: --mode UiaSemantic --case UIA-Deadlock|UIA-Plan --fixtures <frozen fixtures.json> [--semantic-only]\n--semantic-only explicitly excludes images and native input; exit 0 means required semantic functions and integrity checks passed, not full M1/UX. Without it, UiaSemantic still requires a fresh WGC frame.");
            Console.WriteLine("SqlXmlAnalyzer AutoQA / FlaUI.UIA3 5.0.0 / net8.0-windows\nProbe: --case M0-Desktop\nSmoke: --case M1-DeadlockIdentity|M1-DeadlockInteraction|M1-AsyncStates|M1-PlanNavigation\nMatrix: --case M1-Matrix-Plan|M1-Matrix-Deadlock --configuration <1366x768|1920x1080>-<100|150|200>-<Light|Dark>\nNative M1 requires --evidence <same-combination completed M0 run> --fixtures <native fixtures.json>.\n--timeout <5..600> --step-timeout <1..60>\nReviewOnly --app <frozen app for verified CrashHost only> --evidence <run> [--review-directory <independent reviewer records>] writes a derived visual verdict under a new supervised RunId; original evidence is unchanged and no business application is launched. Domain Regression remains in Run-Acceptance.ps1.\n--ai-review records NOT_IMPLEMENTED_M0 and sends nothing.\nNative cases occupy mouse/keyboard. Exit: PASS=0 FAIL=2 BLOCKED=3 NOT_RUN=4 NEEDS_REVIEW=5.");
            return 0;
        }
        Options options;
        try { options = Options.Parse(args); }
        catch (Exception exception) { Console.Error.WriteLine(exception.Message); return 2; }
        if (options.Worker) return Worker(options);
        return Supervise(options, args);
    }

    private static int Supervise(Options options, string[] original)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(options.TimeoutSeconds);
        string runId = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ") + "-" + Guid.NewGuid().ToString("N")[..8];
        string directory = Path.Combine(options.ArtifactsRoot, runId);
        if (options.Mode == "ReviewOnly")
        {
            try { ReviewWorker.ValidateOutput(options, directory); }
            catch (ProbeIssue error) { Console.Error.WriteLine(error.Message); return EvidenceBundle.ExitCode(error.Outcome); }
        }
        DiagnosticFileAccess.CreatePrivateDirectory(directory);
        HarnessLog.Initialize(directory, "supervisor", runId, options.CaseId);
        var evidence = new EvidenceBundle(directory, new() { EvidenceSchemaVersion = 2, RunId = runId, Mode = options.Mode, CaseId = options.CaseId, ConfigurationId = options.ConfigurationId, AIReviewStatus = options.AIReview ? "NOT_IMPLEMENTED_M0" : "NOT_REQUESTED" });
        if (options.Mode == "ReviewOnly")
        {
            evidence.Result.InteractionMode = "EVIDENCE_REVIEW";
            evidence.Result.CaptureKind = "NONE";
            evidence.Result.Scope = "Read-only independent review; no business application, UIA, screenshot or input";
            evidence.Result.AcceptanceMethod = "Immutable source and independent reviewer records; derived outcome only";
        }
        if (NativeAcceptance.IsCase(options.Mode, options.CaseId))
        {
            evidence.Result.Scope = "Existing UX-01..03 native acceptance only; UX-04..06 excluded";
            evidence.Result.AcceptanceMethod = "Native SendInput + live UIA reads + fresh WGC; visual review is separate";
        }
        if (options.Mode == "UiaSemantic")
        {
            evidence.Result.CaseId = options.CaseId;
            evidence.Result.InteractionMode = "UIA_SEMANTIC";
            evidence.Result.SemanticOnly = options.SemanticOnly;
            evidence.Result.Scope = "Two bounded production-control workflows; no native input, focus-navigation, clipboard, desktop pixels or complete UX acceptance";
            evidence.Result.AcceptanceMethod = "Direct UIA patterns + independently specified XML facts + fresh HWND WGC frame; original NativeInput M0 and ReadyForM1Ui remain unchanged";
            if (options.SemanticOnly)
            {
                evidence.Result.CaptureKind = "NONE";
                evidence.Result.AcceptanceMethod = "Explicit semantic-only UIA functions and independent XML expectations; visual evidence and native input NOT_RUN by task scope; full M1/UX INCOMPLETE";
            }
        }
        if (options.SelfCheckWatchdog) evidence.Result.Scope = "Harness watchdog negative self-check; no application launched; excluded from application defects";
        evidence.Write("environment.json", new { Outcome = "NOT_RUN", Reason = "Worker has not observed desktop yet" });
        evidence.Write("manifest.json", new { RunId = runId, AppPath = options.AppPath, Outcome = "NOT_VALIDATED", HarnessAssembly = Assembly.GetExecutingAssembly().GetName().Version?.ToString() });
        evidence.Checkpoint();
        Console.WriteLine("Evidence: " + directory);
        if (options.SelfCheck != null) evidence.Result.Scope = "Harness-only self-check; no business application or fixture imported";
        if (options.SelfCheck == null && options.Mode != "ReviewOnly" && !(options.CaseId == "M0-Desktop" && options.Mode == "Probe")
            && !(options.Mode == "UiaSemantic" && options.CaseId is "UIA-Deadlock" or "UIA-Plan")
            && !NativeAcceptance.IsCase(options.Mode, options.CaseId))
        {
            evidence.Add("Selection", "NOT_RUN", "UNCONFIRMED", "M0-Desktop / Probe", "No implemented cases selected; M1 blocked pending M0 real input and screen evidence");
            return evidence.Finish();
        }
        Process? worker = null;
        OwnedProcess? owned = null;
        HarnessCrashMonitor? monitor = null;
        CrashCaptureSession? supervisorCapture = null;
        Task<string>? stdout = null, stderr = null;
        long workerStartTicks = 0;
        bool completed = false;
        void StopOwnedProcesses()
        {
            bool contained = owned != null;
            owned?.Dispose(); owned = null;
            if (worker == null) return;
            if (!contained && !worker.HasExited) worker.Kill(entireProcessTree: true);
            if (!worker.WaitForExit(5000)) throw new InvalidOperationException("Owned worker survived cleanup");
        }
        void SaveWorkerOutput()
        {
            foreach (var stream in new[] { (Name: "stdout", Content: stdout), (Name: "stderr", Content: stderr) })
                if (stream.Content != null)
                {
                    if (!stream.Content.Wait(3000)) throw new TimeoutException("WORKER_OUTPUT_CLEANUP_TIMEOUT: " + stream.Name);
                    File.WriteAllText(Path.Combine(directory, "logs", "worker." + stream.Name + ".txt"), stream.Content.GetAwaiter().GetResult());
                }
        }
        try
        {
            var app = FrozenPayload.VerifyApplication(options.AppPath ?? throw new ArgumentException("--app required for frozen CrashHost"));
            Validation.RequireHash(Path.Combine(AppContext.BaseDirectory, "SqlXmlAnalyzer.Core.dll"), app.CoreSHA256);
            if (options.SelfCheck == null && !options.SelfCheckWatchdog) FrozenPayload.Verify(AppContext.BaseDirectory);
            string helper = Path.Combine(Path.GetDirectoryName(options.AppPath)!, "CrashHost", "SqlXmlAnalyzer.CrashHost.exe");
            supervisorCapture = CrashCaptureSession.Start(helper, Path.Combine(directory, "supervisor-crash"));
            if (supervisorCapture == null) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "Supervisor CrashHost unavailable; no application launched");
            evidence.Write("harness-diagnostics.json", new { HarnessLog.Configuration, CoreConfiguration = Logger.IsDebugMode ? "Debug" : "Release",
                SupervisorIncident = supervisorCapture.DirectoryPath, HelperSHA256 = EvidenceBundle.Hash(helper), App = app });
            string executable = Path.Combine(AppContext.BaseDirectory, "SqlXmlAnalyzer.UiTests.exe");
            var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in original) start.ArgumentList.Add(arg);
            start.ArgumentList.Add("--worker"); start.ArgumentList.Add("--run-directory"); start.ArgumentList.Add(directory);
            worker = Process.Start(start) ?? throw new InvalidOperationException("Cannot launch desktop worker");
            workerStartTicks = worker.StartTime.ToUniversalTime().Ticks;
            stdout = worker.StandardOutput.ReadToEndAsync();
            stderr = worker.StandardError.ReadToEndAsync();
            owned = new OwnedProcess(worker);
            try { monitor = HarnessCrashMonitor.Start(worker, helper, Path.Combine(directory, "worker-crash"), deadline); }
            catch (Exception error) when (HarnessLog.Operational(error))
            { throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "Worker CrashHost unavailable: " + HarnessDumpValidation.FailureKind(error)); }
            bool helperOutsideJob = !owned.Contains(monitor.HelperId);
            if (!helperOutsideJob) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Crash helper unexpectedly belongs to worker job");
            // The child cannot launch the application before containment AND capture readiness.
            evidence.Write("supervisor.json", new { RunId = runId, SupervisorPid = Environment.ProcessId, WorkerPid = worker.Id, WorkerStartTicks = workerStartTicks, JobKillOnClose = true,
                WorkerCrashHelperPid = monitor.HelperId, WorkerCrashHelperOutsideJob = helperOutsideJob, DeadlineUtc = deadline, options.TimeoutSeconds, options.StepTimeoutSeconds });
            File.WriteAllText(Path.Combine(directory, "worker-gate"), worker.Id.ToString());
            string timeoutReason = "Overall worker deadline";
            ProbeIssue? stepFailure = null;
            var stepWatchdog = new StepWatchdog(runId, worker.Id, workerStartTicks, deadline, options.StepTimeoutSeconds);
            DateTimeOffset ObservationEnd() => RunDeadline.Min(deadline, stepWatchdog.ActiveDeadlineUtc ?? deadline);
            void Contention(IOException error)
            {
                HarnessLog.Event(LogLevel.Warning, "HARNESS_OBSERVATION_CONTENTION", "Win32=" + (error.HResult & 0xffff) + "; original deadline unchanged");
                stepWatchdog.CheckLast(DateTimeOffset.UtcNow);
            }
            void ObserveStep()
            {
                string path = Path.Combine(directory, "active-step.json");
                try
                {
                    var record = SupervisorObservationFile.Read<ActiveStepRecord>(path, ObservationEnd(), Contention)
                        ?? throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "STEP_RECORD_EMPTY");
                    stepWatchdog.Observe(record, DateTimeOffset.UtcNow);
                }
                catch (FileNotFoundException) { stepWatchdog.CheckLast(DateTimeOffset.UtcNow); }
                catch (JsonException) { throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "STEP_RECORD_INVALID_JSON"); }
            }
            while (DateTimeOffset.UtcNow < deadline)
            {
                bool exited = worker.WaitForExit(100);
                try { ObserveStep(); }
                catch (ProbeIssue error) { stepFailure = error; timeoutReason = error.Message; break; }
                if (exited) { completed = true; break; }
                if (!monitor.IsAvailable && !worker.HasExited)
                { timeoutReason = "CRASH_HELPER_EXITED during run; capture protection lost"; break; }
                string deadlineFile = Path.Combine(directory, "capture-deadline.json");
                try
                {
                    var captureDeadline = SupervisorObservationFile.Read<CaptureDeadline>(deadlineFile, ObservationEnd(), Contention);
                    if (captureDeadline?.RunId == runId && captureDeadline.IsExpired(DateTimeOffset.UtcNow))
                    { timeoutReason = "CAPTURE_TIMEOUT: " + captureDeadline.Operation + "; started=" + captureDeadline.StartedUtc.ToString("O") + "; deadline=" + captureDeadline.DeadlineUtc.ToString("O"); break; }
                }
                catch (FileNotFoundException) { /* No capture active, or the worker completed it before this read. */ }
            }
            owned.Dispose(); owned = null;
            if (!worker.WaitForExit(5000)) throw new InvalidOperationException("Owned worker survived closed job");
            var dump = monitor.Complete(!completed); monitor = null;
            if (dump.Status is not ("NotRequested" or "Captured")) HarnessLog.Event(LogLevel.Error, "HARNESS_DUMP_FAILED", "Status=" + dump.Status + "; Reason=" + dump.Reason);
            SaveWorkerOutput();
            var result = SupervisorObservationFile.Read<RunResult>(Path.Combine(directory, "results.json"), deadline)
                ?? throw new InvalidDataException("WORKER_PROGRESS_EMPTY");
            if (result.RunId != runId || result.Mode != options.Mode || result.CaseId != options.CaseId)
                throw new InvalidDataException("WORKER_PROGRESS_IDENTITY_CHANGED");
            evidence = new EvidenceBundle(directory, result);
            if (!completed)
                evidence.Add("Watchdog", stepFailure?.Outcome ?? "BLOCKED", stepFailure?.Classification ?? "ENVIRONMENT",
                    $"Worker completes within {options.TimeoutSeconds}s; leaf step within {options.StepTimeoutSeconds}s; capture within its remaining step/run budget and 12s",
                    "HARD_TIMEOUT: " + timeoutReason + "; owned job terminated; UIA/app cause unconfirmed, not an application defect");
            else if (result.CompletedUtc == null || result.RunId != runId || worker.ExitCode != result.ExitCode)
            {
                if (dump.Status == "NotRequested") dump = new("Failed", "Worker terminated without completed capture metadata", null, null);
                HarnessLog.Event(LogLevel.Critical, "HARNESS_WORKER_TERMINATED", "ExitCode=" + worker.ExitCode + "; DumpStatus=" + dump.Status);
                evidence.Add("WorkerContract", "FAIL", "HARNESS_DEFECT", "Completed report matches worker exit and run ID", $"Worker exit={worker.ExitCode}; reported={result.ExitCode}; completed={result.CompletedUtc}");
            }
            evidence.Write("worker-crash-result.json", dump);
            evidence.Write("supervisor-completion.json", new { RunId = runId, WorkerPid = worker.Id, WorkerStartTicks = workerStartTicks, CompletedWithinDeadline = completed, WorkerExitCode = worker.ExitCode, OwnedJobClosed = true, TimestampUtc = DateTimeOffset.UtcNow });
            if (result.Steps.Any(s => s.Step == "PayloadBefore" && s.Outcome == "PASS"))
            {
                try
                {
                    var verified = new { RunId = runId, App = FrozenPayload.Verify(Path.GetDirectoryName(options.AppPath!)!), Probe = FrozenPayload.Verify(AppContext.BaseDirectory) };
                    evidence.Write("payload-after.json", verified);
                    // Replace the worker's pending placeholder only, never an observed failure.
                    result.Steps.RemoveAll(s => s.Step == "PayloadAfter" && s.Outcome == "NOT_RUN");
                    evidence.Add("PayloadAfter", "PASS", "UNCONFIRMED", "All frozen files unchanged after owned job closes", JsonSerializer.Serialize(verified));
                }
                catch (Exception exception) when (HarnessLog.Operational(exception))
                {
                    HarnessLog.ErrorOnce(exception, "HARNESS_PAYLOAD_AFTER");
                    evidence.Add("PayloadAfter", "FAIL", "HARNESS_DEFECT", "Frozen files unchanged", exception.ToString());
                }
            }
            return evidence.Finish();
        }
        catch (Exception exception)
        {
            HarnessLog.ErrorOnce(exception, "HARNESS_SUPERVISOR");
            bool canPublishResults = worker == null;
            Exception? fatal = HarnessLog.Operational(exception) ? null : exception;
            var recoveryErrors = new List<object>();
            void Recover(string phase, Action action)
            {
                try { action(); }
                catch (Exception error)
                {
                    HarnessLog.ErrorOnce(error, "HARNESS_SUPERVISOR_RECOVERY_" + phase);
                    recoveryErrors.Add(new { Phase = phase, Error = error.ToString(), HResult = error.HResult });
                    if (!HarnessLog.Operational(error)) fatal ??= error;
                }
            }
            // End the writer before reading its final checkpoint. Never append
            // to the supervisor's launch-time object while a worker is active.
            Recover("StopOwnedProcesses", StopOwnedProcesses);
            if (worker != null && worker.HasExited)
                Recover("PreserveWorkerProgress", () =>
                {
                    evidence = SupervisorRecovery.PreserveLatest(evidence, StopOwnedProcesses, deadline);
                    canPublishResults = true;
                });
            Recover("WorkerOutput", SaveWorkerOutput);
            if (monitor != null)
                Recover("WorkerCrashMonitor", () =>
                {
                    var dump = monitor.Complete(DateTimeOffset.UtcNow >= deadline); monitor = null;
                    evidence.Write("worker-crash-result.json", dump);
                });
            Recover("CleanupEvidence", () => evidence.Write("supervisor-completion.json", new
            {
                RunId = runId, WorkerPid = worker?.Id, WorkerStartTicks = workerStartTicks,
                CompletedWithinDeadline = false, SupervisorFailure = true,
                WorkerExitCode = worker?.HasExited == true ? (int?)worker.ExitCode : null,
                OwnedJobClosed = owned == null && (worker == null || worker.HasExited), TimestampUtc = DateTimeOffset.UtcNow
            }));
            if (options.AppPath != null && File.Exists(Path.Combine(directory, "payload-before.json")))
                Recover("PayloadAfter", () =>
                {
                    var verified = new { RunId = runId, App = FrozenPayload.Verify(Path.GetDirectoryName(options.AppPath)!), Probe = FrozenPayload.Verify(AppContext.BaseDirectory) };
                    evidence.Write("payload-after.json", verified);
                    if (canPublishResults)
                    {
                        evidence.Result.Steps.RemoveAll(item => item.Step == "PayloadAfter" && item.Outcome == "NOT_RUN");
                        if (!evidence.Result.Steps.Any(item => item.Step == "PayloadAfter"))
                            evidence.Add("PayloadAfter", "PASS", "NONE", "Frozen payload unchanged after owned processes terminate", JsonSerializer.Serialize(verified));
                    }
                });
            string outcome = exception is ProbeIssue issue ? issue.Outcome : "FAIL";
            string classification = exception is ProbeIssue classified ? classified.Classification : "HARNESS_DEFECT";
            Recover("FailureMetadata", () => evidence.Write("supervisor-failure.json", new
            {
                RunId = runId, Outcome = outcome, Classification = classification, Error = exception.ToString(),
                WorkerResultsPreserved = canPublishResults, OriginalResultsNotOverwritten = !canPublishResults,
                RecoveryErrors = recoveryErrors.ToArray(), TimestampUtc = DateTimeOffset.UtcNow
            }));
            if (fatal != null)
                new FatalExceptionBoundary().Handle(fatal, "AutoQA.Supervisor", StopOwnedProcesses, Environment.Exit);
            if (!canPublishResults) return EvidenceBundle.ExitCode(outcome == "BLOCKED" ? "BLOCKED" : "FAIL");
            int exit = 2;
            Recover("PublishFailure", () =>
            {
                evidence.Add("Supervisor", outcome, classification, "Bounded contained worker; latest checkpoint retained", exception.ToString(), evidence: worker == null
                    ? ["supervisor-failure.json"] : ["supervisor-failure.json", "worker-results-before-supervisor.json"]);
                if (recoveryErrors.Count > 0) evidence.Add("SupervisorRecovery", "FAIL", "HARNESS_DEFECT", "All failure evidence retained", JsonSerializer.Serialize(recoveryErrors));
                exit = evidence.Finish();
            });
            if (fatal != null)
                new FatalExceptionBoundary().Handle(fatal, "AutoQA.Supervisor.Recovery", StopOwnedProcesses, Environment.Exit);
            return exit;
        }
        finally
        {
            owned?.Dispose();
            if (worker != null && !worker.HasExited) { worker.Kill(entireProcessTree: true); worker.WaitForExit(3000); }
            monitor?.Dispose();
            worker?.Dispose();
            supervisorCapture?.Dispose();
            Logger.Shutdown();
        }
    }

    private static int Worker(Options options)
    {
        if (options.RunDirectory == null) return 2;
        HarnessLog.Initialize(options.RunDirectory, "worker", Path.GetFileName(options.RunDirectory), options.CaseId);
        string gate = Path.Combine(options.RunDirectory, "worker-gate");
        var timer = Stopwatch.StartNew();
        while (!File.Exists(gate) && timer.Elapsed.TotalSeconds < 10) Thread.Sleep(50);
        if (!File.Exists(gate) || File.ReadAllText(gate) != Environment.ProcessId.ToString()) return 2;
        using (var supervision = JsonDocument.Parse(File.ReadAllText(Path.Combine(options.RunDirectory, "supervisor.json"))))
            RunDeadline.Current = supervision.RootElement.GetProperty("DeadlineUtc").GetDateTimeOffset();
        var result = JsonSerializer.Deserialize<RunResult>(File.ReadAllText(Path.Combine(options.RunDirectory, "results.json")), EvidenceBundle.Json)!;
        var evidence = new EvidenceBundle(options.RunDirectory, result);
        if (options.SelfCheckWatchdog) Thread.Sleep(Timeout.Infinite);
        try
        {
            if (options.Mode == "ReviewOnly")
            {
                if (options.SelfCheck == null)
                {
                    var app = FrozenPayload.Verify(Path.GetDirectoryName(options.AppPath!)!);
                    var probe = FrozenPayload.Verify(AppContext.BaseDirectory);
                    result.AppManifestSHA256 = app.ManifestSHA256;
                    result.ProbeManifestSHA256 = probe.ManifestSHA256;
                    evidence.Write("payload-before.json", new { result.RunId, App = app, Probe = probe });
                    evidence.Add("PayloadBefore", "PASS", "NONE", "Verified frozen helper and executor", "No business application launched", 0, "payload-before.json");
                }
                return ReviewWorker.Run(evidence, options);
            }
            if (options.SelfCheck != null) return HarnessSelfCheck.Run(options.SelfCheck, evidence, options);
            return options.Mode == "UiaSemantic" ? new SemanticWorkflow(evidence, options).Run()
                : NativeAcceptance.IsCase(options.Mode, options.CaseId) ? new NativeWorkflow(evidence, options).Run() : new Probe(evidence, options).Run();
        }
        catch (Exception exception)
        {
            HarnessLog.ErrorOnce(exception, "HARNESS_WORKER");
            evidence.Add("Worker", "FAIL", "HARNESS_DEFECT", "Exception recorded", exception.ToString());
            if (!HarnessLog.Operational(exception)) HarnessLog.Terminate(exception, options.RunDirectory, "Worker");
            return evidence.Finish();
        }
    }
}
