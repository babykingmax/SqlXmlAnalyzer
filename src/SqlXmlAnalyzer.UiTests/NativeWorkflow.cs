using System.Diagnostics;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;

namespace SqlXmlAnalyzer.UiTests;

// Uses the same evidence, watchdog, immutable payload and UIA locator policies as semantic workflows.
// All user actions below use Win32 input. UIA patterns are read-only observations.
public sealed partial class NativeWorkflow(EvidenceBundle evidence, Options options)
{
    private Process? _app;
    private UIA3Automation _uia = null!;
    private AutomationElement _window = null!;
    private CaptureIdentity _identity = null!;
    private NativeExpected _expected = null!;
    private UiExpected _originalExpected = null!;
    private string _fixtureRoot = "", _sample = "";
    private bool _plan;
    private string? _fixtureManifestHash;
    private int _sequence;
    private sealed class StopWorkflow : Exception;

    public int Run()
    {
        using var lease = new Mutex(false, @"Local\SqlXmlAnalyzer.AutoQA.NativeInput");
        bool held;
        try { held = lease.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
        if (!held) { evidence.Add("Validation", "BLOCKED", "ENVIRONMENT", "Exclusive desktop", "Session already in use"); return evidence.Finish(); }
        try
        {
            Step("Validation", "Independent frozen fixture manifest and expected", () =>
            {
                Validation.Fixtures(options.FixtureSet ?? throw new ArgumentException("Native cases require --fixtures"));
                _fixtureManifestHash = EvidenceBundle.Hash(options.FixtureSet!);
                _fixtureRoot = Path.GetDirectoryName(options.FixtureSet)!;
                _expected = JsonSerializer.Deserialize<NativeExpected>(File.ReadAllText(Sample("native-expected.json")))!;
                _originalExpected = UiExpected.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures/ui-expected.json"));
                return new { FixtureManifest = options.FixtureSet, SHA256 = EvidenceBundle.Hash(options.FixtureSet!), ExpectedSHA256 = EvidenceBundle.Hash(Sample("native-expected.json")) };
            });
            Step("PayloadBefore", "Exact immutable app and executor", () =>
            {
                var app = FrozenPayload.Verify(Path.GetDirectoryName(options.AppPath!)!); var probe = FrozenPayload.Verify(AppContext.BaseDirectory);
                evidence.Result.AppManifestSHA256 = app.ManifestSHA256; evidence.Result.ProbeManifestSHA256 = probe.ManifestSHA256;
                evidence.Write("payload-before.json", new { evidence.Result.RunId, App = app, Probe = probe });
                evidence.Write("manifest.json", new { evidence.Result.RunId, options.CaseId, App = app, Probe = probe, options.FixtureSet, options.ConfigurationId, InteractionMode = "NATIVE_INPUT" });
                return new { App = app, Probe = probe };
            });
            Step("M0Gate", "Same app/executor M0 real input and state/frame evidence", () => NativeAcceptance.Gate(options.EvidencePath, evidence.Result.AppManifestSHA256!, evidence.Result.ProbeManifestSHA256!));
            Step("Isolation", "Private empty data and temp", () =>
            {
                foreach (string dir in new[] { "app-state", "temp" }) Directory.CreateDirectory(Path.Combine(evidence.DirectoryPath, dir));
                return "Per-run private configuration; shared preferences untouched";
            });
            Step("DesktopPreflight", "Accessible active input desktop before app launch", () =>
            {
                var environment = NativeDesktop.ObserveEnvironment(); evidence.Write("environment.json", environment);
                using var worker = Process.GetCurrentProcess();
                evidence.Write("environment-preflight.json", new { evidence.Result.RunId, evidence.Result.AppManifestSHA256,
                    evidence.Result.ProbeManifestSHA256, WorkerStartTicks = worker.StartTime.ToUniversalTime().Ticks, Environment = environment });
                DesktopPreflight.Require((DesktopObservation)environment["DesktopObservation"]!); return environment;
            });
            Step("Launch", "Launch exact owned app", () =>
            {
                var start = new ProcessStartInfo(options.AppPath!) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(options.AppPath)!, RedirectStandardOutput = true, RedirectStandardError = true };
                start.Environment["SQLXMLANALYZER_DATA_ROOT"] = Path.Combine(evidence.DirectoryPath, "app-state");
                start.Environment["TEMP"] = start.Environment["TMP"] = Path.Combine(evidence.DirectoryPath, "temp");
                _app = Process.Start(start) ?? throw new InvalidOperationException("Process launch failed");
                _app.OutputDataReceived += (_, e) => { if (e.Data != null) File.AppendAllText(Path.Combine(evidence.DirectoryPath, "logs/app.stdout.txt"), e.Data + Environment.NewLine); };
                _app.ErrorDataReceived += (_, e) => { if (e.Data != null) File.AppendAllText(Path.Combine(evidence.DirectoryPath, "logs/app.stderr.txt"), e.Data + Environment.NewLine); };
                _app.BeginOutputReadLine(); _app.BeginErrorReadLine();
                var owned = new { _app.Id, StartUtc = _app.StartTime.ToUniversalTime(), options.AppPath }; evidence.Write("owned-app.json", owned); return owned;
            });
            Step("UIARead", "One owned top-level window", () =>
            {
                Wait("MainWindow", () => { _app!.Refresh(); return !_app.HasExited && _app.MainWindowHandle != 0; });
                _identity = WindowFrameCapture.Identity(_app!.MainWindowHandle, _app.Id);
                _uia = new UIA3Automation(); _window = _uia.FromHandle((nint)_identity.Hwnd); Dump("initial"); return Describe(_window);
            });
            Step("Foreground", "Actual foreground and focus ownership", () =>
            {
                NativeDesktop.ShowWindow((nint)_identity.Hwnd, 9); NativeDesktop.SetForegroundWindow((nint)_identity.Hwnd);
                Wait("Foreground", () => NativeDesktop.GetForegroundWindow().ToInt64() == _identity.Hwnd);
                NativeDesktop.RequireForeground((nint)_identity.Hwnd, _identity.ProcessId); return NativeDesktop.InputContext((nint)_identity.Hwnd);
            });
            Step("Configuration", "Requested physical configuration equals observations", Configure);
            switch (options.CaseId)
            {
                case "M1-DeadlockIdentity": DeadlockIdentity(); break;
                case "M1-DeadlockInteraction": DeadlockInteraction(); break;
                case "M1-AsyncStates": AsyncStates(); break;
                case "M1-PlanNavigation": PlanNavigation(); break;
                case "M1-Matrix-Plan": Matrix(plan: true); break;
                case "M1-Matrix-Deadlock": Matrix(plan: false); break;
                default: throw new ArgumentException("Unknown native case");
            }
            string workflow = EvidenceBundle.Aggregate(evidence.Result.Steps.Where(s => NativeAcceptance.Requirements(options.CaseId).Contains(s.Step)), NativeAcceptance.Requirements(options.CaseId));
            evidence.Add("Workflow", workflow, workflow == "PASS" ? "NONE" : "UNCONFIRMED", "All required native steps and subchecks completed in this run", "Current-run requirements aggregate; unobservable handler count remains evidence insufficient");
            Step("WindowFrameCapture", "Fresh final target HWND frame", () => Frame("final"));
            evidence.Add("VisualReview", "NEEDS_REVIEW", "UNCONFIRMED", "Reviewer verifies readability, clipping and focus", "Images captured; no approved baseline or human judgment invented", evidence: ["screenshots"]);
        }
        catch (StopWorkflow) { }
        finally
        {
            if (_fixtureManifestHash != null)
            {
                try
                {
                    using var deadline = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, "FixturesAfter");
                    StepDeadline.ThrowIfExpired();
                    Validation.RequireHash(options.FixtureSet!, _fixtureManifestHash); Validation.Fixtures(options.FixtureSet!);
                    deadline.Complete();
                    evidence.Add("FixturesAfter", "PASS", "NONE", "Independent fixtures and expected unchanged", _fixtureManifestHash);
                }
                catch (Exception error)
                {
                    HarnessLog.ErrorOnce(error, "NATIVE_FIXTURES_AFTER");
                    if (!HarnessLog.Operational(error)) HarnessLog.Terminate(error, evidence.DirectoryPath, "FixturesAfter");
                    evidence.Add("FixturesAfter", error is ProbeIssue issue ? issue.Outcome : "FAIL", "HARNESS_DEFECT", "Independent fixtures unchanged", error.ToString());
                }
            }
            if (_window != null)
            {
                try
                {
                    using var deadline = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, "FinalObservation");
                    StepDeadline.ThrowIfExpired(); Dump("final"); deadline.Complete();
                    evidence.Add("FinalObservation", "PASS", "NONE", "Final owned UIA tree before cleanup", "Actual final tree", evidence: ["uia/final.json"]);
                }
                catch (Exception error)
                {
                    HarnessLog.ErrorOnce(error, "NATIVE_FINAL_OBSERVATION");
                    if (!HarnessLog.Operational(error)) HarnessLog.Terminate(error, evidence.DirectoryPath, "FinalObservation");
                    evidence.Write("uia/final-error.json", new { Error = error.ToString() });
                    evidence.Add("FinalObservation", error is ProbeIssue issue ? issue.Outcome : "FAIL", "UNCONFIRMED", "Final owned UIA tree", error.Message, evidence: ["uia/final-error.json"]);
                }
            }
            try
            {
                using var deadline = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, "Cleanup");
                StepDeadline.ThrowIfExpired();
                if (_app != null && !_app.HasExited) { _app.CloseMainWindow(); if (!_app.WaitForExit(3000)) { _app.Kill(entireProcessTree: true); _app.WaitForExit(3000); } }
                if (_app != null && !_app.HasExited) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "OWNED_PROCESS_SURVIVED_CLEANUP");
                _uia?.Dispose(); _app?.Dispose();
                deadline.Complete();
                evidence.Add("Cleanup", "PASS", "NONE", "Owned process cleanup", _app == null ? "No app launched" : "Owned app exited; supervisor closes job");
            }
            catch (Exception error)
            {
                HarnessLog.ErrorOnce(error, "NATIVE_CLEANUP");
                if (!HarnessLog.Operational(error)) HarnessLog.Terminate(error, evidence.DirectoryPath, "Cleanup");
                evidence.Add("Cleanup", error is ProbeIssue issue ? issue.Outcome : "FAIL", "HARNESS_DEFECT", "Owned process cleanup", error.ToString());
            }
            lease.ReleaseMutex();
        }
        return evidence.Finish();
    }

    private string Sample(string name) => Path.Combine(_fixtureRoot, name);
    private AutomationElement Workspace() => Id(_window, _plan ? "PlanWorkspace" : "DeadlockWorkspace");
    private static string Runtime(AutomationElement e) => string.Join(".", e.Properties.RuntimeId.Value);
    private static object Describe(AutomationElement e) => new { RuntimeId = Runtime(e), e.Name, e.AutomationId, Type = e.ControlType.ToString(), e.IsEnabled, e.IsOffscreen, Bounds = e.BoundingRectangle,
        Selected = e.Patterns.SelectionItem.IsSupported ? (bool?)e.Patterns.SelectionItem.Pattern.IsSelected.Value : null,
        Focused = e.Properties.HasKeyboardFocus.Value };
    private AutomationElement Unique(IEnumerable<AutomationElement> elements, string label)
    {
        var matches = elements.ToArray();
        if (matches.Length != 1) throw new ProbeIssue("FAIL", "UNCONFIRMED", $"NATIVE_LOCATOR {(matches.Length == 0 ? "ZERO" : "AMBIGUOUS")}: {label}; count={matches.Length}");
        var value = matches.Single();
        if (value.Properties.ProcessId.Value != _identity.ProcessId) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "NATIVE_LOCATOR_WRONG_PROCESS");
        return value;
    }
    private AutomationElement Id(AutomationElement root, string id) => Unique(root.FindAllDescendants(cf => cf.ByAutomationId(id)), "id=" + id);
    private bool Visible(string id)
    {
        var matches = Workspace().FindAllDescendants(cf => cf.ByAutomationId(id));
        if (matches.Length > 1) throw new ProbeIssue("FAIL", "UNCONFIRMED", "AMBIGUOUS_VISIBLE_CONTROL " + id);
        return matches.Length == 1 && !matches.Single().IsOffscreen;
    }
    private AutomationElement Name(AutomationElement root, string name, ControlType? type = null) => Unique(root.FindAllDescendants(cf => cf.ByName(name)).Where(e => type == null || e.ControlType == type), "name=" + name);
    private static string Read(AutomationElement e) => e.Patterns.Value.IsSupported ? e.Patterns.Value.Pattern.Value.Value
        : e.Patterns.Text.IsSupported ? e.Patterns.Text.Pattern.DocumentRange.GetText(-1) : throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "NATIVE_READER_PATTERN_MISSING");
    private void RecordAction(string phase, object value)
    {
        evidence.Write($"uia/action-{_sequence:000}-{phase}.json", value);
        if (phase == "after-send") ObserveAsyncState("input-delivered-" + _sequence);
    }
    private void Click(AutomationElement e, CaptureIdentity? target = null, bool expectedWindowTransition = false)
    {
        SemanticLocator.Ready(e.Properties.ProcessId.Value, _identity.ProcessId, e.IsEnabled, e.IsOffscreen);
        _sequence++; RecordAction("target", Describe(e)); NativeDesktop.Click(target ?? _identity, e.BoundingRectangle, RecordAction, expectedWindowTransition, BoundsAtDelivery(e));
    }
    private Func<Rectangle> BoundsAtDelivery(AutomationElement element)
    {
        string runtime = Runtime(element);
        var before = element.BoundingRectangle;
        return () =>
        {
            SemanticLocator.Ready(element.Properties.ProcessId.Value, _identity.ProcessId, element.IsEnabled, element.IsOffscreen);
            if (Runtime(element) != runtime || element.BoundingRectangle != before)
                throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "INPUT_TARGET_REBUILT_OR_MOVED; no guess after isolation wait");
            return element.BoundingRectangle;
        };
    }
    private void Keys(params ushort[] keys) { _sequence++; NativeDesktop.Keys(_identity, keys, RecordAction); }
    private void Select(AutomationElement e)
    {
        if (!e.Patterns.SelectionItem.IsSupported) throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "NATIVE_SELECTION_PATTERN_MISSING");
        Click(e); Wait("Selected", () => e.Patterns.SelectionItem.Pattern.IsSelected.Value);
    }
    private void Tab(string name, AutomationElement? parent = null) => Select(Name(parent ?? Workspace(), name, ControlType.TabItem));
    private void Wait(string target, Func<bool> observe)
    {
        var watch = Stopwatch.StartNew(); var end = RunDeadline.Within(TimeSpan.FromSeconds(options.StepTimeoutSeconds));
        while (DateTimeOffset.UtcNow < end)
        {
            bool matched = observe();
            ObserveAsyncState("wait-" + target);
            File.AppendAllText(Path.Combine(evidence.DirectoryPath, "logs/native-waits.jsonl"), JsonSerializer.Serialize(new { Target = target, Matched = matched, ElapsedMs = watch.ElapsedMilliseconds, Utc = DateTimeOffset.UtcNow }) + Environment.NewLine);
            StepDeadline.ThrowIfExpired();
            if (matched) return; Thread.Sleep(100);
        }
        throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "NATIVE_WAIT_EXPIRED: " + target);
    }
    private void Step(string id, string expected, Func<object> action)
    {
        var watch = Stopwatch.StartNew(); HarnessLog.Event(LogLevel.Debug, "NATIVE_STEP_START", "Step=" + id);
        try
        {
            using var deadline = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, id);
            var actual = action();
            deadline.Complete();
            string outcome = NativeSubchecks.Required(id).Length > 0 ? NativeSubchecks.Outcome(evidence.Result, id) : "PASS";
            evidence.Add(id, outcome, outcome == "PASS" ? "NONE" : "UNCONFIRMED", expected, JsonSerializer.Serialize(actual, EvidenceBundle.Json), watch.Elapsed.TotalMilliseconds, "uia");
        }
        catch (Exception error)
        {
            HarnessLog.ErrorOnce(error, "NATIVE_STEP_" + id);
            evidence.Add(id, error is ProbeIssue p ? p.Outcome : "FAIL", error is ProbeIssue issue ? issue.Classification : "UNCONFIRMED", expected, error.ToString(), watch.Elapsed.TotalMilliseconds);
            if (!HarnessLog.Operational(error)) HarnessLog.Terminate(error, evidence.DirectoryPath, id);
            throw new StopWorkflow();
        }
    }
    private void Requirement(string id, Action actions)
    {
        var watch = Stopwatch.StartNew();
        try { actions(); }
        finally
        {
            string outcome = NativeSubchecks.Outcome(evidence.Result, id);
            evidence.Add(id, outcome, outcome == "PASS" ? "NONE" : "UNCONFIRMED", "All fixed required observations in this run",
                JsonSerializer.Serialize(evidence.Result.Subchecks.Where(s => s.Requirement == id), EvidenceBundle.Json), watch.Elapsed.TotalMilliseconds, "subchecks.json");
        }
    }
    private void Leaf(string requirement, string item, string expected, Func<object> observe)
    {
        string id = requirement + "/" + item;
        using var deadline = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, id);
        try
        {
            object actual = observe(); deadline.Complete();
            Subcheck(requirement, item, expected, actual);
        }
        catch (Exception error)
        {
            Exception failure = error;
            if (error is ProbeIssue { Outcome: "NEEDS_REVIEW" })
            {
                try
                {
                    StepDeadline.ThrowIfExpired();
                    NativeDesktop.RequireForeground((nint)_identity.Hwnd, _identity.ProcessId);
                    deadline.Complete();
                }
                catch (Exception safetyError) { failure = safetyError; }
            }
            HarnessLog.ErrorOnce(failure, "NATIVE_LEAF_" + id);
            if (!HarnessLog.Operational(failure)) HarnessLog.Terminate(failure, evidence.DirectoryPath, id);
            var issue = failure as ProbeIssue;
            Subcheck(requirement, item, expected, issue?.Outcome == "NEEDS_REVIEW" ? "NOT_OBSERVABLE" : failure.Message,
                issue?.Outcome ?? "FAIL", issue?.Outcome == "NEEDS_REVIEW" ? "EVIDENCE_INSUFFICIENT: " + failure.Message : failure.Message);
            // Only explicit inability to observe can continue; input/ownership/timeout failures stop.
            if (issue?.Outcome != "NEEDS_REVIEW") throw new StopWorkflow();
        }
    }
    private static object Unobservable(string reason) => throw new ProbeIssue("NEEDS_REVIEW", "UNCONFIRMED", reason);
    private void Subcheck(string requirement, string item, string expected, object actual,
        string outcome = "PASS", string reason = "OBSERVED", params string[] paths)
    {
        string observationPath = $"uia/check-{requirement}-{item}.json";
        var observation = new NativeSubcheck(evidence.Result.RunId, evidence.Result.AppManifestSHA256, evidence.Result.ProbeManifestSHA256,
            requirement, item, expected, actual is string text ? text : JsonSerializer.Serialize(actual, EvidenceBundle.Json), outcome, reason,
            DateTimeOffset.UtcNow, paths.Append(observationPath).Distinct(StringComparer.Ordinal).ToArray());
        evidence.Write(observationPath, observation);
        evidence.Result.Subchecks.Add(observation);
        evidence.Write("subchecks.json", evidence.Result.Subchecks); evidence.Checkpoint();
    }
    private object Frame(string name)
    {
        string path = Path.Combine(evidence.DirectoryPath, "screenshots", $"{++_sequence:000}-{name}.png");
        string deadlinePath = Path.Combine(evidence.DirectoryPath, "capture-deadline.json");
        evidence.Write("capture-deadline.json", new CaptureDeadline(evidence.Result.RunId, name, DateTimeOffset.UtcNow, RunDeadline.Within(TimeSpan.FromSeconds(12))));
        long operationTicks = WindowFrameCapture.QpcTicks();
        var attempt = CaptureEvidenceStore.Begin(evidence, path, WindowFrameCapture.Kind, _identity, operationTicks);
        try
        {
            var before = CaptureState();
            var result = WindowFrameCapture.Capture((nint)_identity.Hwnd, _identity.ProcessId, path, operationTicks);
            var after = CaptureState();
            CaptureEvidenceStore.Complete(evidence, attempt, result, new { Before = before, After = after, ActionSequence = _sequence,
                RenderedState = "NEEDS_REVIEW; QPC freshness alone does not prove rendering" }, DisplayColor.Observe().ColorState);
            return result;
        }
        catch (Exception error) { CaptureEvidenceStore.Fail(evidence, attempt, error); throw; }
        finally { File.Delete(deadlinePath); }
    }
    private object CaptureState()
    {
        var identity = WindowFrameCapture.Identity((nint)_identity.Hwnd, _identity.ProcessId);
        if (identity != _identity) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "NATIVE_CAPTURE_IDENTITY_CHANGED");
        var records = new List<object>(); var queue = new Queue<AutomationElement>(); queue.Enqueue(_window);
        while (queue.Count > 0 && records.Count < 1200)
        { StepDeadline.ThrowIfExpired(); var node = queue.Dequeue(); records.Add(Describe(node)); foreach (var child in node.FindAllChildren()) queue.Enqueue(child); }
        return new { evidence.Result.RunId, evidence.Result.AppManifestSHA256, evidence.Result.ProbeManifestSHA256,
            Identity = identity, ObservedUtc = DateTimeOffset.UtcNow, QpcTicks = WindowFrameCapture.QpcTicks(),
            Foreground = NativeDesktop.InputContext((nint)_identity.Hwnd), Nodes = records, Truncated = queue.Count > 0 };
    }
    private void Dump(string name)
    {
        var records = new List<object>(); var queue = new Queue<AutomationElement>(); queue.Enqueue(_window);
        while (queue.Count > 0 && records.Count < 1200)
        { StepDeadline.ThrowIfExpired(); var node = queue.Dequeue(); records.Add(Describe(node)); foreach (var child in node.FindAllChildren()) queue.Enqueue(child); }
        evidence.Write("uia/" + name + ".json", records);
    }
    private object Configure()
    {
        var config = options.ConfigurationId == null ? null : DisplayConfiguration.Parse(options.ConfigurationId);
        if (config != null)
        {
            var screen = Screen.FromHandle((nint)_identity.Hwnd);
            if (screen.WorkingArea.Width < config.Width || screen.WorkingArea.Height < config.Height)
                throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "DISPLAY_WORKAREA_TOO_SMALL; no equivalent-DIP substitution");
            if (NativeDesktop.GetDpiForWindow((nint)_identity.Hwnd) * 100 != config.Scale * 96)
                throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "DISPLAY_MANUAL_SCALE_REQUIRED: " + config.Scale);
            if (!NativeDesktop.SetWindowPos((nint)_identity.Hwnd, 0, screen.WorkingArea.X, screen.WorkingArea.Y, config.Width, config.Height, 0x0004))
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            var theme = Name(_window, "切换深色或浅色主题");
            var desired = config.Theme == "Dark" ? ToggleState.On : ToggleState.Off;
            if (theme.Patterns.Toggle.Pattern.ToggleState.Value != desired) Click(theme);
            Wait("Theme", () => Name(_window, "切换深色或浅色主题").Patterns.Toggle.Pattern.ToggleState.Value == desired);
        }
        if (!NativeDesktop.GetWindowRect((nint)_identity.Hwnd, out var rect)) throw new System.ComponentModel.Win32Exception();
        string actualTheme = Name(_window, "切换深色或浅色主题").Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.On ? "Dark" : "Light";
        config?.Verify(rect.Rectangle.Width, rect.Rectangle.Height, NativeDesktop.GetDpiForWindow((nint)_identity.Hwnd), actualTheme);
        var observed = new { Requested = config, Metrics = NativeDesktop.WindowMetrics((nint)_identity.Hwnd),
            Screen = new { Screen.FromHandle((nint)_identity.Hwnd).Bounds, Screen.FromHandle((nint)_identity.Hwnd).WorkingArea },
            Theme = actualTheme, DisplayColor = DisplayColor.Observe(), HdrFidelity = "NOT_RUN; SDR acceptance only" };
        evidence.Result.DisplayObservation = observed; evidence.Write("display.json", observed); return observed;
    }
    private void Import(string name, bool plan, bool report = true, bool waitForCompletion = true)
    {
        object ImportFile()
        {
            _plan = plan; _sample = Sample(name);
            Click(Id(Id(_window, "NavigationRail"), plan ? "OpenPlan" : "OpenDeadlock"), expectedWindowTransition: true);
            AutomationElement? dialog = null;
            Wait("Owned file dialog", () =>
            {
                var dialogs = _uia.GetDesktop().FindAllChildren(cf => cf.ByProcessId(_identity.ProcessId).And(cf.ByClassName("#32770")));
                if (dialogs.Length == 0) dialogs = _window.FindAllDescendants(cf => cf.ByClassName("#32770"));
                if (dialogs.Length == 0) return false; dialog = Unique(dialogs, "owned file dialog"); return true;
            });
            var dialogIdentity = WindowFrameCapture.Identity(dialog!.Properties.NativeWindowHandle.Value, _identity.ProcessId);
            var edit = Unique(dialog.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit)).Where(e => e.AutomationId is "1001" or "1148"), "filename");
            Click(edit, dialogIdentity); _sequence++; NativeDesktop.Keys(dialogIdentity, [17, 65], RecordAction);
            _sequence++; NativeDesktop.TypeText(dialogIdentity, _sample, RecordAction);
            Wait("Filename text", () => Read(edit) == _sample); Click(Id(dialog, "1"), dialogIdentity, expectedWindowTransition: true);
            Wait("File dialog closed", () => _uia.GetDesktop().FindAllChildren(cf => cf.ByProcessId(_identity.ProcessId).And(cf.ByClassName("#32770"))).Length == 0);
            Wait("Import returns foreground to owned main window", () => NativeDesktop.GetForegroundWindow().ToInt64() == _identity.Hwnd);
            NativeDesktop.RequireForeground((nint)_identity.Hwnd, _identity.ProcessId);
            return new { File = name, SHA256 = EvidenceBundle.Hash(_sample), Input = "Native keyboard/mouse; UIA reads only" };
        }
        if (report) Step("Import", "Actual file import using native input", ImportFile); else ImportFile();
        object Loaded()
        {
            Wait("Workspace ready", () => _window.FindAllDescendants(cf => cf.ByAutomationId(plan ? "StatementSelector" : "DeadlockProcessesList")).Any(e => !e.IsOffscreen));
            if (waitForCompletion)
                Wait("Operation settled", () => !Name(_window, "取消当前分析", ControlType.Button).IsEnabled);
            Dump("loaded-" + (++_sequence)); return Describe(Workspace());
        }
        if (report) Step("Load", "Actual imported workspace appears", Loaded); else Loaded();
    }
}
