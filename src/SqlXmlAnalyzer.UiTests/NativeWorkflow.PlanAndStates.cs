using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;

namespace SqlXmlAnalyzer.UiTests;

public sealed partial class NativeWorkflow
{
    private bool _observeAsyncStates;
    private readonly List<object> _asyncObservations = [];
    private bool _busyEventObserved;
    private void ObserveAsyncState(string phase)
    {
        if (!_observeAsyncStates) return;
        var cancel = Name(_window, "取消当前分析", ControlType.Button);
        string status = Id(_window, "AnalysisStatusText").Name;
        bool busy = cancel.IsEnabled; _busyEventObserved |= busy;
        var lists = _window.FindAllDescendants(cf => cf.ByAutomationId("DeadlockProcessesList"));
        Is(lists.Length <= 1, "one current process list during event observation");
        string[] visibleIds = lists.Length == 0 ? [] : lists.Single().FindAllChildren()
            .Where(r => r.ControlType is ControlType.ListItem or ControlType.DataItem).SelectMany(Labels)
            .Where(text => text is "p1" or "p2" or "p3" or "p4").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        _asyncObservations.Add(new { Phase = phase, Status = status, CancelEnabled = busy, ProcessIds = visibleIds, ObservedUtc = DateTimeOffset.UtcNow });
        evidence.Write("uia/async-observations.json", new { evidence.Result.RunId, evidence.Result.AppManifestSHA256, evidence.Result.ProbeManifestSHA256, Samples = _asyncObservations });
    }
    private void PlanNavigation()
    {
        Import("imp10_scoped_identities.sqlplan", true);
        Requirement("U10", () =>
        {
            Leaf("U10", "Batch2Cursor", "Actual B1 to B2 switch, exact cursor label and full operator source", () =>
            { var batch = Combo("BatchSelector", "2"); Is(!batch.Expanded.AlreadySelected, "actual B1 to B2"); var statement = Combo("StatementSelector", "Statement 2 · StmtCursor · ID 1 · QueryPlan 1");
                return new { Batch = batch, Statement = statement, Reader = PlanOperator(0, "Table Scan", 2, "OPEN c;", batch: 2) }; });
            Leaf("U10", "Batch1Return", "Actual B2 to B1 switch and exact statement1", () =>
            { var batch = Combo("BatchSelector", "1"); Is(!batch.Expanded.AlreadySelected, "actual B2 to B1"); return new { Batch = batch, Statement = Combo("StatementSelector", "Statement 1 · StmtSimple · ID 1 · QueryPlan 1") }; });
            Leaf("U10", "Diagnostic", "Native problem-panel operation shows actual diagnosis list and selected exact diagnosis", () =>
            {
                var issues = Id(Workspace(), "IssuesPaneButton"); if (issues.Patterns.Toggle.Pattern.ToggleState.Value != ToggleState.On) Click(issues);
                Wait("Actual issues panel", () => _window.FindAllDescendants(cf => cf.ByAutomationId("DiagnosticIssuesGrid")).Any(e => !e.IsOffscreen));
                var diagnostic = Unique(Rows("DiagnosticIssuesGrid").Where(r => Labels(r).Any(t => t == "缺失索引建议与 DDL")), "missing-index diagnostic"); Select(diagnostic);
                return new { Diagnostic = Labels(diagnostic), Selected = Describe(diagnostic), Grid = Describe(Id(Workspace(), "DiagnosticIssuesGrid")) };
            });
            Leaf("U10", "FirstStatement", "B1/S1 source and sales SQL", () => PlanOperator(1, "Table Scan", 1, "SELECT Id FROM sales.T;"));
            Leaf("U10", "SecondStatement", "Different same-NodeId B1/S2 source and audit SQL", () =>
            { var selected = Combo("StatementSelector", "Statement 2 · StmtSimple · ID 1 · QueryPlan 1"); Is(!selected.Expanded.AlreadySelected, "actual statement switch"); return new { Selected = selected, Reader = PlanOperator(1, "Index Scan", 2, "SELECT Id FROM audit.T;") }; });
            Leaf("U10", "BranchesLoad", "Import independent branch sample", () =>
            { Import("imp20_navigation_branches.sqlplan", true, report: false); return Combo("StatementSelector", "Statement 1 · StmtSimple · QueryPlan 1"); });
            Leaf("U10", "BranchNode4", "Branch node4 complete source", () => PlanOperator(4, "Nested Loops", 1, "SELECT 1;"));
            Leaf("U10", "BranchNode1", "Branch node1 complete source", () => PlanOperator(1, "Nested Loops", 1, "SELECT 1;"));
            Leaf("U10", "SixJoinsLoad", "Import third independent six-join sample", () =>
            { Import("small_plan_six_left_joins.sqlplan", true, report: false); return Combo("StatementSelector", "Statement 1 · StmtSimple · QueryPlan 1"); });
            Leaf("U10", "SixJoinsLeaf", "Third sample leaf and full source", () => PlanOperator(25, "Clustered Index Seek", 1, "SELECT 1 /* synthetic six-join topology */"));
            Leaf("U10", "SixJoinsRoot", "Third sample root and full source", () => PlanOperator(0, "Compute Scalar", 1, "SELECT 1 /* synthetic six-join topology */"));
            Leaf("U10", "ReturnDeadlock", "Return to deadlock without stale plan source", () =>
            { Import("imp13_overlapping_deadlock.xdl", false, report: false); return ProcessEvidence("a"); });
        });
    }

    private object PlanOperator(int nodeId, string physicalOp, int statement, string sql, int batch = 1)
    {
        var graphButton = Id(Workspace(), "GraphPaneButton"); if (graphButton.IsEnabled) Click(graphButton);
        string documentHash = EvidenceBundle.Hash(_sample);
        var graphNode = Unique(Workspace().FindAllDescendants(cf => cf.ByClassName("AccessiblePlanNode")).Where(n =>
            Regex.IsMatch(n.Name, "^" + Regex.Escape(documentHash + $"/B{batch}/S{statement}，Node {nodeId}，{physicalOp}，所属诊断 ") + @"\d+ 项$", RegexOptions.CultureInvariant)), "complete graph operator identity");
        Click(graphNode); Keys(17, 16, 69); // Production Ctrl+Shift+E command, via actual keyboard input.
        Wait("Evidence source selected", () => Id(Workspace(), "EvidenceSourceTab").Patterns.SelectionItem.Pattern.IsSelected.Value);
        string actualSql = Reader("EvidenceSql"), actualXml = Reader("EvidenceXml"), source = Reader("EvidenceSourceDetails");
        SemanticAssertions.Sql(actualSql, sql);
        var actual = SafeXmlHelper.ParseSafe(actualXml).Root ?? throw new InvalidDataException("No operator XML");
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        SemanticAssertions.Equal(ns + "RelOp", actual.Name, "showplan namespace/root");
        SemanticAssertions.Equal(nodeId.ToString(CultureInfo.InvariantCulture), (string?)actual.Attribute("NodeId"), "operator id");
        SemanticAssertions.Equal(physicalOp, (string?)actual.Attribute("PhysicalOp"), "operator type");
        // Independent approved input XML supplies the path, never an analyzer model or UI-derived expected.
        var input = SafeXmlHelper.ParseSafe(File.ReadAllText(_sample));
        var batchElement = input.Root!.Element(ns + "BatchSequence")!.Elements(ns + "Batch").ElementAt(batch - 1);
        var stmt = batchElement.Element(ns + "Statements")!.Elements().ElementAt(statement - 1);
        var plan = stmt.Descendants(ns + "QueryPlan").ElementAt(0);
        var operators = plan.Descendants(ns + "RelOp").ToArray();
        var original = operators.Single(n => (string?)n.Attribute("NodeId") == nodeId.ToString(CultureInfo.InvariantCulture));
        int ordinal = Array.IndexOf(operators, original) + 1;
        string path = string.Concat(original.AncestorsAndSelf().Reverse().Select(e => "/" + e.Name + "[" + (e.ElementsBeforeSelf(e.Name).Count() + 1) + "]"));
        var match = Regex.Match(SemanticAssertions.NormalizeSql(source), @"XML：(?<path>[^；\r\n]+)；[^\r\n]*\n(?<scope>[^\r\n]+)");
        Is(match.Success, "source path and identity present"); SemanticAssertions.Equal(path, match.Groups["path"].Value, "full source XML path");
        SemanticAssertions.Equal(documentHash + $"/B{batch}/S{statement}/Q1/N{nodeId}/O{ordinal}", match.Groups["scope"].Value, "complete document/batch/statement/query/operator identity");
        var file = Regex.Match(source, @"^来源：(?<file>[^；\r\n]+)；");
        Is(file.Success && Path.GetFullPath(file.Groups["file"].Value).Equals(_sample, StringComparison.OrdinalIgnoreCase), "source file");
        foreach (var attribute in original.Attributes()) SemanticAssertions.Equal(attribute.Value, (string?)actual.Attribute(attribute.Name), "operator original attribute " + attribute.Name);
        return new { Sql = actualSql, Xml = actualXml, Source = source, Node = Describe(graphNode), Frame = Frame("plan-source") };
    }

    private void AsyncStates()
    {
        Import("deadlock_multiple_events.xdl", false);
        Requirement("U08", () =>
        {
            try
            {
                _observeAsyncStates = true;
                Leaf("U08", "Event2", "Switch to event2; p3/p4 replace p1/p2 and source belongs to event2", () => SwitchEvent(2));
                Leaf("U08", "Event1Return", "Immediately return to event1 with no stale event2 source", () => SwitchEvent(1));
                Leaf("U08", "Event2Return", "Immediately return to event2 with complete current identity", () => SwitchEvent(2));
            }
            finally { _observeAsyncStates = false; }
            Leaf("U08", "SwitchIntermediateStates", "Actual pending analysis state observed during consecutive event switching", () =>
                _busyEventObserved ? new { Samples = _asyncObservations.ToArray(), ObservedPending = true } : Unobservable("EVENT_INTERMEDIATE_STATE_NOT_OBSERVED; final selected rows do not prove an intermediate loading event"));
            Leaf("U08", "MissingEventFields", "Missing event SQL and stack explicitly reported without old content", () =>
            { DeadlockTab("SQL · inputbuf"); string sql = Reader("SqlEvidenceReader"); SemanticAssertions.Equal("当前进程未采集 inputbuf；不借用执行栈或其他进程 SQL。", sql, "event missing SQL");
                DeadlockTab("执行栈 · executionStack"); string stack = Reader("StackEvidenceReader"); SemanticAssertions.Equal("当前进程未采集 executionStack。", stack, "event missing stack"); return new { Sql = sql, Stack = stack }; });
            Leaf("U08", "NoVictim", "No-victim fixture does not invent selected victim", () =>
            { Import("no-victim.xdl", false, report: false); Is(!Id(Workspace(), "VictimSelector").IsEnabled, "no victim is not guessed"); return new { Selector = Describe(Id(Workspace(), "VictimSelector")), SelectedProcess = SelectedProcessId() }; });
            foreach (var sample in new[] { (Item: "Empty", File: "empty.xdl", Status: ""), (Item: "ReadFailure", File: "malformed.xdl", Status: "分析失败"), (Item: "Partial", File: "partial.xdl", Status: "部分完成") })
                Leaf("U08", sample.Item, "Actual " + sample.File + " status and current rows", () =>
                {
                    Import(sample.File, false, report: false); string status = Id(_window, "AnalysisStatusText").Name; Is(!string.IsNullOrWhiteSpace(status), "actual operation status present");
                    if (sample.Item == "Empty") Is(Rows("DeadlockProcessesList").Length == 0, "empty input has no stale rows");
                    else SemanticAssertions.Equal(sample.Status, status, "expected actual operation state");
                    return new { File = sample.File, Status = status, Rows = Rows("DeadlockProcessesList").Select(Describe).ToArray(), Frame = Frame("state-" + sample.Item) };
                });
            Leaf("U08", "Cancellation", "Cancel actual pending operation and observe completed cancellation", () =>
            {
                try
                {
                    _observeAsyncStates = true; Import("cancel-workload.xdl", false, report: false, waitForCompletion: false);
                    var cancel = Name(_window, "取消当前分析", ControlType.Button); ObserveAsyncState("before-cancel");
                    if (!cancel.IsEnabled) return Unobservable("CANCELLATION_NOT_OBSERVED; workload already settled, no cancel action inferred");
                    string before = Id(_window, "AnalysisStatusText").Name; Click(cancel);
                    Wait("Canceled actual operation", () => Id(_window, "AnalysisStatusText").Name == "已取消");
                    string after = Id(_window, "AnalysisStatusText").Name; NativeReadback.CancellationCompleted(after);
                    return new { Before = before, After = after, CancelEnabled = Name(_window, "取消当前分析", ControlType.Button).IsEnabled };
                }
                finally { _observeAsyncStates = false; }
            });
            Leaf("U08", "Recovery", "Independent normal import after async/error/cancel observations", () =>
            { Import("imp13_overlapping_deadlock.xdl", false, report: false); return ProcessEvidence("a"); });
        });
    }

    private object SwitchEvent(int index)
    {
        var selector = Id(Workspace(), "XelDeadlockSelector");
        ObserveAsyncState("event-" + index + "-before");
        if (selector.Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value != ExpandCollapseState.Expanded) Click(selector);
        Wait("Events expanded", () => Id(Workspace(), "XelDeadlockSelector").Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value == ExpandCollapseState.Expanded);
        var expectedTime = DateTimeOffset.Parse(index == 2 ? "2026-09-08T08:01:00+08:00" : "2026-09-08T08:00:00+08:00", CultureInfo.InvariantCulture);
        var labels = Id(Workspace(), "XelDeadlockSelector").FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(e => e.Name).Distinct(StringComparer.Ordinal)
            .Where(label => DateTimeOffset.TryParse(label, CultureInfo.CurrentCulture, DateTimeStyles.None, out var parsed) && parsed == expectedTime).ToArray();
        if (labels.Length != 1) throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "EVENT_TIMESTAMP_LABEL_NOT_UNIQUE; no index fallback");
        var selection = Combo("XelDeadlockSelector", labels.Single()); Is(!selection.Expanded.AlreadySelected, "event actually switches");
        string victim = index == 2 ? "p3" : "p1"; string[] expectedIds = index == 2 ? ["p3", "p4"] : ["p1", "p2"];
        Wait("New event victim selected", () => Rows("DeadlockProcessesList").Any(r => Labels(r).Contains(victim, StringComparer.Ordinal)));
        var ids = Rows("DeadlockProcessesList").SelectMany(Labels).Where(text => text is "p1" or "p2" or "p3" or "p4").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        Is(ids.SequenceEqual(expectedIds, StringComparer.Ordinal), "only new event processes appear");
        Is(ProcessRow(victim).Patterns.SelectionItem.Pattern.IsSelected.Value, "new event victim selected");
        EvidenceVisible(true); DeadlockTab("XML"); var xml = XmlReader("XmlEvidenceReader"); SemanticAssertions.Equal(victim, (string?)xml.Attribute("id"), "current event process source");
        string source = Source("原始 XML 来源"); SemanticAssertions.FileAndEvent(source, _sample, index); ObserveAsyncState("event-" + index + "-after");
        return new { Selection = selection, ProcessIds = ids, Xml = xml.ToString(), Source = source, Status = Id(_window, "AnalysisStatusText").Name };
    }

    private void Matrix(bool plan)
    {
        Import(plan ? "imp10_scoped_identities.sqlplan" : "large.xdl", plan);
        Requirement("U09", () =>
        {
            Leaf("U09", "Reading", "Configured sample with full original source and readback", () =>
            {
                if (plan)
                {
                    Combo("StatementSelector", "Statement 1 · StmtSimple · ID 1 · QueryPlan 1"); return PlanOperator(1, "Table Scan", 1, "SELECT Id FROM sales.T;");
                }
                if (!Visible("ObjectPanel")) Click(Id(Workspace(), "ToggleLeftBtn"));
                Wait("Large graph rows", () => Rows("DeadlockProcessesList").Length == _expected.LargeProcesses);
                Select(ProcessRow("p0")); EvidenceVisible(true); DeadlockTab("SQL · inputbuf");
                string sql = Reader("SqlEvidenceReader"), source = Source("inputbuf 来源"); SemanticAssertions.Sql(sql, "SELECT synthetic"); SemanticAssertions.FileAndEvent(source, _sample, 1);
                return new { Sql = sql, Source = source, ProcessRows = Rows("DeadlockProcessesList").Length, InputResourceCount = _expected.LargeResources,
                    InputSHA256 = EvidenceBundle.Hash(_sample), Frame = Frame("matrix-read") };
            });
            Leaf("U09", "Browse", "Actual operator browsing or large-graph wheel changes with current source", () =>
            {
                if (plan) return new { Root = PlanOperator(0, "Nested Loops", 1, "SELECT Id FROM sales.T;"), Leaf = PlanOperator(1, "Table Scan", 1, "SELECT Id FROM sales.T;") };
                var observations = new List<object>(); var watch = System.Diagnostics.Stopwatch.StartNew();
                foreach (int delta in new[] { 120, 120, -120, -120 })
                {
                    var before = ObserveGraph(); ZoomCanvas(delta); var after = ObserveGraph(); NativeObservationAssertions.Zoomed(before, after);
                    observations.Add(new { Before = before, After = after, Delta = delta });
                }
                return new { Observations = observations, InteractionMs = watch.Elapsed.TotalMilliseconds, PerformanceClaim = "Synthetic sample only", Frame = Frame("matrix-browse") };
            });
            foreach (var key in new (string Id, ushort[] Keys)[] { ("Tab", [9]), ("ShiftTab", [16, 9]), ("F6", [0x75]), ("ShiftF6", [16, 0x75]) })
                Leaf("U09", key.Id, "Actual visible owned focus after keyboard action", () =>
                { Keys(key.Keys); return new { Focus = FocusedOwned(), Frame = Frame("matrix-focus-" + key.Id) }; });
            Leaf("U09", "Panels", "Current configuration permits actual side-panel access and closing", () => MatrixPanels(plan));
            Leaf("U09", "Splitter", "Native splitter key changes actual associated panel dimensions", () => MatrixSplitter(plan));
            Leaf("U09", "NativeResize", "One continuous native right-border drag with three actual intermediate sizes", () =>
            {
                if (!NativeDesktop.GetWindowRect((nint)_identity.Hwnd, out var initial)) throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                var sizes = new List<Rectangle> { initial.Rectangle }; object? middleFrame = null;
                try
                {
                    _sequence++;
                    var delivery = NativeDesktop.ResizeContinuously(_identity, initial.Rectangle, Math.Max(30, initial.Rectangle.Width / 10), (index, observed) =>
                    { sizes.Add(observed); if (index == 1) middleFrame = Frame("continuous-resize-middle"); }, RecordAction);
                    if (delivery == null) return Unobservable("RELIABLE_BORDER_HIT_TEST_UNAVAILABLE; no SetWindowPos gesture substitute");
                    NativeObservationAssertions.ContinuousResize(sizes);
                    return new { Sizes = sizes, Delivery = delivery, MiddleFrame = middleFrame, FinalFrame = Frame("continuous-resize-final") };
                }
                finally
                {
                    if (!NativeDesktop.SetWindowPos((nint)_identity.Hwnd, 0, initial.Left, initial.Top, initial.Rectangle.Width, initial.Rectangle.Height, 0x0004))
                        throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                }
            });
            Leaf("U09", "ConfigurationRestored", "Restored physical configuration exactly matches request", Configure);
        });
    }

    private object MatrixPanels(bool plan)
    {
        if (plan)
        {
            var button = Id(Workspace(), "IssuesPaneButton"); bool wasOpen = button.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.On;
            if (!wasOpen) Click(button);
            Wait("Matrix issues content appears", () => Visible("DiagnosticIssuesGrid"));
            object opened = Describe(Id(Workspace(), "DiagnosticIssuesGrid"));
            Click(Id(Workspace(), "IssuesPaneButton")); Wait("Matrix issues content collapses", () => !Visible("DiagnosticIssuesGrid"));
            if (wasOpen) Click(Id(Workspace(), "IssuesPaneButton"));
            return new { Opened = opened, RestoredToggle = Id(Workspace(), "IssuesPaneButton").Patterns.Toggle.Pattern.ToggleState.Value.ToString(), Frame = Frame("matrix-plan-panels") };
        }
        bool original = Visible("ObjectPanel"); Click(Id(Workspace(), "ToggleLeftBtn"));
        Wait("Matrix object panel toggles", () => Visible("ObjectPanel") != original);
        var changed = new { ObjectPanel = Visible("ObjectPanel"), DetailPanel = Visible("DetailPanel") };
        Click(Id(Workspace(), "ToggleLeftBtn")); Wait("Matrix object panel returns", () => Visible("ObjectPanel") == original);
        return new { Changed = changed, Restored = Visible("ObjectPanel"), Frame = Frame("matrix-deadlock-panels") };
    }

    private object MatrixSplitter(bool plan)
    {
        string splitterId = plan ? "RightSplitter" : "EvidenceSplitter", panelId = plan ? "RightPanel" : "EvidenceTabs";
        var splitter = Id(Workspace(), splitterId);
        if (splitter.IsOffscreen || !splitter.IsEnabled) return Unobservable("SPLITTER_UNAVAILABLE_AT_ACTUAL_CONFIGURATION");
        var before = Id(Workspace(), panelId).BoundingRectangle; Click(splitter); Keys(plan ? (ushort)0x25 : (ushort)0x26);
        Wait("Actual splitter changes size", () => Id(Workspace(), panelId).BoundingRectangle.Size != before.Size);
        var after = Id(Workspace(), panelId).BoundingRectangle;
        return new { Before = before, After = after, Focus = FocusedOwned(), Frame = Frame("matrix-splitter") };
    }
}
