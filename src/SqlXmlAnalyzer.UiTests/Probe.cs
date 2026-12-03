using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;

namespace SqlXmlAnalyzer.UiTests;

public sealed class Probe(EvidenceBundle evidence, Options options)
{
    private sealed class StopProbe : Exception;
    private Dictionary<string, object?> _environment = new();
    private Process? _app;
    private AutomationElement? _window;
    private nint _handle;
    private UIA3Automation? _automation;

    public int Run()
    {
        using var desktopLease = new Mutex(false, @"Local\SqlXmlAnalyzer.AutoQA.NativeInput");
        bool acquired;
        try { acquired = desktopLease.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
        {
            evidence.Add("Validation", "BLOCKED", "ENVIRONMENT", "Exclusive serial desktop executor", "Another AutoQA runner occupies this session");
            return evidence.Finish();
        }
        UIA3Automation? automation = null;
        try
        {
            if (!Step("Validation", "Existing SqlXmlAnalyzer EXE and required matching resources", ValidateApp)) throw new StopProbe();
            if (!Step("PayloadBefore", "Complete frozen application and probe manifests match before launch", () =>
            {
                var verified = new { evidence.Result.RunId, App = FrozenPayload.Verify(Path.GetDirectoryName(options.AppPath!)!), Probe = FrozenPayload.Verify(AppContext.BaseDirectory) };
                evidence.Result.AppManifestSHA256 = verified.App.ManifestSHA256;
                evidence.Result.ProbeManifestSHA256 = verified.Probe.ManifestSHA256;
                evidence.Write("payload-before.json", verified);
                return verified;
            })) throw new StopProbe();
            if (!Step("Isolation", "Dedicated empty data and temp directories; application supports override", ConfigureIsolation)) throw new StopProbe();
            if (!Step("DesktopPreflight", "Current input desktop permits native observation before app launch", () =>
            {
                _environment = NativeDesktop.ObserveEnvironment();
                evidence.Write("environment-preflight.json", new { evidence.Result.RunId, evidence.Result.AppManifestSHA256,
                    evidence.Result.ProbeManifestSHA256, WorkerStartTicks = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks, Environment = _environment });
                evidence.Write("environment.json", _environment);
                DesktopPreflight.Require((DesktopObservation)_environment["DesktopObservation"]!);
                return _environment;
            })) throw new StopProbe();
            if (!Step("Launch", "Start exact app path and record owned PID", () =>
            {
                _environment = NativeDesktop.ObserveEnvironment();
                evidence.Write("environment.json", _environment);
                var info = new ProcessStartInfo(options.AppPath!) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(options.AppPath)!, RedirectStandardError = true, RedirectStandardOutput = true };
                info.Environment["SQLXMLANALYZER_DATA_ROOT"] = Path.Combine(evidence.DirectoryPath, "app-state");
                info.Environment["TEMP"] = info.Environment["TMP"] = Path.Combine(evidence.DirectoryPath, "temp");
                _app = Process.Start(info) ?? throw new InvalidOperationException("Process.Start returned null");
                // Async reads avoid application logging filling a redirected pipe.
                _app.OutputDataReceived += (_, e) => AppendLog("app.stdout.txt", e.Data);
                _app.ErrorDataReceived += (_, e) => AppendLog("app.stderr.txt", e.Data);
                _app.BeginOutputReadLine(); _app.BeginErrorReadLine();
                var identity = new { _app.Id, _app.SessionId, StartUtc = _app.StartTime.ToUniversalTime(), Path = options.AppPath, Integrity = NativeDesktop.Integrity(_app) };
                evidence.Write("owned-app.json", identity);
                return identity;
            })) throw new StopProbe();

            bool readable = Step("UIARead", "Owned main window with unique production theme toggle and readable state", () =>
            {
                Wait(() => { _app!.Refresh(); if (_app.HasExited) throw new ProbeIssue("FAIL", "UNCONFIRMED", $"App exited before main window, code={_app.ExitCode}"); _handle = _app.MainWindowHandle; return _handle != 0; }, "Main window handle");
                NativeDesktop.GetWindowThreadProcessId(_handle, out uint pid);
                if (pid != _app!.Id) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Window does not belong to launched PID");
                automation = new UIA3Automation();
                _automation = automation;
                _window = automation.FromHandle(_handle);
                Wait(() => _window.FindAllDescendants(cf => cf.ByName("切换深色或浅色主题")).Length == 1, "Unique theme control");
                var control = ThemeControl();
                var state = control.Patterns.Toggle.Pattern.ToggleState.Value;
                DumpTree("before.json");
                _environment["Window"] = NativeDesktop.WindowMetrics(_handle);
                _environment["Theme"] = new { ProductionToggleState = state.ToString(), Source = "Real theme toggle UIA TogglePattern; no replacement resources" };
                evidence.Write("environment.json", _environment);
                return new { WindowName = _window.Name, ProcessId = pid, Control = Describe(control), ToggleState = state.ToString(), InvokeUsed = false };
            });
            if (!readable) throw new StopProbe();

            bool foreground = Step("Foreground", "Input desktop accessible; target is actual foreground window", () =>
            {
                NativeDesktop.RequireInputDesktop();
                NativeDesktop.ShowWindow(_handle, 9);
                bool requested = NativeDesktop.SetForegroundWindow(_handle);
                Wait(() => NativeDesktop.GetForegroundWindow() == _handle, "Foreground activation", environmentTimeout: true);
                NativeDesktop.RequireForeground(_handle, _app!.Id);
                return new { SetForegroundWindowReturned = requested, ActualForeground = _handle.ToInt64() };
            });
            if (!foreground)
            {
                evidence.Add("NativeInput", "BLOCKED", "ENVIRONMENT", "Native click changes ToggleState", "Foreground/input desktop prerequisite failed; no input sent");
                evidence.Add("DesktopPixelCapture", "BLOCKED", "ENVIRONMENT", "Current unobscured target window pixels", "Foreground/input desktop prerequisite failed; no desktop screenshot captured");
                Step("WindowFrameCapture", "Independently attempt HWND capture even when native input is unavailable", () =>
                {
                    var frame = Capture("window-input-blocked.png", true, WindowFrameCapture.QpcTicks());
                    evidence.Write("screenshots/window-input-blocked-evidence.json", frame);
                    throw new ProbeIssue("NEEDS_REVIEW", "ENVIRONMENT", "HWND frame saved, but native input/state transition was not executed; cannot establish ReadyForM1Ui. " + JsonSerializer.Serialize(frame));
                });
                throw new StopProbe();
            }

            object? beforeCapture = null;
            Exception? captureError = null;
            try
            {
                using var deadline = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, "CaptureDesktopBefore");
                beforeCapture = Capture("before.png");
                evidence.Write("screenshots/before-capture.json", beforeCapture);
                deadline.Complete();
            }
            catch (Exception exception) when (HarnessLog.Operational(exception)) { captureError = exception; }

            object? beforeWindow = null;
            Exception? windowError = null;
            try
            {
                using var deadline = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, "CaptureWindowBefore");
                beforeWindow = Capture("window-before.png", true, WindowFrameCapture.QpcTicks());
                deadline.Complete();
            }
            catch (Exception exception) when (HarnessLog.Operational(exception)) { windowError = exception; }
            ToggleState beforeState = ToggleState.Indeterminate, expectedState = ToggleState.Indeterminate;
            object? action = null;

            bool input = Step("NativeInput", "Win32 SendInput click changes the real production theme ToggleState exactly once", () =>
            {
                var control = ThemeControl();
                if (control.IsOffscreen || !control.IsEnabled)
                    throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "Theme control is offscreen or disabled; M0 does not guess coordinates");
                var before = control.Patterns.Toggle.Pattern.ToggleState.Value;
                if (before == ToggleState.Indeterminate) throw new ProbeIssue("FAIL", "UNCONFIRMED", "Unexpected indeterminate theme state");
                var expected = before == ToggleState.On ? ToggleState.Off : ToggleState.On;
                beforeState = before; expectedState = expected;
                ObserveInput("before-input", expected.ToString());
                evidence.Write("uia/input-intent.json", new { evidence.Result.RunId, evidence.Result.AppManifestSHA256, evidence.Result.ProbeManifestSHA256, TargetPid = _app!.Id, TargetHwnd = _handle.ToInt64(), Before = before.ToString(), Expected = expected.ToString(), Control = Describe(control), ControlRuntimeId = control.Properties.RuntimeId.Value, QpcTicks = WindowFrameCapture.QpcTicks(), TimestampUtc = DateTimeOffset.UtcNow });
                action = NativeDesktop.Click(_handle, _app!.Id, control.BoundingRectangle,
                    (phase, details) => evidence.Write("uia/" + phase + ".json", new { evidence.Result.RunId, TargetPid = _app.Id, TargetHwnd = _handle.ToInt64(), Details = details }),
                    _app.StartTime.ToUniversalTime().Ticks, () =>
                    {
                        var live = ThemeControl();
                        if (!live.Properties.RuntimeId.Value.SequenceEqual(control.Properties.RuntimeId.Value) || live.BoundingRectangle != control.BoundingRectangle)
                            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "INPUT_THEME_CONTROL_CHANGED");
                        return live.BoundingRectangle;
                    });
                evidence.Write("uia/input-sent.json", new { Action = action, TimestampUtc = DateTimeOffset.UtcNow });
                return new { Before = before.ToString(), Expected = expected.ToString(), Action = action, Scope = "Native input delivery; state assertion is separate", UIAInvoke = false };
            });

            bool state = input && Step("StateAssertion", "Observed theme state equals the inverse of the actual input-before state", () =>
            {
                var expected = expectedState;
                try
                {
                    StateObservation.WaitFor(() => ThemeControl().Patterns.Toggle.Pattern.ToggleState.Value.ToString(),
                        expected.ToString(), RunDeadline.Within(TimeSpan.FromSeconds(options.StepTimeoutSeconds)) - DateTimeOffset.UtcNow, sample =>
                        {
                            AppendLog("state-samples.jsonl", JsonSerializer.Serialize(new { evidence.Result.RunId, TargetPid = _app!.Id, TargetHwnd = _handle.ToInt64(), Sample = sample, Context = NativeDesktop.InputContext(_handle) }));
                        });
                }
                finally
                {
                    // Supplemental observation errors must not hide the primary state assertion.
                    try { ObserveInput("after-input", expected.ToString()); }
                    catch (Exception exception) { AppendLog("observation-errors.txt", exception.ToString()); }
                }
                NativeDesktop.RequireForeground(_handle, _app!.Id);
                DumpTree("after.json");
                _environment["ThemeAfter"] = ThemeControl().Patterns.Toggle.Pattern.ToggleState.Value.ToString();
                evidence.Write("environment.json", _environment);
                evidence.Write("uia/native-action.json", new { evidence.Result.RunId, evidence.Result.AppManifestSHA256, evidence.Result.ProbeManifestSHA256, Before = beforeState.ToString(), Expected = expected.ToString(), Actual = _environment["ThemeAfter"], Action = action, QpcTicks = WindowFrameCapture.QpcTicks(), TimestampUtc = DateTimeOffset.UtcNow });
                return new { Before = beforeState.ToString(), Expected = expected.ToString(), Actual = _environment["ThemeAfter"], Action = action, UIAInvoke = false };
            });

            Step("WindowFrameCapture", "Fresh HWND compositor frames correspond to observed theme transition", () =>
            {
                long operationTicks = WindowFrameCapture.QpcTicks();
                var afterWindow = Capture(state ? "window-after.png" : "window-input-failure.png", true, operationTicks);
                if (windowError != null) throw windowError;
                if (!state) throw new ProbeIssue("NEEDS_REVIEW", "UNCONFIRMED", "Window frame saved but no successful state assertion");
                var comparison = WindowFrameCapture.CompareFrames(Path.Combine(evidence.DirectoryPath, "screenshots/window-before.png"), Path.Combine(evidence.DirectoryPath, "screenshots/window-after.png"));
                var record = new { Before = beforeWindow, After = afterWindow, Comparison = comparison, State = expectedState.ToString(), CaptureKind = WindowFrameCapture.Kind };
                evidence.Write("screenshots/window-transition.json", record);
                return record;
            });

            Step("DesktopPixelCapture", "Separate visible desktop sampling; point hit tests are not composite pixel attribution", () =>
            {
                // Always try to retain the final scene, even when the initial screenshot failed.
                object finalCapture = Capture(state ? "after.png" : "input-failure.png");
                evidence.Write("screenshots/final-capture.json", finalCapture);
                if (captureError != null) throw captureError;
                if (!state)
                {
                    throw new ProbeIssue("NEEDS_REVIEW", "UNCONFIRMED", "Real before/failure screen pixels captured, but no verified input transition; visual freshness/transition needs review");
                }
                // Theme changes are synchronous WPF state updates; wait for a different screen sample, not fixed sleeps.
                string before = Path.Combine(evidence.DirectoryPath, "screenshots", "before.png");
                string after = Path.Combine(evidence.DirectoryPath, "screenshots", "after.png");
                if (EvidenceBundle.Hash(before) == EvidenceBundle.Hash(after))
                    throw new ProbeIssue("NEEDS_REVIEW", "UNCONFIRMED", "UIA state changed but captured pixel hashes are identical; no visual transition verified");
                var record = new { Before = beforeCapture, After = finalCapture, Baseline = "PENDING_APPROVAL", HumanVisualInspection = "NOT_PERFORMED_BY_EXECUTOR" };
                evidence.Write("screenshots/capture.json", record);
                return record;
            });
        }
        catch (StopProbe) { /* Recorded failure determines outcome; never invent downstream evidence. */ }
        finally
        {
            automation?.Dispose();
            Step("Cleanup", "Close only launched instance and owned descendants", () =>
            {
                if (_app == null) return new { Action = "No app was started" };
                int id = _app.Id;
                bool forced = false;
                if (!_app.HasExited)
                {
                    _app.CloseMainWindow();
                    if (!_app.WaitForExit(5000)) { forced = true; _app.Kill(entireProcessTree: true); _app.WaitForExit(3000); }
                }
                bool exited = _app.HasExited;
                _app.Dispose();
                if (!exited) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Owned application cleanup did not complete");
                return new { ProcessId = id, Exited = exited, Forced = forced, RemainingDescendants = "Supervisor job closes on completion" };
            });
            desktopLease.ReleaseMutex();
        }
        return evidence.Finish();
    }

    private bool Step(string name, string expected, Func<object> action)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var deadline = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, name);
            var result = action(); deadline.Complete();
            evidence.Add(name, "PASS", "UNCONFIRMED", expected, JsonSerializer.Serialize(result, EvidenceBundle.Json), watch.Elapsed.TotalMilliseconds);
            return true;
        }
        catch (Exception exception)
        {
            HarnessLog.ErrorOnce(exception, "PROBE_" + name);
            if (!HarnessLog.Operational(exception)) HarnessLog.Terminate(exception, evidence.DirectoryPath, name);
            var issue = exception as ProbeIssue;
            var outcome = issue?.Outcome ?? (exception is UnauthorizedAccessException || exception.HResult == unchecked((int)0x80070005) ? "BLOCKED" : "FAIL");
            var classification = issue?.Classification ?? (outcome == "BLOCKED" ? "ENVIRONMENT" : "UNCONFIRMED");
            AppendLog("exceptions.txt", $"{DateTimeOffset.UtcNow:O} {name}\n{exception}");
            evidence.Add(name, outcome, classification, expected, exception.Message, watch.Elapsed.TotalMilliseconds, "logs/exceptions.txt");
            return false;
        }
    }

    private object ValidateApp()
    {
        if (string.IsNullOrWhiteSpace(options.AppPath) || !File.Exists(options.AppPath)) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "AppPath does not exist");
        if (!Path.GetFileName(options.AppPath).Equals("SqlXmlAnalyzer.exe", StringComparison.OrdinalIgnoreCase)) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "AppPath must identify SqlXmlAnalyzer.exe");
        if (options.ExpectedAppSha256 != null) Validation.RequireHash(options.AppPath, options.ExpectedAppSha256);
        if (options.FixtureSet != null) Validation.Fixtures(options.FixtureSet);
        string root = Path.GetDirectoryName(options.AppPath)!;
        foreach (string name in new[] { "SqlXmlAnalyzer.dll", "SqlXmlAnalyzer.Core.dll", "SqlXmlAnalyzer.runtimeconfig.json", "SqlXmlAnalyzer.deps.json", "RuleConfiguration.json", "CrashHost/SqlXmlAnalyzer.CrashHost.exe" })
            if (!File.Exists(Path.Combine(root, name))) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", $"Required application resource missing: {name}");
        var files = Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "CrashHost"), "*", SearchOption.TopDirectoryOnly))
            .Where(p => new[] { ".exe", ".dll", ".json", ".config" }.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase)).Order().ToArray();
        var manifest = new { RunId = evidence.Result.RunId, AppPath = options.AppPath, CreatedUtc = DateTimeOffset.UtcNow,
            AppFiles = files.Select(p => new { Path = Path.GetRelativePath(root, p), SHA256 = EvidenceBundle.Hash(p), Bytes = new FileInfo(p).Length }).ToArray(),
            HarnessFiles = Directory.EnumerateFiles(AppContext.BaseDirectory, "*", SearchOption.TopDirectoryOnly).Where(p => new[] { ".exe", ".dll", ".json" }.Contains(Path.GetExtension(p)))
                .Select(p => new { Path = Path.GetFileName(p), SHA256 = EvidenceBundle.Hash(p) }).ToArray(),
            FlaUI = "5.0.0", TargetFramework = "net8.0-windows", Fixtures = Array.Empty<string>(), Expected = "Fixed M0 contract: observed theme state toggles; no domain claims", SamplesUploaded = false };
        evidence.Write("manifest.json", manifest);
        return new { FileCount = files.Length, AppSHA256 = EvidenceBundle.Hash(options.AppPath), ResourceScope = "Top-level runtime payload and CrashHost; WPF resources embedded in assembly" };
    }

    private object ConfigureIsolation()
    {
        string core = Path.Combine(Path.GetDirectoryName(options.AppPath!)!, "SqlXmlAnalyzer.Core.dll");
        if (File.ReadAllBytes(core).AsSpan().IndexOf(Encoding.Unicode.GetBytes("SQLXMLANALYZER_DATA_ROOT")) < 0)
            throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "App build lacks explicit isolated data-root support; rebuild current workspace. Refusing to use shared user settings.");
        foreach (var directory in new[] { "app-state", "temp" })
        {
            string path = Path.Combine(evidence.DirectoryPath, directory);
            if (Directory.Exists(path)) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Isolation directory already exists: " + path);
            Directory.CreateDirectory(path);
        }
        return new { DataRoot = Path.Combine(evidence.DirectoryPath, "app-state"), Temp = Path.Combine(evidence.DirectoryPath, "temp"), ExistingUserSettings = "Not read, copied or overwritten", RuleConfiguration = "Read exact application build's configuration" };
    }

    private AutomationElement ThemeControl()
    {
        var matches = _window!.FindAllDescendants(cf => cf.ByName("切换深色或浅色主题"));
        if (matches.Length != 1) throw new ProbeIssue("FAIL", "UNCONFIRMED", $"Expected one theme toggle; actual {matches.Length}");
        return matches[0];
    }

    private object Capture(string name, bool windowFrame = false, long operationTicks = 0)
    {
        if (operationTicks <= 0) operationTicks = WindowFrameCapture.QpcTicks();
        string deadlinePath = Path.Combine(evidence.DirectoryPath, "capture-deadline.json");
        evidence.Write("capture-deadline.json", new CaptureDeadline(evidence.Result.RunId, name, DateTimeOffset.UtcNow, RunDeadline.Within(TimeSpan.FromSeconds(12))));
        AppendLog("capture-attempts.jsonl", JsonSerializer.Serialize(new { evidence.Result.RunId, Name = name, Stage = "START", TimestampUtc = DateTimeOffset.UtcNow }));
        CaptureAttempt? attempt = null;
        try
        {
            var path = Path.Combine(evidence.DirectoryPath, "screenshots", name);
            var identity = WindowFrameCapture.Identity(_handle, _app!.Id);
            var before = CaptureState();
            attempt = CaptureEvidenceStore.Begin(evidence, path, windowFrame ? WindowFrameCapture.Kind : CaptureEvidenceStore.DesktopKind, identity, operationTicks);
            var result = windowFrame ? WindowFrameCapture.Capture(_handle, _app!.Id, path, operationTicks) : NativeDesktop.Capture(_handle, _app!.Id, path);
            var after = CaptureState();
            if (before.Identity != after.Identity || before.ThemeState != after.ThemeState || !before.RuntimeId.SequenceEqual(after.RuntimeId))
                throw new ProbeIssue("FAIL", "UNCONFIRMED", "CAPTURE_STATE_CHANGED_DURING_FRAME");
            StepDeadline.ThrowIfExpired();
            object metadata = windowFrame ? result : new { Capture = result, IdentityAfter = after.Identity };
            CaptureEvidenceStore.Complete(evidence, attempt, metadata, new { Before = before, After = after },
                before.Display.ColorState == after.Display.ColorState ? after.Display.ColorState : "UNKNOWN");
            return result;
        }
        catch (Exception exception)
        {
            if (attempt != null) CaptureEvidenceStore.Fail(evidence, attempt, exception);
            AppendLog("capture-attempts.jsonl", JsonSerializer.Serialize(new { evidence.Result.RunId, Name = name, Stage = "ERROR", TimestampUtc = DateTimeOffset.UtcNow, ExceptionType = exception.GetType().FullName, exception.HResult, exception.Message }));
            throw;
        }
        finally { File.Delete(deadlinePath); }
    }

    private sealed record ThemeSnapshot(CaptureIdentity Identity, string ThemeState, int[] RuntimeId,
        object Control, bool HasKeyboardFocus, int? FocusProcessId, long ForegroundHwnd, object Window,
        ColorQuery Display, DateTimeOffset TimestampUtc);

    private ThemeSnapshot CaptureState()
    {
        var control = ThemeControl();
        var focus = _automation!.FocusedElement();
        return new(WindowFrameCapture.Identity(_handle, _app!.Id), control.Patterns.Toggle.Pattern.ToggleState.Value.ToString(),
            control.Properties.RuntimeId.Value, Describe(control), control.Properties.HasKeyboardFocus.Value,
            focus?.Properties.ProcessId.Value, NativeDesktop.GetForegroundWindow().ToInt64(),
            NativeDesktop.WindowMetrics(_handle), DisplayColor.Observe(), DateTimeOffset.UtcNow);
    }

    private void ObserveInput(string phase, string expected)
    {
        var control = ThemeControl(); // Re-locate; don't retain the control between observations.
        var bounds = control.BoundingRectangle;
        var point = new System.Drawing.Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        var hit = _automation!.FromPoint(point);
        var focus = _automation.FocusedElement();
        object? Owned(AutomationElement? element) => element == null ? null : element.Properties.ProcessId.Value == _app!.Id ? Describe(element) : new { ProcessId = element.Properties.ProcessId.Value, Detail = "Foreign process content not recorded" };
        evidence.Write("uia/" + phase + ".json", new { evidence.Result.RunId, TimestampUtc = DateTimeOffset.UtcNow,
            TargetPid = _app!.Id, TargetHwnd = _handle.ToInt64(), Expected = expected,
            Actual = control.Patterns.Toggle.Pattern.ToggleState.Value.ToString(), Control = Describe(control),
            RuntimeId = control.Properties.RuntimeId.Value, HasKeyboardFocus = control.Properties.HasKeyboardFocus.Value,
            PlannedPointPixels = point, HitElement = Owned(hit), FocusedElement = Owned(focus), Native = NativeDesktop.InputContext(_handle),
            TargetWindow = NativeDesktop.WindowMetrics(_handle), LocalUia = control.FindAllChildren().Select(Describe).ToArray() });
    }

    private static object Describe(AutomationElement element) => new { element.Name, element.AutomationId, Type = element.ControlType.ToString(), element.IsEnabled, element.IsOffscreen, BoundsPixels = element.BoundingRectangle };

    private void DumpTree(string file)
    {
        var nodes = new List<object>();
        var queue = new Queue<(AutomationElement Element, int Depth)>();
        queue.Enqueue((_window!, 0));
        while (queue.Count > 0 && nodes.Count < 1500)
        {
            var (node, depth) = queue.Dequeue();
            nodes.Add(new { Depth = depth, Element = Describe(node) });
            if (depth < 16) foreach (var child in node.FindAllChildren()) queue.Enqueue((child, depth + 1));
        }
        evidence.Write("uia/" + file, new { TimestampUtc = DateTimeOffset.UtcNow, TargetPid = _app!.Id, Truncated = queue.Count > 0, Nodes = nodes });
    }

    private void Wait(Func<bool> condition, string description, bool environmentTimeout = false)
    {
        var end = RunDeadline.Within(TimeSpan.FromSeconds(options.StepTimeoutSeconds));
        do
        {
            StepDeadline.ThrowIfExpired();
            if (condition()) { StepDeadline.ThrowIfExpired(); return; }
            Thread.Sleep(Math.Max(1, (int)Math.Min(100, (end - DateTimeOffset.UtcNow).TotalMilliseconds)));
        } while (DateTimeOffset.UtcNow < end);
        throw new ProbeIssue(environmentTimeout ? "BLOCKED" : "FAIL", environmentTimeout ? "ENVIRONMENT" : "UNCONFIRMED", $"TIMEOUT after {options.StepTimeoutSeconds}s: {description}");
    }

    private readonly object _logGate = new();
    private void AppendLog(string name, string? text)
    {
        if (text == null) return;
        lock (_logGate) File.AppendAllText(Path.Combine(evidence.DirectoryPath, "logs", name), text + Environment.NewLine);
    }
}
