using System.Diagnostics;
using System.Text.Json;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;

namespace SqlXmlAnalyzer.UiTests;

// Only direct UIA3 patterns. No convenience Click/Select wrappers or input fallback.
public sealed class SemanticWorkflow(EvidenceBundle evidence, Options options)
{
    private Process? _app;
    private UIA3Automation? _uia;
    private AutomationElement? _window;
    private nint _hwnd;
    private string _fixtureRoot = "";
    private long _lastObservation;
    private int _sequence;
    private int _locatorSequence;
    private UiExpected _expected = null!;
    private string? _planDocumentId;
    private readonly Dictionary<string, SelectionReceipt> _selections = new(StringComparer.Ordinal);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private sealed class StopWorkflow : Exception;

    public int Run()
    {
        using var lease = new Mutex(false, @"Local\SqlXmlAnalyzer.AutoQA.NativeInput");
        bool held;
        try { held = lease.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
        if (!held) { evidence.Add("Validation", "BLOCKED", "ENVIRONMENT", "Exclusive workflow", "Another executor owns the session"); return evidence.Finish(); }
        try
        {
            Step("Validation", "Frozen fixture hashes and unchanged independent expected", () =>
            {
                Validation.Fixtures(options.FixtureSet ?? throw new ArgumentException("--fixtures required"));
                _fixtureRoot = Path.GetDirectoryName(options.FixtureSet)!;
                Validation.RequireHash(Path.Combine(_fixtureRoot, "expected.json"), "14DD783C51D150356885DFD0AE83A00FAA7DA0C10310D055E64876AEA2F731B1");
                string uiExpectedPath = Path.Combine(AppContext.BaseDirectory, "Fixtures/ui-expected.json");
                _expected = UiExpected.Load(uiExpectedPath);
                foreach (var fixture in _expected.FixtureHashes) Validation.RequireHash(Path.Combine(_fixtureRoot, fixture.Key), fixture.Value);
                var application = FrozenPayload.VerifyApplication(options.AppPath!);
                evidence.Write("manifest.json", new { evidence.Result.RunId, options.AppPath, application.AppBuildId, ExpectedBaselineAppBuildId = _expected.AppBuildId, application.AppSHA256, application.CoreSHA256, ProbeBuildId = new DirectoryInfo(AppContext.BaseDirectory).Name, AppManifestSHA256 = application.Payload.ManifestSHA256, ProbeManifestSHA256 = EvidenceBundle.Hash(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar) + ".manifest.json"), UiExpectedPath = uiExpectedPath, UiExpectedSHA256 = EvidenceBundle.Hash(uiExpectedPath), FixtureManifest = options.FixtureSet, FixtureManifestSHA256 = EvidenceBundle.Hash(options.FixtureSet!), ExpectedSHA256 = EvidenceBundle.Hash(Path.Combine(_fixtureRoot, "expected.json")), InteractionMode = "UIA_SEMANTIC", options.SemanticOnly, NativeInputExecuted = false });
                return "Frozen deadlock.xdl / plan.sqlplan and independently reviewed expected verified";
            });
            Step("PayloadBefore", "Full frozen app/probe before launch", () =>
            {
                var app = FrozenPayload.Verify(Path.GetDirectoryName(options.AppPath!)!);
                var probe = FrozenPayload.Verify(AppContext.BaseDirectory);
                evidence.Result.AppManifestSHA256 = app.ManifestSHA256;
                evidence.Result.ProbeManifestSHA256 = probe.ManifestSHA256;
                var verified = new { evidence.Result.RunId, App = app, Probe = probe };
                evidence.Write("payload-before.json", verified);
                return verified;
            });
            Step("Isolation", "New private application state and temp", () =>
            {
                Directory.CreateDirectory(Path.Combine(evidence.DirectoryPath, "app-state")); Directory.CreateDirectory(Path.Combine(evidence.DirectoryPath, "temp"));
                return "Per-run SQLXMLANALYZER_DATA_ROOT/TEMP/TMP; user configuration untouched";
            });
            Step("Launch", "Launch frozen application only", () =>
            {
                var start = new ProcessStartInfo(options.AppPath!) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(options.AppPath!), RedirectStandardOutput = true, RedirectStandardError = true };
                start.Environment["SQLXMLANALYZER_DATA_ROOT"] = Path.Combine(evidence.DirectoryPath, "app-state");
                start.Environment["TEMP"] = start.Environment["TMP"] = Path.Combine(evidence.DirectoryPath, "temp");
                _app = Process.Start(start)!;
                _app.OutputDataReceived += (_, e) => { if (e.Data != null) File.AppendAllText(Path.Combine(evidence.DirectoryPath, "logs/app.stdout.txt"), e.Data + Environment.NewLine); };
                _app.ErrorDataReceived += (_, e) => { if (e.Data != null) File.AppendAllText(Path.Combine(evidence.DirectoryPath, "logs/app.stderr.txt"), e.Data + Environment.NewLine); };
                _app.BeginOutputReadLine(); _app.BeginErrorReadLine();
                var identity = new { _app.Id, _app.SessionId, StartUtc = _app.StartTime.ToUniversalTime(), options.AppPath };
                evidence.Write("owned-app.json", identity);
                evidence.Write("environment.json", new { OS = Environment.OSVersion.ToString(), Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription, _app.SessionId, Integrity = NativeDesktop.Integrity(_app), InteractionMode = "UIA_SEMANTIC", CursorPreflight = "NOT_RUN_UNRELATED", NativeInput = "NOT_RUN", DesktopPixelCapture = "NOT_RUN" });
                return identity;
            });
            Step("UIARead", "Window belongs to launched PID and production import control exists", () =>
            {
                Wait("Main HWND", () => { _app!.Refresh(); if (_app.HasExited) throw new InvalidOperationException("Application exited"); _hwnd = _app.MainWindowHandle; return _hwnd != 0; });
                NativeDesktop.GetWindowThreadProcessId(_hwnd, out uint pid);
                if (pid != _app!.Id) throw new InvalidOperationException("HWND/PID mismatch");
                _uia = new UIA3Automation(); _window = _uia.FromHandle(_hwnd);
                Dump("initial", _window);
                return Describe(ImportButton());
            });
            Import();
            if (options.CaseId == "UIA-Deadlock") Deadlock(); else Plan();
            Step("Workflow", "All implemented semantic selections and independent UI facts match", () => "Completed actual control path; not native gestures/graph clicks/focus/clipboard/desktop visibility");
        }
        catch (StopWorkflow) { }
        catch (Exception error)
        {
            HarnessLog.ErrorOnce(error, "HARNESS_WORKFLOW");
            evidence.Add("Workflow", "FAIL", "UNCONFIRMED", "Complete bounded semantic chain", error.ToString());
            if (!HarnessLog.Operational(error)) HarnessLog.Terminate(error, evidence.DirectoryPath, "Workflow");
        }
        finally
        {
            if (_window != null)
            {
                try
                {
                    using var step = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, "FinalObservation");
                    Dump("final", _window);
                    step.Complete();
                }
                catch (Exception e)
                {
                    HarnessLog.ErrorOnce(e, "HARNESS_FINAL_OBSERVATION");
                    if (!HarnessLog.Operational(e)) HarnessLog.Terminate(e, evidence.DirectoryPath, "FinalObservation");
                    evidence.Write("uia/final-tree-error.json", new { Error = e.ToString() });
                    evidence.Add("FinalObservation", e is ProbeIssue issue ? issue.Outcome : "FAIL", e is ProbeIssue p ? p.Classification : "UNCONFIRMED",
                        "Final UIA observation completes inside its leaf deadline", e.Message, 0, "uia/final-tree-error.json");
                }
                try
                {
                    EvidenceBundle.CaptureIfRequired(options.SemanticOnly, () =>
                    {
                    Step("WindowFrameCapture", "Fresh target HWND ContentSize after last UI observation", () =>
                    {
                        string name = "semantic-final.png";
                        evidence.Write("capture-deadline.json", new CaptureDeadline(evidence.Result.RunId, name, DateTimeOffset.UtcNow, RunDeadline.Within(TimeSpan.FromSeconds(12))));
                        try
                        {
                            long marker = Math.Max(_lastObservation, WindowFrameCapture.QpcTicks());
                            var frame = WindowFrameCapture.Capture(_hwnd, _app!.Id, Path.Combine(evidence.DirectoryPath, "screenshots", name), marker);
                            evidence.Write("screenshots/" + name + ".json", frame);
                            using var bitmap = new Bitmap(Path.Combine(evidence.DirectoryPath, "screenshots", name));
                            var colors = new HashSet<int>();
                            for (int y = 0; y < bitmap.Height; y += 12) for (int x = 0; x < bitmap.Width; x += 12) colors.Add(bitmap.GetPixel(x, y).ToArgb());
                            if (colors.Count < 16) throw new ProbeIssue("NEEDS_REVIEW", "UNCONFIRMED", "Captured frame is blank or low diversity");
                            return new { Frame = frame, DistinctSampledColors = colors.Count, LastObservationQpc = _lastObservation, WorkflowPassed = evidence.Result.Steps.Any(s => s.Step == "Workflow" && s.Outcome == "PASS") };
                        }
                        finally { File.Delete(Path.Combine(evidence.DirectoryPath, "capture-deadline.json")); }
                    });
                    });
                }
                catch (StopWorkflow) { }
            }
            try
            {
                using var step = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, "Cleanup");
                if (_app != null && !_app.HasExited) { _app.CloseMainWindow(); if (!_app.WaitForExit(4000)) { _app.Kill(entireProcessTree: true); _app.WaitForExit(4000); } }
                _uia?.Dispose(); _app?.Dispose();
                step.Complete();
                evidence.Add("Cleanup", "PASS", "NONE", "Only owned app closed", "Owned application exited; supervisor closes job and rechecks payloads");
            }
            catch (Exception e)
            {
                HarnessLog.ErrorOnce(e, "HARNESS_CLEANUP");
                if (!HarnessLog.Operational(e)) HarnessLog.Terminate(e, evidence.DirectoryPath, "Cleanup");
                evidence.Add("Cleanup", e is ProbeIssue issue ? issue.Outcome : "FAIL", e is ProbeIssue p ? p.Classification : "HARNESS_DEFECT", "Owned app exits", e.ToString());
            }
            lease.ReleaseMutex();
        }
        return evidence.Finish();
    }

    private string Sample(string name) => Path.Combine(_fixtureRoot, name);
    private long ObservationTicks() => options.SemanticOnly ? Stopwatch.GetTimestamp() : WindowFrameCapture.QpcTicks();
    private AutomationElement Workspace() => Id(_window!, options.CaseId == "UIA-Deadlock" ? "DeadlockWorkspace" : "PlanWorkspace", ControlType.Custom);
    private AutomationElement ImportButton() => Id(Id(_window!, "NavigationRail", ControlType.Custom), options.CaseId == "UIA-Deadlock" ? "OpenDeadlock" : "OpenPlan", ControlType.Button, "Invoke");
    private AutomationElement CurrentDetails() => Id(Workspace(), "CurrentSelectionTab", ControlType.TabItem, "SelectionItem");
    private AutomationElement PlanDetails() => Id(Id(Workspace(), "RightPanel", ControlType.Group, "ExpandCollapse"), "StructuredDetailsTab", ControlType.TabItem, "SelectionItem");
    private AutomationElement EvidenceTabs() => Id(Workspace(), "EvidenceTabs", ControlType.Tab);
    private AutomationElement DeadlockSource(bool xml) => Name(EvidenceTabs(), xml ? "原始 XML 来源" : "inputbuf 来源", ControlType.Edit, "Read");
    private AutomationElement PlanReader(string id) => Id(Id(Workspace(), "EvidenceSourceTab", ControlType.TabItem, "SelectionItem"), id, ControlType.Edit, "Read");

    private void Import()
    {
        Step("Import", "Owned production import Invoke, real filename Value and Open Invoke", () =>
        {
            Act(ImportButton(), "Invoke");
            AutomationElement? dialog = null;
            Wait("One owned #32770 dialog", () =>
            {
                var candidates = _window!.FindAllDescendants(cf => cf.ByClassName("#32770"));
                if (candidates.Length == 0) candidates = _uia!.GetDesktop().FindAllChildren(cf => cf.ByProcessId(_app!.Id).And(cf.ByClassName("#32770")));
                if (candidates.Length == 0) return false;
                dialog = Pick(candidates, "owned file dialog", _ => true, ControlType.Window, null, _window!); return true;
            });
            Dump("file-dialog", dialog!);
            var fileName = Pick(dialog!.FindAllDescendants(cf => cf.ByControlType(ControlType.Edit)), "filename Edit id1001/1148",
                e => OptionalString(() => e.AutomationId) is "1001" or "1148", ControlType.Edit, "Value", dialog);
            string sample = Sample(options.CaseId == "UIA-Deadlock" ? "deadlock.xdl" : "plan.sqlplan");
            Act(fileName, "Value", sample); SemanticAssertions.Equal(sample, Read(fileName), "filename actual Value");
            Act(Id(dialog, "1", ControlType.Button, "Invoke"), "Invoke");
            return new { Sample = sample, SHA256 = EvidenceBundle.Hash(sample), Input = "UIA direct patterns; native fallback forbidden" };
        });
    }

    private void Deadlock()
    {
        Step("Load", "Frozen event1 with exact process ids a/b/c and matching identities", () =>
        {
            Wait("3 process rows", () => Rows("DeadlockProcessesList").Length == _expected.Processes.Length);
            var actual = _expected.Processes.Select(p => Describe(ProcessRow(p.Id))).ToArray(); Dump("loaded", Workspace()); return actual;
        });
        Step("PrimarySelection", "Select c then a; each selection's source identity must change to that exact process", () =>
        {
            var observed = new List<object>();
            foreach (string id in new[] { "c", "a" })
            {
                Select(() => ProcessRow(id)); SelectTab(EvidenceTabs(), "SQL · inputbuf");
                string source = WaitRead("source for process " + id, () => Read(DeadlockSource(false)), text => SemanticAssertions.ProcessSource(text, Sample("deadlock.xdl"), _expected.Event, _expected.Process(id), false));
                string sql = Read(Id(EvidenceTabs(), "SqlEvidenceReader", ControlType.Edit, "Read")); SemanticAssertions.Sql(sql, _expected.Process(id).Sql);
                observed.Add(new { Process = id, Source = source, Sql = sql, Selection = Describe(ProcessRow(id)) });
            }
            return observed;
        });
        Step("SecondarySelection", "XML-derived exchange-ab waiter=a/51/0, owner=b/51/1, modes absent; selected resource source", () =>
        {
            Select(() => RelationRow());
            string summary = ItemText(RelationRow()); SemanticAssertions.RelationText(summary, _expected);
            string facts = Read(Id(CurrentDetails(), "SelectionFactsReader", ControlType.Edit, "Read")); SemanticAssertions.RelationText(facts, _expected);
            SelectTab(EvidenceTabs(), "SQL · inputbuf");
            string sql = Read(Id(EvidenceTabs(), "SqlEvidenceReader", ControlType.Edit, "Read"));
            SemanticAssertions.Equal("当前为资源或等待依赖；请通过关系中的“查看等待者／持有者”选择进程。", sql, "relation must not reuse previous process SQL");
            SelectTab(EvidenceTabs(), "XML");
            string xml = WaitRead("relation XML", () => Read(Id(EvidenceTabs(), "XmlEvidenceReader", ControlType.Edit, "Read")), text => SemanticAssertions.RelationXml(text, _expected.Relation));
            string source = Read(DeadlockSource(true)); SemanticAssertions.FileAndEvent(source, Sample("deadlock.xdl"), _expected.Event);
            SemanticAssertions.Equal(true, source.Contains("XML：" + _expected.Relation.Path + "；", StringComparison.Ordinal), "relation exact original XML path");
            return new { Summary = summary, Facts = facts, Sql = sql, Xml = xml, Source = source };
        });
        Step("WaiterNavigation", "Invoke actual relation Button; final object matches XML waiter a/51/0", () =>
        {
            Act(Name(CurrentDetails(), "查看等待者", ControlType.Button, "Invoke"), "Invoke");
            SelectTab(EvidenceTabs(), "SQL · inputbuf");
            string source = WaitRead("actual XML waiter source", () => Read(DeadlockSource(false)), text => SemanticAssertions.ProcessSource(text, Sample("deadlock.xdl"), _expected.Event, _expected.Process(_expected.Relation.Waiter), false));
            string facts = Read(Id(CurrentDetails(), "SelectionFactsReader", ControlType.Edit, "Read"));
            SemanticAssertions.Equal(_expected.Process(_expected.Relation.Waiter).Identity, SemanticAssertions.NormalizeSql(facts).Split('\n')[0], "waiter selected object identity");
            return new { Source = source, Facts = facts };
        });
        Step("SqlEvidence", "Exact waiter inputbuf SELECT synthetic; no trimming or stale-source substitution", () =>
        {
            var process = _expected.Process(_expected.Relation.Waiter);
            string source = Read(DeadlockSource(false)); SemanticAssertions.ProcessSource(source, Sample("deadlock.xdl"), _expected.Event, process, false);
            string sql = Read(Id(EvidenceTabs(), "SqlEvidenceReader", ControlType.Edit, "Read")); SemanticAssertions.Sql(sql, process.Sql);
            return new { Source = source, Sql = sql };
        });
        Step("XmlEvidence", "Waiter process XML identity, original attributes, inputbuf and captured stack", () =>
        {
            SelectTab(EvidenceTabs(), "XML");
            string xml = WaitRead("waiter process XML", () => Read(Id(EvidenceTabs(), "XmlEvidenceReader", ControlType.Edit, "Read")), text => SemanticAssertions.ProcessXml(text, _expected.Process(_expected.Relation.Waiter)));
            evidence.Write("uia/deadlock-source-observed.json", new { Xml = xml, ReadBy = "UIA Value/Text; not clipboard" }); return xml;
        });
        Step("SourceIdentity", "Final XML source binds the same file, event1, process a/51/0 and exact original path", () =>
        {
            string source = Read(DeadlockSource(true)); SemanticAssertions.ProcessSource(source, Sample("deadlock.xdl"), _expected.Event, _expected.Process(_expected.Relation.Waiter), true); return source;
        });
    }

    public static string[] PlanGroupLeaves(string group) => group switch
    {
        "PrimarySelection" => ["PrimarySelection/Batch", "PrimarySelection/Statement"],
        "SecondarySelection" => ["SecondarySelection/IssuesPanel", "SecondarySelection/Diagnostic", "SecondarySelection/Evidence", "SecondarySelection/Source"],
        "OperatorSelection" => ["OperatorSelection/Node0", "OperatorSelection/Node1"],
        _ => []
    };

    public static string PlanGroupOutcome(RunResult result, string group)
    {
        string[] required = PlanGroupLeaves(group);
        if (result.CaseId != "UIA-Plan" || required.Length == 0) return "FAIL";
        var observed = result.Steps.Where(s => s.Step.StartsWith(group + "/", StringComparison.Ordinal)).ToArray();
        if (observed.Any(s => s.CaseId != result.CaseId || !required.Contains(s.Step, StringComparer.Ordinal))
            || observed.GroupBy(s => s.Step).Any(g => g.Count() != 1)) return "FAIL";
        if (observed.Any(s => s.Outcome == "FAIL")) return "FAIL";
        if (observed.Any(s => s.Outcome == "BLOCKED")) return "BLOCKED";
        if (observed.Any(s => string.IsNullOrWhiteSpace(s.Actual) || s.Actual.Trim() == "NOT_RUN")) return "NOT_RUN";
        return EvidenceBundle.Aggregate(observed, required);
    }

    // This is an aggregate, not a timed operation. Each fixed business leaf below
    // uses Step once, including its actions, all waits and complete live readback.
    public static string ObservePlanGroup(EvidenceBundle evidence, string group, string expected, Action observe)
    {
        string[] required = PlanGroupLeaves(group);
        if (required.Length == 0) throw new ArgumentException("Unknown semantic plan group", nameof(group));
        var timer = Stopwatch.StartNew();
        string outcome = "NOT_RUN";
        try { observe(); }
        finally
        {
            foreach (string id in required.Where(id => evidence.Result.Steps.All(s => s.Step != id)))
                evidence.Add(id, "NOT_RUN", "UNCONFIRMED", "Complete current-run business action and readback", "NOT_RUN");
            outcome = PlanGroupOutcome(evidence.Result, group);
            var observed = evidence.Result.Steps.Where(s => s.Step.StartsWith(group + "/", StringComparison.Ordinal)).ToArray();
            evidence.Add(group, outcome, outcome == "PASS" ? "NONE" : "UNCONFIRMED", expected,
                JsonSerializer.Serialize(new { evidence.Result.RunId, Required = required, Observations = observed }, EvidenceBundle.Json),
                timer.Elapsed.TotalMilliseconds, "uia", "logs/semantic-waits.jsonl", "logs/step-deadlines.jsonl");
        }
        return outcome;
    }

    private void PlanGroup(string group, string expected, Action observe)
    {
        if (ObservePlanGroup(evidence, group, expected, observe) != "PASS") throw new StopWorkflow();
    }

    private void Plan()
    {
        Step("Load", "Plan workspace and actual statement/batch selectors are ready", () =>
        {
            object actual = "Not sampled";
            Wait("Plan workspace loaded", () =>
            {
                var workspace = LoadingId(_window!, "PlanWorkspace", ControlType.Custom, null, out actual);
                if (workspace == null) return false;
                var selector = LoadingId(workspace, "StatementSelector", ControlType.ComboBox, "ExpandCollapse", out actual);
                if (selector == null) return false;
                SemanticLocator.Ready(selector.Properties.ProcessId.Value, _app!.Id, selector.IsEnabled, null);
                return true;
            }, () => actual);
            Dump("loaded", Workspace()); return Describe(Id(Workspace(), "HeaderFileSummary", ControlType.Text));
        });
        PlanGroup("PrimarySelection", "Batch1 / Statement1 / QueryPlan1 through actual ComboBox labels, not SQL substring", () =>
        {
            Step("PrimarySelection/Batch", "Complete exact Batch1 selection and collapsed current-selection readback", () =>
            {
                var batch = Choose("BatchSelector", _expected.Plan.Batch.ToString());
                return new { Batch = batch, File = Id(Workspace(), "HeaderFileSummary", ControlType.Text).Name, BatchSwitchVerified = false,
                    Note = "Select target once; reselection is not proof of a batch transition. Full B/S/Q identity follows in statement and source observations." };
            });
            Step("PrimarySelection/Statement", "Complete exact Statement1 selection, current context and visible overview", () =>
            {
                var statement = Choose("StatementSelector", _expected.Plan.StatementLabel);
                string statementContext = SelectedComboItem("StatementSelector").Name;
                string queryKey = _expected.FixtureHashes["plan.sqlplan"] + "/B1/S1/Q1";
                SemanticAssertions.Equal(true, System.Text.RegularExpressions.Regex.IsMatch(statementContext,
                    @"\bKey = " + System.Text.RegularExpressions.Regex.Escape(queryKey) + @"(?=,| })"), "actual selected statement has exact document/B1/S1/Q1 key");
                string overview = WaitRead("Selected statement overview", () => ItemText(PlanDetails()), text =>
                    SemanticAssertions.Equal(true, SemanticAssertions.NormalizeSql(text).Split('\n').Contains("Statement 1 · 部分运行计数"), "downstream statement overview"));
                return new { Statement = statement, StatementContext = statementContext, Overview = overview, File = Id(Workspace(), "HeaderFileSummary", ControlType.Text).Name };
            });
        });
        PlanGroup("SecondarySelection", "Cardinality diagnostic, DeviationRatio=100, source B1/S1/Q1/N1/O2", () =>
        {
            Step("SecondarySelection/IssuesPanel", "Problem-panel action and actual expanded diagnostic grid", () =>
            {
                object panelState;
                if (LoadingId(Workspace(), "LeftPanel", ControlType.Group, "ExpandCollapse", out panelState) == null)
                {
                    // The real production entry is a ToggleButton; never substitute Invoke/Click.
                    Act(Id(Workspace(), "IssuesPaneButton", ControlType.Button, "Toggle"), "Toggle");
                    Wait("Issues panel and diagnostic grid present after one UIA Toggle", () =>
                    {
                        var panel = LoadingId(Workspace(), "LeftPanel", ControlType.Group, "ExpandCollapse", out panelState);
                        return panel != null && LoadingId(panel, "DiagnosticIssuesGrid", ControlType.DataGrid, null, out panelState) != null;
                    }, () => new { Panel = panelState, Entry = Describe(Id(Workspace(), "IssuesPaneButton", ControlType.Button, "Toggle")) });
                }
                Expand(() => Id(Workspace(), "LeftPanel", ControlType.Group, "ExpandCollapse"));
                var actual = new
                {
                    Entry = Describe(Id(Workspace(), "IssuesPaneButton", ControlType.Button, "Toggle")),
                    Panel = Describe(Id(Workspace(), "LeftPanel", ControlType.Group, "ExpandCollapse")),
                    DiagnosticGrid = Describe(Id(Workspace(), "DiagnosticIssuesGrid", ControlType.DataGrid)),
                    Rows = Rows("DiagnosticIssuesGrid").Select(Describe).ToArray()
                };
                evidence.Write("uia/issues-panel-observed.json", actual); return actual;
            });
            Step("SecondarySelection/Diagnostic", "Exact cardinality row selected and actual details ready", () =>
            {
                AutomationElement Diagnostic() => Pick(Rows("DiagnosticIssuesGrid"), "cardinality diagnostic row", e => e.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Any(t => t.Name == _expected.Plan.Title), null, "SelectionItem", Id(Workspace(), "DiagnosticIssuesGrid", ControlType.DataGrid));
                Select(Diagnostic); Expand(() => Id(Workspace(), "RightPanel", ControlType.Group, "ExpandCollapse"));
                Select(() => PlanDetails()); return new { Row = Describe(Diagnostic()), Details = Describe(PlanDetails()) };
            });
            Step("SecondarySelection/Evidence", "One complete evidence selection including collapse and live DeviationRatio value", () =>
            {
                var selection = Choose("DiagnosticEvidenceSelector", _expected.Plan.Evidence, PlanDetails);
                string value = WaitRead("DeviationRatio", () => Read(Id(PlanDetails(), "SelectedEvidenceValue", ControlType.Edit, "Read")), text => SemanticAssertions.Equal(_expected.Plan.Ratio, text, "diagnostic evidence value"));
                return new { Selection = selection, ExpandedLabelPreviouslyObserved = _selections["DiagnosticEvidenceSelector"].ExpandedLabel, Value = value };
            });
            Step("SecondarySelection/Source", "Diagnostic reader has rule, complete B1/S1/Q1/N1/O2 source and original XML", () =>
            {
                ShowPlanSource(); string source = WaitRead("diagnostic source scope", () => Read(PlanReader("EvidenceSourceDetails")), text => SemanticAssertions.PlanSource(text, Sample("plan.sqlplan"), _expected.Plan, "1"));
                var actualRule = System.Text.RegularExpressions.Regex.Match(source, @"(?<![A-Z0-9_])" + _expected.Plan.RuleId + @"(?![A-Z0-9_])");
                SemanticAssertions.Equal(true, actualRule.Success, "selected diagnostic rule id");
                _planDocumentId = SemanticAssertions.PlanSource(source, Sample("plan.sqlplan"), _expected.Plan, "1");
                string xml = Read(PlanReader("EvidenceXml")); SemanticAssertions.PlanXml(xml, _expected.Plan, "1");
                return new { RuleId = actualRule.Value, Source = source, Xml = xml };
            });
        });
        PlanGroup("OperatorSelection", "Advanced structure tree activates Node0 then Node1 in the same B1/S1/Q1", () =>
        {
            foreach (string node in new[] { "0", "1" })
                Step("OperatorSelection/Node" + node, "Select Node" + node + " and read its complete original XML/source before continuing", () =>
                {
                    Expand(() => Id(Workspace(), "AuxiliaryPanel", ControlType.Group, "ExpandCollapse"));
                    SelectTab(Id(Workspace(), "AuxiliaryTabs", ControlType.Tab), "高级结构");
                    if (node == "1") Expand(() => TreeRoot());
                    Select(() => node == "0" ? TreeRoot() : Pick(TreeRoot().FindAllChildren(cf => cf.ByControlType(ControlType.TreeItem)), "Table Scan child", e => e.Name == "Table Scan (Cost: 1)", ControlType.TreeItem, "SelectionItem", TreeRoot()));
                    ShowPlanSource();
                    string source = WaitRead("operator " + node + " full source", () => Read(PlanReader("EvidenceSourceDetails")), text => SemanticAssertions.PlanSource(text, Sample("plan.sqlplan"), _expected.Plan, node, _planDocumentId));
                    string xml = Read(PlanReader("EvidenceXml")); SemanticAssertions.PlanXml(xml, _expected.Plan, node);
                    return new { Node = node, Source = source, Xml = xml };
                });
        });
        Step("SqlEvidence", "Final operator SQL equals SELECT Id FROM sales.T; in independently verified context", () =>
        {
            string sql = Read(PlanReader("EvidenceSql")); SemanticAssertions.Sql(sql, _expected.Plan.Sql); return sql;
        });
        Step("XmlEvidence", "Final Table Scan XML: Node1, estimated100, actual10000, executions1, dbA/sales/T", () =>
        {
            string xml = Read(PlanReader("EvidenceXml")); SemanticAssertions.PlanXml(xml, _expected.Plan, "1");
            evidence.Write("uia/plan-source-observed.json", new { Xml = xml }); return xml;
        });
        Step("SourceIdentity", "Final exact source file/XML path and B1/S1/Q1/N1/O2 share diagnostic document identity", () =>
        {
            string source = Read(PlanReader("EvidenceSourceDetails")); SemanticAssertions.PlanSource(source, Sample("plan.sqlplan"), _expected.Plan, "1", _planDocumentId);
            var batch = VerifyCollapsedSelection("BatchSelector", _selections["BatchSelector"]);
            var statement = VerifyCollapsedSelection("StatementSelector", _selections["StatementSelector"]);
            return new { Source = source, Batch = batch, Statement = statement };
        });
    }

    private AutomationElement TreeRoot() => Pick(Id(Workspace(), "PlanOperatorTree", ControlType.Tree).FindAllChildren(cf => cf.ByControlType(ControlType.TreeItem)), "Nested Loops root", e => e.Name == "Nested Loops (Cost: 2)", ControlType.TreeItem, "SelectionItem", Id(Workspace(), "PlanOperatorTree", ControlType.Tree));
    private void ShowPlanSource()
    {
        Expand(() => Id(Workspace(), "RightPanel", ControlType.Group, "ExpandCollapse")); Select(() => PlanDetails());
        Act(Name(PlanDetails(), "查看原始 SQL / XML", ControlType.Button, "Invoke"), "Invoke");
        Wait("Source tab selected", () => Id(Workspace(), "EvidenceSourceTab", ControlType.TabItem, "SelectionItem").Patterns.SelectionItem.Pattern.IsSelected.Value);
    }
    private sealed class LiveSelectionTree(UIA3Automation automation) : ISelectionTree<AutomationElement>
    {
        public string Identity(AutomationElement node) => string.Join(".", node.Properties.RuntimeId.Value);
        public string Name(AutomationElement node) => node.Name;
        public string Type(AutomationElement node) => node.ControlType.ToString();
        public AutomationElement? Parent(AutomationElement node) => automation.TreeWalkerFactory.GetRawViewWalker().GetParent(node);
        public IEnumerable<AutomationElement> Descendants(AutomationElement node) => node.FindAllDescendants();
        public bool SupportsSelectionItem(AutomationElement node) => node.Patterns.SelectionItem.IsSupported;
        public AutomationElement? SelectionContainer(AutomationElement node) => node.Patterns.SelectionItem.Pattern.SelectionContainer.Value;
    }
    private object SelectionObservation(AutomationElement combo, AutomationElement item)
    {
        var tree = new LiveSelectionTree(_uia!);
        var ancestry = new List<object>(); var visited = new HashSet<string>();
        for (AutomationElement? node = item; node != null; node = tree.Parent(node))
        {
            if (!visited.Add(tree.Identity(node))) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Cycle in UIA ancestry");
            ancestry.Add(Describe(node));
            if (tree.Identity(node) == tree.Identity(combo)) break;
        }
        return new { Selector = Describe(combo), Item = Describe(item), Labels = item.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(Describe).ToArray(), SelectionContainer = Describe(tree.SelectionContainer(item)!), Ancestry = ancestry };
    }
    private object Choose(string comboId, string exactName, Func<AutomationElement>? scope = null)
    {
        AutomationElement Combo() => Id(scope?.Invoke() ?? Workspace(), comboId, ControlType.ComboBox, "ExpandCollapse");
        var tree = new LiveSelectionTree(_uia!);
        Expand(Combo);
        AutomationElement? target = null; object candidates = "Not sampled";
        Wait("Expanded selector items: " + comboId + "/" + exactName, () =>
        {
            var combo = Combo();
            SemanticAssertions.Equal(ExpandCollapseState.Expanded, combo.Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value, "selector expansion before label mapping");
            var all = combo.FindAllDescendants();
            candidates = new { Selector = Describe(combo), Candidates = all.Select(Describe).ToArray() };
            try { target = SemanticSelection.Resolve(tree, combo, exactName, awaitingExpansionItems: true); }
            catch (Exception error) { LocatorFailure(all, "exact child label=" + exactName, combo, error); throw; }
            return target != null;
        }, () => candidates);
        string targetId = tree.Identity(target!);
        bool alreadySelected = target!.Patterns.SelectionItem.Pattern.IsSelected.Value;
        evidence.Write("uia/selection-" + comboId + "-before.json", new { AlreadySelected = alreadySelected, Mapping = SelectionObservation(Combo(), target) });
        object actual = "Not sampled";
        SelectionReceipt? receipt = null;
        var completion = SemanticSelection.SelectOnce(() => Act(target, "SelectionItem"), () =>
        {
            Wait("Selected item, label and ownership: " + comboId, () =>
            {
                var combo = Combo();
                var selected = Pick(combo.Patterns.Selection.Pattern.Selection.Value, "one selected item in " + comboId, _ => true, ControlType.ListItem, "SelectionItem", combo);
                SemanticSelection.RequireOwnership(tree, selected, combo);
                string label = SemanticSelection.Label(tree, selected);
                bool isSelected = selected.Patterns.SelectionItem.Pattern.IsSelected.Value;
                actual = new { TargetId = targetId, SelectedId = tree.Identity(selected), IsSelected = isSelected, Label = label, Mapping = SelectionObservation(combo, selected) };
                SemanticSelection.RequireSelected(targetId, tree.Identity(selected), isSelected, label, exactName);
                receipt = new(SelectionLifetime(), tree.Identity(combo), tree.Identity(selected),
                    tree.Identity(tree.SelectionContainer(selected)!), label, DateTimeOffset.UtcNow, alreadySelected);
                return true;
            }, () => actual);
            evidence.Write("uia/selection-" + comboId + "-after.json", actual);
            return receipt!;
        }, () =>
        {
            if (Combo().Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value == ExpandCollapseState.Expanded) Act(Combo(), "Collapse");
            Wait("Selector collapsed: " + comboId, () => Combo().Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value == ExpandCollapseState.Collapsed);
        }, observed => VerifyCollapsedSelection(comboId, observed, scope));
        _selections.Add(comboId, completion.Expanded);
        evidence.Write("uia/selection-" + comboId + "-collapsed.json", completion);
        return new { AlreadySelected = alreadySelected, Actual = actual, Completion = completion };
    }
    private SelectionLifetime SelectionLifetime() => new(evidence.Result.RunId, _app!.Id, _app.StartTime.ToUniversalTime().Ticks);
    private CurrentSelectionObservation VerifyCollapsedSelection(string id, SelectionReceipt receipt, Func<AutomationElement>? scope = null)
    {
        var combo = Id(scope?.Invoke() ?? Workspace(), id, ControlType.ComboBox, "Selection");
        var actual = SemanticSelection.VerifyCurrent(new LiveSelectionTree(_uia!), combo,
            combo.Patterns.Selection.Pattern.Selection.Value, item => item.Patterns.SelectionItem.Pattern.IsSelected.Value,
            SelectionLifetime(), receipt, combo.Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value == ExpandCollapseState.Collapsed);
        HarnessLog.Event(LogLevel.Debug, "SELECTION_COLLAPSED_VERIFIED", $"Selector={id}; Item={actual.ItemId}; Selected={actual.IsSelected}; Collapsed={actual.IsCollapsed}");
        return actual;
    }
    private AutomationElement SelectedComboItem(string id, Func<AutomationElement>? scope = null)
    {
        var combo = Id(scope?.Invoke() ?? Workspace(), id, ControlType.ComboBox, "Selection");
        var selected = combo.Patterns.Selection.Pattern.Selection.Value;
        var item = Pick(selected, "one selected item in " + id, _ => true, ControlType.ListItem, "SelectionItem", combo);
        var tree = new LiveSelectionTree(_uia!);
        SemanticSelection.RequireOwnership(tree, item, combo);
        SemanticAssertions.Equal(true, item.Patterns.SelectionItem.Pattern.IsSelected.Value, "selected item remains selected");
        return item;
    }
    private void Expand(Func<AutomationElement> locate)
    {
        if (locate().Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value != ExpandCollapseState.Expanded) Act(locate(), "ExpandCollapse");
        Wait("Expanded", () => locate().Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value == ExpandCollapseState.Expanded);
    }
    private AutomationElement RelationRow() => Pick(Rows("RelationsList"), "XML-identified exchange dependency", e =>
        SemanticAssertions.NormalizeSql(ItemText(e)).Split('\n').Any(t => t.StartsWith("等待依赖（EdgeId） · ", StringComparison.Ordinal)) &&
        ItemText(e).Contains("原始 ID " + _expected.Relation.ResourceId + " · 资源 ID ", StringComparison.Ordinal), null, "SelectionItem", Id(CurrentDetails(), "RelationsList", ControlType.List));
    public static ControlType RowContainerType(string id) => id is "DiagnosticIssuesGrid" or "DeadlockProcessesList" ? ControlType.DataGrid : ControlType.List;
    private AutomationElement[] Rows(string id) => Id(id == "RelationsList" ? CurrentDetails() : Workspace(), id, RowContainerType(id))
        .FindAllChildren(cf => cf.ByControlType(ControlType.ListItem).Or(cf.ByControlType(ControlType.DataItem)));
    private AutomationElement ProcessRow(string id) => Pick(Rows("DeadlockProcessesList"), "process id " + id, e => e.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Any(c => c.Name == id), null, "SelectionItem", Id(Workspace(), "DeadlockProcessesList", RowContainerType("DeadlockProcessesList")));
    private static string ItemText(AutomationElement e) => string.Join("\n", e.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(x => x.Name).Distinct());
    private AutomationElement Id(AutomationElement root, string id, ControlType type, string? pattern = null) => Pick(root.FindAllDescendants(cf => cf.ByAutomationId(id)), "id=" + id, _ => true, type, pattern, root);
    private AutomationElement Name(AutomationElement root, string name, ControlType type, string? pattern = null) => Pick(root.FindAllDescendants(cf => cf.ByName(name)), "name=" + name, _ => true, type, pattern, root);
    private AutomationElement? LoadingId(AutomationElement root, string id, ControlType type, string? pattern, out object observation)
    {
        var all = root.FindAllDescendants(cf => cf.ByAutomationId(id));
        observation = new { Identity = id, RequiredType = type.ToString(), RequiredPattern = pattern, Context = Describe(root), Candidates = all.Select(Describe).ToArray() };
        try
        {
            return SemanticLocator.DuringLoad(all.Select(e => new SemanticCandidate<AutomationElement>(e, "load-container", id, e.ControlType.ToString(), Supported(e, pattern))), "load-container", id, type.ToString());
        }
        catch (Exception error) { LocatorFailure(all, id, root, error); throw; }
    }
    private AutomationElement Pick(IEnumerable<AutomationElement> candidates, string identity, Func<AutomationElement, bool> predicate, ControlType? type, string? pattern, AutomationElement root)
    {
        var all = candidates.ToArray(); string scope = root.ControlType + "/" + OptionalString(() => root.AutomationId) + "/" + OptionalString(() => root.Name);
        try
        {
            return SemanticLocator.Unique(all.Select(e => new SemanticCandidate<AutomationElement>(e, scope, predicate(e) ? identity : "not matched",
                type == null && e.ControlType is ControlType.DataItem or ControlType.ListItem ? "ROW" : e.ControlType.ToString(), Supported(e, pattern))), scope, identity,
                type?.ToString() ?? "ROW");
        }
        catch (Exception error) { LocatorFailure(all, identity, root, error); throw; }
    }
    private void LocatorFailure(AutomationElement[] all, string identity, AutomationElement root, Exception error) => evidence.Write("uia/locator-failure-" + (++_locatorSequence).ToString("000") + ".json", new { Identity = identity, Context = Describe(root), Candidates = all.Select(Describe).ToArray(), Error = error.ToString() });
    private static bool Supported(AutomationElement e, string? pattern) => pattern switch
    {
        null => true, "Invoke" => e.Patterns.Invoke.IsSupported, "SelectionItem" => e.Patterns.SelectionItem.IsSupported,
        "Selection" => e.Patterns.Selection.IsSupported, "Value" => e.Patterns.Value.IsSupported,
        "Toggle" => e.Patterns.Toggle.IsSupported,
        "Read" => e.Patterns.Value.IsSupported || e.Patterns.Text.IsSupported,
        "ExpandCollapse" or "Collapse" => e.Patterns.ExpandCollapse.IsSupported, _ => false
    };
    public static object ObserveOptional(Func<object> read)
    {
        try { return read(); }
        catch (FlaUI.Core.Exceptions.PropertyNotSupportedException error) { return new { Availability = "UNAVAILABLE", Error = error.Message }; }
    }
    private static string? OptionalString(Func<string> read) => ObserveOptional(() => read()) as string;
    private static object Describe(AutomationElement e) => new { RuntimeId = ObserveOptional(() => string.Join(".", e.Properties.RuntimeId.Value)), IsSelected = e.Patterns.SelectionItem.IsSupported ? (object)e.Patterns.SelectionItem.Pattern.IsSelected.Value : "UNAVAILABLE", ExpansionState = e.Patterns.ExpandCollapse.IsSupported ? e.Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value.ToString() : "UNAVAILABLE", AutomationId = ObserveOptional(() => e.AutomationId), Name = ObserveOptional(() => e.Name), Type = ObserveOptional(() => e.ControlType.ToString()), ClassName = ObserveOptional(() => e.ClassName), ProcessId = ObserveOptional(() => e.Properties.ProcessId.Value), IsEnabled = ObserveOptional(() => e.IsEnabled), IsOffscreen = ObserveOptional(() => e.IsOffscreen), Bounds = ObserveOptional(() => e.BoundingRectangle.ToString()), Invoke = e.Patterns.Invoke.IsSupported, SelectionItem = e.Patterns.SelectionItem.IsSupported, Value = e.Patterns.Value.IsSupported, Text = e.Patterns.Text.IsSupported, ExpandCollapse = e.Patterns.ExpandCollapse.IsSupported, Toggle = e.Patterns.Toggle.IsSupported, ToggleState = e.Patterns.Toggle.IsSupported ? e.Patterns.Toggle.Pattern.ToggleState.Value.ToString() : "UNAVAILABLE" };
    private string Read(AutomationElement e)
    {
        if (e.Patterns.Value.IsSupported) return e.Patterns.Value.Pattern.Value.Value;
        if (e.Patterns.Text.IsSupported) return e.Patterns.Text.Pattern.DocumentRange.GetText(-1);
        throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "No Value/Text read pattern: " + JsonSerializer.Serialize(Describe(e)));
    }
    private void Act(AutomationElement e, string pattern, string? value = null)
    {
        var offscreen = ObserveOptional(() => e.IsOffscreen);
        SemanticLocator.Ready(e.Properties.ProcessId.Value, _app!.Id, e.IsEnabled, offscreen is bool b ? b : null);
        string seq = (++_sequence).ToString("000");
        evidence.Write("uia/action-" + seq + "-before.json", new { Target = Describe(e), Pattern = pattern, Value = value, NativeFallback = false, TimestampUtc = DateTimeOffset.UtcNow });
        switch (pattern)
        {
            case "Invoke" when e.Patterns.Invoke.IsSupported: e.Patterns.Invoke.Pattern.Invoke(); break;
            case "SelectionItem" when e.Patterns.SelectionItem.IsSupported: e.Patterns.SelectionItem.Pattern.Select(); break;
            case "Value" when e.Patterns.Value.IsSupported && !e.Patterns.Value.Pattern.IsReadOnly.Value: e.Patterns.Value.Pattern.SetValue(value!); break;
            case "Toggle" when e.Patterns.Toggle.IsSupported: e.Patterns.Toggle.Pattern.Toggle(); break;
            case "ExpandCollapse" when e.Patterns.ExpandCollapse.IsSupported: e.Patterns.ExpandCollapse.Pattern.Expand(); break;
            case "Collapse" when e.Patterns.ExpandCollapse.IsSupported: e.Patterns.ExpandCollapse.Pattern.Collapse(); break;
            default: throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "Unsupported direct pattern " + pattern + "; no fallback");
        }
        _lastObservation = ObservationTicks();
        evidence.Write("uia/action-" + seq + "-after.json", new { Pattern = pattern, Returned = true, TimestampUtc = DateTimeOffset.UtcNow, ObservationTicks = _lastObservation });
    }
    private void Select(Func<AutomationElement> locate) { Act(locate(), "SelectionItem"); Wait("SelectionItem.IsSelected", () => locate().Patterns.SelectionItem.Pattern.IsSelected.Value); }
    private void SelectTab(AutomationElement parent, string name) => Select(() => Name(parent, name, ControlType.TabItem, "SelectionItem"));
    private string WaitRead(string expected, Func<string> read, Action<string> assert)
    {
        string actual = ""; string? mismatch = null;
        Wait(expected, () => { actual = read(); try { assert(actual); mismatch = null; return true; } catch (ProbeIssue error) { mismatch = error.Message; return false; } }, () => new { Actual = actual, Mismatch = mismatch });
        return actual;
    }
    private void Wait(string expected, Func<bool> predicate, Func<object>? observation = null)
    {
        var timer = Stopwatch.StartNew(); int samples = 0;
        DateTimeOffset end = RunDeadline.Within(TimeSpan.FromSeconds(options.StepTimeoutSeconds));
        while (DateTimeOffset.UtcNow < end && _clock.Elapsed.TotalSeconds < options.TimeoutSeconds - 8)
        {
            bool actual = predicate(); // Stale elements and access failures are not loading observations.
            if (samples++ < 80) File.AppendAllText(Path.Combine(evidence.DirectoryPath, "logs/semantic-waits.jsonl"), JsonSerializer.Serialize(new { Expected = expected, Actual = actual, Observation = observation?.Invoke(), ElapsedMs = timer.ElapsedMilliseconds, TimestampUtc = DateTimeOffset.UtcNow }) + Environment.NewLine);
            if (actual) { StepDeadline.ThrowIfExpired(); _lastObservation = ObservationTicks(); return; }
            int remaining = Math.Max(0, (int)(end - DateTimeOffset.UtcNow).TotalMilliseconds);
            if (remaining > 0) Thread.Sleep(Math.Min(200, remaining));
        }
        throw new ProbeIssue("BLOCKED", "UNCONFIRMED", $"Wait timed out: expected={expected}; actual=" + JsonSerializer.Serialize(observation?.Invoke()));
    }
    private void Step(string name, string expected, Func<object> action)
    {
        var timer = Stopwatch.StartNew();
        HarnessLog.Event(LogLevel.Debug, "HARNESS_STEP_START", "Step=" + name);
        try
        {
            using var step = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, name);
            var actual = action();
            step.Complete();
            _lastObservation = ObservationTicks();
            evidence.Add(name, "PASS", "NONE", expected, JsonSerializer.Serialize(actual, EvidenceBundle.Json), timer.Elapsed.TotalMilliseconds, "uia", "logs/semantic-waits.jsonl");
        }
        catch (Exception error)
        {
            HarnessLog.ErrorOnce(error, "HARNESS_STEP_" + name);
            evidence.Add(name, error is ProbeIssue issue ? issue.Outcome : "FAIL", error is ProbeIssue p ? p.Classification : "UNCONFIRMED", expected, error.ToString(), timer.Elapsed.TotalMilliseconds, "uia", "logs/semantic-waits.jsonl");
            if (!HarnessLog.Operational(error)) HarnessLog.Terminate(error, evidence.DirectoryPath, name);
            if (_window != null)
            {
                try
                {
                    using var observation = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, "FailureObservation/" + name);
                    Dump("failed-" + StepEvidenceToken(name), _window); observation.Complete();
                }
                catch (Exception dumpError)
                {
                    HarnessLog.ErrorOnce(dumpError, "HARNESS_FAILURE_OBSERVATION");
                    if (!HarnessLog.Operational(dumpError)) HarnessLog.Terminate(dumpError, evidence.DirectoryPath, "FailureObservation");
                    WriteFailureObservationError(evidence, name, dumpError);
                }
            }
            throw new StopWorkflow();
        }
    }
    // Encode only the filename component. Hex remains distinct on case-insensitive
    // Windows filesystems; the original StepId is retained in records and sidecars.
    public static string StepEvidenceToken(string stepId) => Convert.ToHexString(new System.Text.UTF8Encoding(false, true).GetBytes(stepId));

    public static void WriteFailureObservationError(EvidenceBundle evidence, string stepId, Exception error)
    {
        string path = "uia/dump-error-" + StepEvidenceToken(stepId) + ".json";
        evidence.Write(path, new { StepId = stepId, Error = error.ToString() });
        evidence.Add("FailureObservation/" + stepId, error is ProbeIssue issue ? issue.Outcome : "FAIL",
            error is ProbeIssue classification ? classification.Classification : "UNCONFIRMED", "Bounded failure observation without repeating actions", error.Message,
            evidence: [path]);
    }
    private void Dump(string name, AutomationElement root)
    {
        var nodes = new List<object>();
        void Visit(AutomationElement e, int depth)
        {
            StepDeadline.ThrowIfExpired();
            if (nodes.Count >= 600 || depth > 12) return;
            try { nodes.Add(new { Depth = depth, Element = Describe(e) }); foreach (var child in e.FindAllChildren()) Visit(child, depth + 1); }
            catch (Exception error) when (error is not ProbeIssue && HarnessLog.Operational(error)) { nodes.Add(new { Depth = depth, Error = error.ToString() }); }
        }
        Visit(root, 0); evidence.Write("uia/" + name + ".json", nodes);
    }
}
