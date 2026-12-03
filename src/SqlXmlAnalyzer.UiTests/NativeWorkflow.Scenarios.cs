using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;

namespace SqlXmlAnalyzer.UiTests;

public sealed partial class NativeWorkflow
{
    private sealed class LiveTree(UIA3Automation automation) : ISelectionTree<AutomationElement>
    {
        public string Identity(AutomationElement n) => Runtime(n);
        public string Name(AutomationElement n) => n.Name;
        public string Type(AutomationElement n) => n.ControlType.ToString();
        public AutomationElement? Parent(AutomationElement n) => automation.TreeWalkerFactory.GetRawViewWalker().GetParent(n);
        public IEnumerable<AutomationElement> Descendants(AutomationElement n) => n.FindAllDescendants();
        public bool SupportsSelectionItem(AutomationElement n) => n.Patterns.SelectionItem.IsSupported;
        public AutomationElement? SelectionContainer(AutomationElement n) => n.Patterns.SelectionItem.Pattern.SelectionContainer.Value;
    }

    private SelectionCompletion Combo(string id, string label)
    {
        var tree = new LiveTree(_uia);
        var combo = Id(Workspace(), id);
        if (!combo.Patterns.ExpandCollapse.IsSupported || !combo.Patterns.Selection.IsSupported)
            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "COMBO_PATTERN_MISSING " + id);
        if (combo.Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value != ExpandCollapseState.Expanded) Click(combo);
        Wait("Expanded " + id, () => Id(Workspace(), id).Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value == ExpandCollapseState.Expanded);
        AutomationElement? item = null;
        Wait("Exact expanded label " + id, () => (item = SemanticSelection.Resolve(tree, Id(Workspace(), id), label, awaitingExpansionItems: true)) != null);
        string actualLabel = SemanticSelection.Label(tree, item!);
        SemanticAssertions.Equal(label, actualLabel, "expanded label");
        var lifetime = new SelectionLifetime(evidence.Result.RunId, _identity.ProcessId, _identity.ProcessStartTicks);
        var receipt = new SelectionReceipt(lifetime, Runtime(combo), Runtime(item!), Runtime(tree.SelectionContainer(item!)!), actualLabel,
            DateTimeOffset.UtcNow, item!.Patterns.SelectionItem.Pattern.IsSelected.Value);
        evidence.Write($"uia/combo-{++_sequence:000}-expanded.json", new { receipt, ObservationPhase = "Before native click; not a post-collapse label read" });
        Click(item);
        Wait("Collapsed " + id, () => Id(Workspace(), id).Patterns.ExpandCollapse.Pattern.ExpandCollapseState.Value == ExpandCollapseState.Collapsed);
        var current = Id(Workspace(), id);
        var selected = SemanticSelection.VerifyCurrent(tree, current, current.Patterns.Selection.Pattern.Selection.Value,
            n => n.Patterns.SelectionItem.Pattern.IsSelected.Value, lifetime, receipt, true);
        var completed = new SelectionCompletion(receipt, selected); evidence.Write($"uia/combo-{_sequence:000}-collapsed.json", completed); return completed;
    }

    private AutomationElement[] Rows(string id) => Id(Workspace(), id).FindAllChildren()
        .Where(e => e.ControlType is ControlType.ListItem or ControlType.DataItem).ToArray();
    private string[] Labels(AutomationElement e) => e.FindAllDescendants(cf => cf.ByControlType(ControlType.Text)).Select(n => n.Name).Distinct(StringComparer.Ordinal).ToArray();
    private AutomationElement ProcessRow(string id) => Unique(Rows("DeadlockProcessesList").Where(row => Labels(row).Any(text => text == id)), "process " + id);
    private AutomationElement GraphNode(string id) => Name(Id(Workspace(), "DeadlockGraphCanvas"), _originalExpected.Process(id).Identity);
    private string Reader(string id) => Read(Id(Workspace(), id));
    private string Source(string name) => Read(Name(Id(Workspace(), "EvidenceTabs"), name, ControlType.Edit));
    private void DeadlockTab(string name) => Tab(name, Id(Workspace(), "EvidenceTabs"));
    private object ProcessEvidence(string id, string? expectedSql = null)
    {
        Select(ProcessRow(id)); EvidenceVisible(true); DeadlockTab("SQL · inputbuf");
        string sql = Reader("SqlEvidenceReader"), source = Source("inputbuf 来源");
        var expected = _originalExpected.Process(id);
        SemanticAssertions.Sql(sql, expectedSql ?? expected.Sql);
        SemanticAssertions.ProcessSource(source, _sample, 1, expected, false);
        return new { Sql = sql, Source = source, Selection = Describe(ProcessRow(id)) };
    }
    private AutomationElement Relation(string rawId, string kind = "等待依赖（EdgeId）") => Unique(Rows("RelationsList").Where(row =>
        Labels(row).SelectMany(t => t.Split('\n')).Any(line => line.StartsWith(kind + " · ", StringComparison.Ordinal)) &&
        Labels(row).SelectMany(t => t.Split(new[] { " · ", "\n" }, StringSplitOptions.None)).Any(token => token == "原始 ID " + rawId)), "relation " + rawId + "/" + kind);
    private XElement XmlReader(string id) => SafeXmlHelper.ParseSafe(Reader(id)).Root ?? throw new InvalidDataException("UI XML has no root");
    private static void Is(bool value, string assertion) => SemanticAssertions.Equal(true, value, assertion);

    private string? SelectedProcessId()
    {
        var selected = Rows("DeadlockProcessesList").Where(r => r.Patterns.SelectionItem.IsSupported && r.Patterns.SelectionItem.Pattern.IsSelected.Value).ToArray();
        if (selected.Length == 0) return null;
        Is(selected.Length == 1, "one actual selected process row");
        var ids = SafeXmlHelper.ParseSafe(File.ReadAllText(_sample)).Descendants().Where(e => e.Name.LocalName == "process")
            .Select(e => (string?)e.Attribute("id")).Where(id => id != null).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var labels = Labels(selected.Single()).Where(ids.Contains).Distinct(StringComparer.Ordinal).ToArray();
        Is(labels.Length == 1, "selected row has one exact original process ID"); return labels.Single();
    }
    private NativeGraphObservation ObserveGraph(params string[] processIds)
    {
        var canvas = Id(Workspace(), "DeadlockGraphCanvas"); var viewport = Id(Workspace(), "DeadlockCanvasBorder");
        var nodes = new Dictionary<string, Rectangle>(StringComparer.Ordinal);
        foreach (string id in processIds) nodes.Add(id, GraphNode(id).BoundingRectangle);
        string? tab = null;
        if (Visible("EvidenceTabs"))
        {
            var selected = Id(Workspace(), "EvidenceTabs").FindAllChildren(cf => cf.ByControlType(ControlType.TabItem))
                .Where(t => t.Patterns.SelectionItem.IsSupported && t.Patterns.SelectionItem.Pattern.IsSelected.Value).ToArray();
            Is(selected.Length == 1, "one current evidence tab"); tab = selected.Single().Name;
        }
        var observation = new NativeGraphObservation(Runtime(canvas), canvas.BoundingRectangle, viewport.BoundingRectangle,
            nodes, SelectedProcessId(), Visible("EvidenceTabs"), tab);
        evidence.Write($"uia/graph-observation-{++_sequence:000}.json", new { evidence.Result.RunId, evidence.Result.AppManifestSHA256,
            evidence.Result.ProbeManifestSHA256, _identity, ObservedUtc = DateTimeOffset.UtcNow, Observation = observation });
        return observation;
    }
    private void EvidenceVisible(bool visible)
    {
        if (Visible("EvidenceTabs") != visible) Click(Id(Workspace(), "EvidenceToggle"));
        Wait("Evidence visibility " + visible, () => Visible("EvidenceTabs") == visible);
    }
    private object FocusedOwned(string? expectedId = null)
    {
        var focused = _uia.FocusedElement();
        Is(focused != null && focused.Properties.ProcessId.Value == _identity.ProcessId && !focused.IsOffscreen, "focus belongs to visible owned control");
        if (expectedId != null) SemanticAssertions.Equal(Runtime(Id(Workspace(), expectedId)), Runtime(focused!), "focus returns to expected public control");
        return Describe(focused!);
    }
    private System.Drawing.Point BlankCanvasPoint()
    {
        var canvas = Id(Workspace(), "DeadlockGraphCanvas"); var viewport = Id(Workspace(), "DeadlockCanvasBorder");
        Rectangle visible = Rectangle.Intersect(canvas.BoundingRectangle, viewport.BoundingRectangle);
        // Candidates are derived from this observed canvas; every candidate must hit the exact canvas in UIA.
        foreach (int denominator in new[] { 2, 3, 4, 5 })
            for (int y = 1; y < denominator; y++)
                for (int x = 1; x < denominator; x++)
                {
                    StepDeadline.ThrowIfExpired();
                    var point = new System.Drawing.Point(visible.Left + visible.Width * x / denominator, visible.Top + visible.Height * y / denominator);
                    var hit = _uia.FromPoint(point);
                    if (hit != null && hit.Properties.ProcessId.Value == _identity.ProcessId && Runtime(hit) == Runtime(canvas)) return point;
                }
        throw new ProbeIssue("NEEDS_REVIEW", "UNCONFIRMED", "CANVAS_BACKGROUND_NOT_RELIABLY_HIT; no gesture guessed");
    }
    private void PanCanvas()
    {
        var point = BlankCanvasPoint(); var canvas = Id(Workspace(), "DeadlockGraphCanvas");
        var viewport = Id(Workspace(), "DeadlockCanvasBorder").BoundingRectangle;
        int displacement = Math.Max(12, viewport.Width / 12);
        if (point.X + displacement >= viewport.Right) displacement = -displacement;
        var bounds = new Rectangle(point.X, point.Y, 1, 1); string runtime = Runtime(canvas);
        _sequence++;
        NativeDesktop.Drag(_identity, bounds, new(point.X + displacement, point.Y), RecordAction, () =>
        {
            var live = _uia.FromPoint(point);
            Is(live != null && Runtime(live) == runtime && live.Properties.ProcessId.Value == _identity.ProcessId, "canvas background still owns start point");
            return bounds;
        });
    }
    private void ZoomCanvas(int delta)
    {
        var point = BlankCanvasPoint(); string runtime = Runtime(Id(Workspace(), "DeadlockGraphCanvas"));
        var bounds = new Rectangle(point.X, point.Y, 1, 1); var before = Id(Workspace(), "DeadlockGraphCanvas").BoundingRectangle.Size;
        _sequence++; NativeDesktop.Wheel(_identity, bounds, delta, RecordAction, () =>
        {
            var live = _uia.FromPoint(point); Is(live != null && Runtime(live) == runtime, "wheel targets current canvas background"); return bounds;
        });
        Wait("Wheel changed graph scale", () => Id(Workspace(), "DeadlockGraphCanvas").BoundingRectangle.Size != before);
    }
    private object ResizeEvidenceReader()
    {
        var reader = Id(Workspace(), "SqlEvidenceReader"); var before = reader.BoundingRectangle;
        var graph = ObserveGraph("a", "b", "c"); Click(Id(Workspace(), "EvidenceSplitter")); Keys(0x26);
        Wait("Reader height increased", () => Id(Workspace(), "SqlEvidenceReader").BoundingRectangle.Height > before.Height);
        var after = Id(Workspace(), "SqlEvidenceReader").BoundingRectangle;
        NativeObservationAssertions.ViewportPreserved(graph, ObserveGraph("a", "b", "c"));
        return new { Before = before, After = after, Focus = FocusedOwned("EvidenceSplitter") };
    }
    private object HorizontalReaderScroll()
    {
        var reader = Id(Workspace(), "SqlEvidenceReader"); var toggle = Id(Workspace(), "SqlWrapToggle");
        if (toggle.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.On) Click(toggle);
        Wait("Wrapping disabled", () => Id(Workspace(), "SqlWrapToggle").Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.Off);
        var scrollable = reader.FindAllDescendants().Append(reader).Where(e => e.Patterns.Scroll.IsSupported).ToArray();
        if (scrollable.Length != 1) return Unobservable("READER_SCROLL_PATTERN_NOT_UNIQUE; horizontal offset cannot be read reliably");
        var scroll = scrollable.Single(); Click(reader); Keys(17, 36); // Ctrl+Home, then End on the long first line.
        double before = scroll.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value;
        Keys(35); Wait("Horizontal text offset changes", () => scroll.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value > before);
        double after = scroll.Patterns.Scroll.Pattern.HorizontalScrollPercent.Value;
        SemanticAssertions.Sql(Reader("SqlEvidenceReader"), _expected.LongSql);
        return new { BeforePercent = before, AfterPercent = after, Reader = Describe(reader), Frame = Frame("long-horizontal") };
    }

    private void DeadlockIdentity()
    {
        Import("imp13_overlapping_deadlock.xdl", false);
        Requirement("U01", () =>
        {
            Leaf("U01", "InitialIdentity", "Initial a; a/c victim markers; complete SPID/ECID rows and graph identities", () =>
            {
                Wait("Three process rows", () => Rows("DeadlockProcessesList").Length == 3);
                Is(ProcessRow("a").Patterns.SelectionItem.Pattern.IsSelected.Value, "initial victim a selected");
                var rows = new[] { "a", "b", "c" }.Select(id => new { Id = id, Labels = Labels(ProcessRow(id)), Node = Describe(GraphNode(id)) }).ToArray();
                Is(rows.Single(p => p.Id == "a").Labels.Any(s => s == "受害者"), "a victim marker");
                Is(rows.Single(p => p.Id == "c").Labels.Any(s => s == "受害者"), "c victim marker");
                return new { Rows = rows, InitialGraph = ObserveGraph("a", "b", "c"), Frame = Frame("initial-identity") };
            });
            Leaf("U01", "VictimC", "Actual a to c switch and full source", () =>
            { var selected = Combo("VictimSelector", "c"); Is(!selected.Expanded.AlreadySelected, "actual victim switch to c"); return new { Selection = selected, Reader = ProcessEvidence("c") }; });
            Leaf("U01", "VictimA", "Actual c to a switch and full source", () =>
            { var selected = Combo("VictimSelector", "a"); Is(!selected.Expanded.AlreadySelected, "actual victim switch to a"); return new { Selection = selected, Reader = ProcessEvidence("a") }; });
            Leaf("U01", "SameSpidDifferentEcid", "a and b remain distinct despite SPID51", () =>
            { var a = ProcessEvidence("a"); var b = ProcessEvidence("b"); DeadlockTab("XML"); var xml = XmlReader("XmlEvidenceReader");
                SemanticAssertions.Equal("51", (string?)xml.Attribute("spid"), "b SPID"); SemanticAssertions.Equal("1", (string?)xml.Attribute("ecid"), "b ECID"); return new { A = a, B = b, Xml = xml.ToString() }; });
        });
        Requirement("U04", () =>
        {
            Leaf("U04", "WaitRelation", "key-ac is a waits c X/X; selecting relation does not invoke an endpoint", () =>
            {
                ProcessEvidence("a"); Tab("当前选择"); Select(Relation("key-ac"));
                string facts = Reader("SelectionFactsReader"); Is(facts.StartsWith("等待依赖（EdgeId） · ", StringComparison.Ordinal), "current object is exact relation, not endpoint");
                DeadlockTab("XML"); var xml = XmlReader("XmlEvidenceReader");
                SemanticAssertions.Equal("key-ac", (string?)xml.Attribute("id"), "raw key-ac resource");
                var owner = xml.Element("owner-list")!.Elements("owner").Single(); var waiter = xml.Element("waiter-list")!.Elements("waiter").Single();
                SemanticAssertions.Equal("c", (string?)owner.Attribute("id"), "owner"); SemanticAssertions.Equal("a", (string?)waiter.Attribute("id"), "waiter");
                SemanticAssertions.Equal("X", (string?)owner.Attribute("mode"), "held mode"); SemanticAssertions.Equal("X", (string?)waiter.Attribute("mode"), "requested mode");
                string source = Source("原始 XML 来源"); SemanticAssertions.FileAndEvent(source, _sample, 1);
                return new { Facts = facts, Relation = Labels(Relation("key-ac")), Xml = xml.ToString(), Source = source, SelectedProcess = SelectedProcessId() };
            });
            Leaf("U04", "ExplicitOwner", "Owner action selects c and transfers focus to current facts", () =>
            { Click(Name(Workspace(), "查看持有者", ControlType.Button)); Is(ProcessRow("c").Patterns.SelectionItem.Pattern.IsSelected.Value, "explicit owner c");
                return new { Selected = Describe(ProcessRow("c")), Facts = Reader("SelectionFactsReader"), Focus = FocusedOwned("SelectionFactsReader") }; });
            Leaf("U04", "DistinctResource", "Same-name key-cb retains different raw identity and source", () =>
            { Select(Relation("key-cb")); DeadlockTab("XML"); var xml = XmlReader("XmlEvidenceReader"); SemanticAssertions.Equal("key-cb", (string?)xml.Attribute("id"), "raw key-cb");
                string source = Source("原始 XML 来源"); SemanticAssertions.FileAndEvent(source, _sample, 1); return new { Xml = xml.ToString(), Source = source }; });
            Leaf("U04", "RawSingleEndpoint", "Raw LinkId supplies one endpoint and never invents the other", () =>
            {
                ProcessEvidence("a"); Tab("当前选择"); var link = Relation("key-ac", "原始等待链接（LinkId）"); var labels = Labels(link); Select(link);
                string facts = Reader("SelectionFactsReader"); Is(facts.StartsWith("原始等待链接（LinkId） · ", StringComparison.Ordinal), "raw LinkId selected");
                Is(facts.Split('\n').Contains("持有：此关系未提供持有者", StringComparer.Ordinal), "raw waiter does not invent owner");
                Is(!Name(Workspace(), "查看持有者", ControlType.Button).IsEnabled && Name(Workspace(), "查看等待者", ControlType.Button).IsEnabled, "one enabled endpoint only");
                DeadlockTab("XML"); var xml = XmlReader("XmlEvidenceReader"); SemanticAssertions.Equal("waiter", xml.Name.LocalName, "raw waiter XML");
                SemanticAssertions.Equal("a", (string?)xml.Attribute("id"), "raw waiter id"); SemanticAssertions.Equal("X", (string?)xml.Attribute("mode"), "raw waiter mode");
                string source = Source("原始 XML 来源"); SemanticAssertions.FileAndEvent(source, _sample, 1);
                return new { Labels = labels, Facts = facts, Xml = xml.ToString(), Source = source };
            });
        });
        Requirement("U07", () =>
        {
            string advice = "", xml = "", source = ""; string[] rowLabels = [];
            Leaf("U07", "DiagnosticEvidence", "Diagnostic confidence, limitation and exact range-lock source", () =>
            {
                Tab("诊断建议"); var row = Unique(Rows("DeadlockPatternsListBox").Where(r => Labels(r).Any(t => t == _expected.DiagnosticTitle)), "diagnostic exact title");
                Select(row); rowLabels = Labels(row); var selected = Combo("DeadlockEvidenceSelector", _expected.EvidenceLabel);
                advice = Reader("DeadlockPatternDetail"); NativeObservationAssertions.DiagnosticText(rowLabels, advice);
                DeadlockTab("XML"); xml = Reader("XmlEvidenceReader"); source = Source("原始 XML 来源");
                SemanticAssertions.FileAndEvent(source, _sample, 1);
                Is(SafeXmlHelper.ParseSafe(xml).DescendantsAndSelfRoot().Any(e => (string?)e.Attribute("id") == "key-cb"), "range owner evidence belongs to key-cb");
                return new { Selected = selected, Labels = rowLabels, Advice = advice, Xml = xml, Source = source };
            });
            Leaf("U07", "ManualObject", "Manual process is not labeled as selected diagnostic evidence", () =>
            {
                var process = ProcessEvidence("a"); Tab("诊断建议");
                string expectedContext = "当前保留诊断：" + _expected.DiagnosticTitle + "；当前对象为手动选择，未标作该诊断证据。";
                var context = Name(Workspace(), expectedContext, ControlType.Text);
                SemanticAssertions.Equal(advice, Reader("DeadlockPatternDetail"), "manual navigation preserves diagnostic advice");
                Is(Source("inputbuf 来源") != source, "manual process source differs from diagnostic resource");
                return new { Process = process, Context = Describe(context), Advice = Reader("DeadlockPatternDetail") };
            });
            Leaf("U07", "ReturnEvidence", "Original diagnostic, confidence, advice, XML and source restored", () =>
            {
                var row = Unique(Rows("DeadlockPatternsListBox").Where(r => Labels(r).Any(t => t == _expected.DiagnosticTitle)), "return diagnostic"); Select(row);
                var returned = Combo("DeadlockEvidenceSelector", _expected.EvidenceLabel); DeadlockTab("XML");
                Is(rowLabels.SequenceEqual(Labels(row), StringComparer.Ordinal), "diagnostic confidence/severity unchanged");
                SemanticAssertions.Equal(advice, Reader("DeadlockPatternDetail"), "diagnostic advice retained");
                SemanticAssertions.Equal(source, Source("原始 XML 来源"), "diagnostic source restored"); SemanticAssertions.Equal(xml, Reader("XmlEvidenceReader"), "diagnostic XML restored");
                return new { Returned = returned, Advice = Reader("DeadlockPatternDetail"), Xml = Reader("XmlEvidenceReader"), Source = Source("原始 XML 来源") };
            });
        });
    }

    private void DeadlockInteraction()
    {
        Import("imp13_overlapping_deadlock.xdl", false);
        Requirement("U02", () =>
        {
            Leaf("U02", "SingleClick", "Single click selects b; node, viewport and closed panel unchanged", () =>
            {
                Select(ProcessRow("a")); EvidenceVisible(false); var before = ObserveGraph("a", "b", "c");
                Click(GraphNode("b")); Wait("single click selected b", () => ProcessRow("b").Patterns.SelectionItem.Pattern.IsSelected.Value);
                var after = ObserveGraph("a", "b", "c"); NativeObservationAssertions.SingleClick(before, after, "b"); return new { Before = before, After = after };
            });
            Leaf("U02", "BelowThreshold", "Below strict WPF DIP threshold: node and viewport unchanged; panel remains closed", () =>
            {
                Select(ProcessRow("a")); EvidenceVisible(false); var before = ObserveGraph("a", "b", "c"); var b = GraphNode("b"); var bounds = b.BoundingRectangle;
                var threshold = NativeDesktop.DragThreshold(_identity); Is(!threshold.Exceeded(1, 0), "one physical pixel is below actual WPF threshold");
                _sequence++; NativeDesktop.Drag(_identity, bounds, new(bounds.Left + bounds.Width / 2 + 1, bounds.Top + bounds.Height / 2), RecordAction, BoundsAtDelivery(b));
                var after = ObserveGraph("a", "b", "c"); NativeObservationAssertions.BelowThreshold(before, after, "b"); return new { Threshold = threshold, Before = before, After = after };
            });
            Leaf("U02", "Drag", "Above threshold moves b, retains a, leaves viewport and evidence unchanged", () =>
            {
                Select(ProcessRow("a")); EvidenceVisible(false); var before = ObserveGraph("a", "b", "c"); var b = GraphNode("b"); var bounds = b.BoundingRectangle;
                var threshold = NativeDesktop.DragThreshold(_identity); int displacement = checked((int)Math.Ceiling(threshold.HorizontalPixels) + 10);
                Is(threshold.Exceeded(displacement, 0), "strict drag threshold exceeded");
                _sequence++; NativeDesktop.Drag(_identity, bounds, new(bounds.Left + bounds.Width / 2 + displacement, bounds.Top + bounds.Height / 2), RecordAction, BoundsAtDelivery(b));
                Wait("Node moved", () => GraphNode("b").BoundingRectangle != bounds);
                var after = ObserveGraph("a", "b", "c"); NativeObservationAssertions.NodeDrag(before, after, "b"); return new { Threshold = threshold, Before = before, After = after };
            });
            Leaf("U02", "DoubleClickVisible", "One native double-click sequence selects b and opens actual evidence", () =>
            {
                EvidenceVisible(false); var before = ObserveGraph("a", "b", "c"); var b = GraphNode("b");
                _sequence++; NativeDesktop.DoubleClick(_identity, b.BoundingRectangle, RecordAction, BoundsAtDelivery(b));
                Wait("Double-click evidence", () => Visible("EvidenceTabs") && ProcessRow("b").Patterns.SelectionItem.Pattern.IsSelected.Value);
                var after = ObserveGraph("a", "b", "c"); return new { Before = before, After = after, Frame = Frame("double-click") };
            });
            Subcheck("U02", "HandlerCount", "Double-click handler invoked exactly once", "NOT_OBSERVABLE", "NEEDS_REVIEW", "EVIDENCE_INSUFFICIENT");
        });
        Requirement("U03", () =>
        {
            Leaf("U03", "Pan", "Native drag begins only on exact current canvas background and changes pan", () =>
            { EvidenceVisible(false); var before = ObserveGraph("a", "b", "c"); PanCanvas(); var after = ObserveGraph("a", "b", "c"); NativeObservationAssertions.Panned(before, after); return new { Before = before, After = after }; });
            Leaf("U03", "Zoom", "Native wheel changes actual graph scale", () =>
            { var before = ObserveGraph("a", "b", "c"); ZoomCanvas(120); var after = ObserveGraph("a", "b", "c"); NativeObservationAssertions.Zoomed(before, after); return new { Before = before, After = after }; });
            Leaf("U03", "OrdinarySelection", "Ordinary selection after user pan/zoom does not change viewport", () =>
            { var before = ObserveGraph("a", "b", "c"); Select(ProcessRow("a")); var after = ObserveGraph("a", "b", "c"); NativeObservationAssertions.ViewportPreserved(before, after); return new { Before = before, After = after }; });
            Leaf("U03", "LocateSelection", "Explicit locate moves viewport without changing actual scale", () =>
            { var before = ObserveGraph("a", "b", "c"); Click(Name(Workspace(), "定位选中", ControlType.Button)); var after = ObserveGraph("a", "b", "c"); NativeObservationAssertions.Panned(before, after); return new { Before = before, After = after }; });
            Leaf("U03", "LocateVictim", "Victim locate selects actual victim and preserves scale", () =>
            { Select(ProcessRow("b")); PanCanvas(); var before = ObserveGraph("a", "b", "c"); Is(before.SelectedProcess == "b", "locate begins on non-victim b");
                Click(Name(Workspace(), "定位受害者", ControlType.Button)); var after = ObserveGraph("a", "b", "c"); NativeObservationAssertions.Panned(before, after);
                Is(_expected.Victims.Contains(after.SelectedProcess), "located process is independently expected victim"); return new { Before = before, After = after }; });
            Leaf("U03", "Fit", "Explicit fit changes scale and observed nodes fit inside real viewport", () =>
            { var before = ObserveGraph("a", "b", "c"); Click(Name(Workspace(), "🔍 适屏", ControlType.Button)); var after = ObserveGraph("a", "b", "c"); NativeObservationAssertions.Fitted(before, after); return new { Before = before, After = after, Frame = Frame("fit") }; });
        });
        Requirement("U05", () =>
        {
            Leaf("U05", "LongInput", "Independent synthetic long inputbuf and original source", () =>
            { Import("long-missing.xdl", false, report: false); return ProcessEvidence("a", _expected.LongSql); });
            Leaf("U05", "ResizeReader", "Native splitter keyboard increases actual reader height", () => ResizeEvidenceReader());
            Leaf("U05", "HorizontalScroll", "Long line scrolls horizontally via native keyboard with actual readback", () => HorizontalReaderScroll());
            Leaf("U05", "FullCopy", "Native Ctrl+A/C copies the complete independent long inputbuf", () =>
            { Click(Id(Workspace(), "SqlEvidenceReader")); string copied = CopyCurrentReader(); NativeReadback.FullCopy(copied, _expected.LongSql); return new { CopiedCharacters = copied.Length, Matches = true, ExpectedCharacters = _expected.LongSql.Length }; });
            Leaf("U05", "Wrap", "Wrap toggles actual state while preserving every source character", () =>
            {
                var toggle = Id(Workspace(), "SqlWrapToggle"); var before = toggle.Patterns.Toggle.Pattern.ToggleState.Value;
                Click(toggle); Wait("wrap state changed", () => Id(Workspace(), "SqlWrapToggle").Patterns.Toggle.Pattern.ToggleState.Value != before);
                SemanticAssertions.Sql(Reader("SqlEvidenceReader"), _expected.LongSql);
                return new { Before = before.ToString(), After = Id(Workspace(), "SqlWrapToggle").Patterns.Toggle.Pattern.ToggleState.Value.ToString(), Frame = Frame("long-wrap") };
            });
            Leaf("U05", "StackPresent", "a actual frame source is present before navigating to missing stack", () =>
            { DeadlockTab("执行栈 · executionStack"); string stack = Reader("StackEvidenceReader"); Is(stack.Contains("frame 1", StringComparison.Ordinal) && stack.Contains("SELECT synthetic", StringComparison.Ordinal), "a original frame present"); return new { Stack = stack, Source = Source("executionStack 来源") }; });
            Leaf("U05", "MissingFields", "b missing inputbuf/stack explicitly reported with no old text", () =>
            {
                Select(ProcessRow("b")); DeadlockTab("SQL · inputbuf"); string sql = Reader("SqlEvidenceReader");
                SemanticAssertions.Equal("当前进程未采集 inputbuf；不借用执行栈或其他进程 SQL。", sql, "missing inputbuf message");
                DeadlockTab("执行栈 · executionStack"); string stack = Reader("StackEvidenceReader"); SemanticAssertions.Equal("当前进程未采集 executionStack。", stack, "missing stack message");
                return new { Sql = sql, Stack = stack, Source = Source("executionStack 来源") };
            });
            Leaf("U05", "LongResource", "Full object name preserved; resource SQL asks for process instead of reusing text", () =>
            {
                Select(ProcessRow("a")); Tab("当前选择"); Select(Relation("key-ac")); DeadlockTab("XML"); var xml = XmlReader("XmlEvidenceReader");
                SemanticAssertions.Equal(_expected.LongObject, (string?)xml.Attribute("objectname"), "long object preserved");
                DeadlockTab("SQL · inputbuf"); string sql = Reader("SqlEvidenceReader");
                SemanticAssertions.Equal("当前为资源或等待依赖；请通过关系中的“查看等待者／持有者”选择进程。", sql, "resource never supplies process SQL");
                return new { Xml = xml.ToString(), Sql = sql, Frame = Frame("long-resource") };
            });
        });
        Requirement("U06", () =>
        {
            Leaf("U06", "Prepare", "Current a inputbuf and graph observation", () =>
            { Select(ProcessRow("a")); EvidenceVisible(true); DeadlockTab("SQL · inputbuf"); return new { Graph = ObserveGraph("a", "b", "c"), Source = Source("inputbuf 来源") }; });
            foreach (var tab in new[] { (Id: "StackTab", Name: "执行栈 · executionStack"), (Id: "XmlTab", Name: "XML"), (Id: "SqlTab", Name: "SQL · inputbuf") })
                Leaf("U06", tab.Id, "Native tab change preserves selected object and graph viewport", () =>
                { var before = ObserveGraph("a", "b", "c"); DeadlockTab(tab.Name); var after = ObserveGraph("a", "b", "c"); NativeObservationAssertions.ViewportPreserved(before, after); SemanticAssertions.Equal(before.SelectedProcess, after.SelectedProcess, "tab selection preserved"); SemanticAssertions.Equal(tab.Name, after.EvidenceTab, "actual selected tab"); return new { Before = before, After = after, Frame = Frame(tab.Id) }; });
            Leaf("U06", "Splitter", "Native splitter keyboard changes actual evidence height", () => ResizeEvidenceReader());
            Leaf("U06", "SpaceEnter", "Graph Space selects and Enter opens evidence", () =>
            { EvidenceVisible(false); Click(GraphNode("a")); Keys(32); Is(SelectedProcessId() == "a" && !Visible("EvidenceTabs"), "Space only selects"); Keys(13); Wait("Enter opens evidence", () => Visible("EvidenceTabs")); return new { Graph = ObserveGraph("a", "b", "c"), Focus = FocusedOwned("SqlEvidenceReader") }; });
            Leaf("U06", "CloseReturnFocus", "Closing evidence returns focus to graph opener and retains viewport/tab/source", () =>
            {
                var before = ObserveGraph("a", "b", "c"); string source = Source("inputbuf 来源"); EvidenceVisible(false);
                var focus = _uia.FocusedElement(); Is(focus != null && Runtime(focus) == Runtime(GraphNode("a")), "focus returns to graph opener");
                var closed = ObserveGraph("a", "b", "c"); NativeObservationAssertions.ViewportPreserved(before, closed);
                Keys(13); Wait("Graph Enter reopens evidence", () => Visible("EvidenceTabs")); var after = ObserveGraph("a", "b", "c"); NativeObservationAssertions.ViewportPreserved(before, after);
                SemanticAssertions.Equal(before.EvidenceTab, after.EvidenceTab, "tab retained"); SemanticAssertions.Equal(source, Source("inputbuf 来源"), "source retained"); return new { Before = before, Closed = closed, After = after, Focus = Describe(focus!) };
            });
            foreach (var key in new (string Id, ushort[] Keys)[] { ("Tab", [9]), ("ShiftTab", [16, 9]), ("F6", [0x75]), ("ShiftF6", [16, 0x75]), ("Down", [0x28]), ("Up", [0x26]) })
                Leaf("U06", key.Id, "Keyboard target remains an owned visible control; focus ring reviewed independently", () =>
                { var before = _uia.FocusedElement(); Keys(key.Keys); return new { Before = before == null ? null : Describe(before), After = FocusedOwned(), Frame = Frame("focus-" + key.Id) }; });
            Leaf("U06", "NarrowPanels", "Narrow configuration has mutually exclusive side panels without unmounting graph", () =>
            {
                string graph = Runtime(Id(Workspace(), "DeadlockGraphCanvas")); NativeDesktop.GetWindowRect((nint)_identity.Hwnd, out var original);
                try
                {
                    int width = Math.Min(original.Rectangle.Width, (int)(900 * NativeDesktop.GetDpiForWindow((nint)_identity.Hwnd) / 96));
                    if (!NativeDesktop.SetWindowPos((nint)_identity.Hwnd, 0, original.Left, original.Top, width, original.Rectangle.Height, 0x0004)) throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                    if (!Visible("ObjectPanel")) Click(Id(Workspace(), "ToggleLeftBtn")); if (!Visible("DetailPanel")) Click(Id(Workspace(), "ToggleRightBtn"));
                    Wait("Narrow panels exclusive", () => Visible("DetailPanel") && !Visible("ObjectPanel"));
                    SemanticAssertions.Equal(graph, Runtime(Id(Workspace(), "DeadlockGraphCanvas")), "graph remains mounted");
                    return new { Mechanism = "SetWindowPos configuration only", Metrics = NativeDesktop.WindowMetrics((nint)_identity.Hwnd), LeftVisible = Visible("ObjectPanel"), RightVisible = Visible("DetailPanel"), Frame = Frame("narrow-panels") };
                }
                finally { NativeDesktop.SetWindowPos((nint)_identity.Hwnd, 0, original.Left, original.Top, original.Rectangle.Width, original.Rectangle.Height, 0x0004); }
            });
        });
    }

    private string CopyCurrentReader()
    {
        uint initial = NativeDesktop.GetClipboardSequenceNumber(); var before = NativeReadback.ClipboardSnapshot(Clipboard.GetDataObject());
        if (NativeDesktop.GetClipboardSequenceNumber() != initial) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "CLIPBOARD_CHANGED_DURING_SNAPSHOT");
        uint own = initial;
        try
        {
            Keys(17, 65); Keys(17, 67);
            Wait("Clipboard changed after own copy", () => NativeDesktop.GetClipboardSequenceNumber() != initial);
            own = NativeDesktop.GetClipboardSequenceNumber();
            string actual = Clipboard.GetText(TextDataFormat.UnicodeText);
            if (NativeDesktop.GetClipboardSequenceNumber() != own) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "CLIPBOARD_CHANGED_DURING_READ");
            return actual;
        }
        finally
        {
            if (own != initial && NativeDesktop.GetClipboardSequenceNumber() == own)
            { if (before == null) Clipboard.Clear(); else Clipboard.SetDataObject(before, true); }
        }
    }
}

internal static class NativeXmlExtensions
{
    public static IEnumerable<XElement> DescendantsAndSelfRoot(this XDocument document) => document.Root?.DescendantsAndSelf() ?? [];
}
