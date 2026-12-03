namespace SqlXmlAnalyzer.UiTests;

// These values are observations of public UIA bounds/state, never model properties.
public sealed record NativeGraphObservation(string CanvasRuntimeId, Rectangle Canvas, Rectangle Viewport,
    IReadOnlyDictionary<string, Rectangle> Nodes, string? SelectedProcess, bool EvidenceVisible, string? EvidenceTab);

public static class NativeObservationAssertions
{
    private static void Require(bool actual, string assertion) => SemanticAssertions.Equal(true, actual, assertion);

    public static void ViewportPreserved(NativeGraphObservation before, NativeGraphObservation after)
    {
        Require(before.CanvasRuntimeId == after.CanvasRuntimeId, "same mounted graph canvas");
        Require(before.Canvas.Size == after.Canvas.Size, "graph scale preserved");
        Require(before.Canvas.Left - before.Viewport.Left == after.Canvas.Left - after.Viewport.Left
            && before.Canvas.Top - before.Viewport.Top == after.Canvas.Top - after.Viewport.Top, "graph pan preserved relative to its viewport");
    }

    public static void ScalePreserved(NativeGraphObservation before, NativeGraphObservation after)
    {
        Require(before.CanvasRuntimeId == after.CanvasRuntimeId, "same graph canvas");
        Require(before.Canvas.Size == after.Canvas.Size, "actual graph scale unchanged");
    }

    public static void Panned(NativeGraphObservation before, NativeGraphObservation after)
    {
        ScalePreserved(before, after);
        Require(before.Canvas.Left - before.Viewport.Left != after.Canvas.Left - after.Viewport.Left
            || before.Canvas.Top - before.Viewport.Top != after.Canvas.Top - after.Viewport.Top, "actual graph pan changed");
    }

    public static void Zoomed(NativeGraphObservation before, NativeGraphObservation after)
    {
        Require(before.CanvasRuntimeId == after.CanvasRuntimeId, "same graph canvas");
        Require(before.Canvas.Width > 0 && before.Canvas.Height > 0 && after.Canvas.Width > 0 && after.Canvas.Height > 0
            && before.Canvas.Size != after.Canvas.Size, "actual graph scale changed");
    }

    public static void SingleClick(NativeGraphObservation before, NativeGraphObservation after, string node)
    {
        ViewportPreserved(before, after);
        Require(after.SelectedProcess == node, "clicked process selected");
        Require(before.Nodes[node] == after.Nodes[node], "single click does not move node");
        Require(!before.EvidenceVisible && !after.EvidenceVisible, "single click does not open evidence");
    }

    public static void BelowThreshold(NativeGraphObservation before, NativeGraphObservation after, string node)
    {
        ViewportPreserved(before, after);
        Require(after.SelectedProcess == node, "below-threshold click selects the actual process");
        Require(before.Nodes[node] == after.Nodes[node], "below-threshold movement does not move node");
        Require(!before.EvidenceVisible && !after.EvidenceVisible, "below-threshold movement does not open evidence");
    }

    public static void NodeDrag(NativeGraphObservation before, NativeGraphObservation after, string node)
    {
        ViewportPreserved(before, after);
        Require(before.SelectedProcess == after.SelectedProcess, "node drag retains previous selection");
        Require(before.Nodes[node] != after.Nodes[node], "node drag changes node bounds");
        Require(!before.EvidenceVisible && !after.EvidenceVisible, "node drag never opens evidence");
    }

    public static void Fitted(NativeGraphObservation before, NativeGraphObservation after)
    {
        Zoomed(before, after);
        Require(after.Nodes.Count > 0 && after.Nodes.Values.All(after.Viewport.Contains), "fit brings all observed process nodes inside viewport");
    }

    public static void ContinuousResize(IReadOnlyList<Rectangle> actual)
    {
        Require(actual.Count >= 4, "initial plus three actual sizes observed during one held-button gesture");
        Require(actual.All(r => r.Height == actual[0].Height && r.Left == actual[0].Left && r.Top == actual[0].Top), "right-border drag preserves origin and height");
        Require(actual.Zip(actual.Skip(1)).All(pair => pair.First.Width > pair.Second.Width), "each intermediate width actually decreases");
    }

    public static void DiagnosticText(IEnumerable<string> rowLabels, string advice)
    {
        Require(rowLabels.Any(label => label.StartsWith("置信度：", StringComparison.Ordinal) && label.Length > "置信度：".Length), "actual diagnostic confidence present");
        Require(SemanticAssertions.NormalizeSql(advice).Split('\n').Contains("死锁 XML 是捕获时的依赖快照，不能还原真实发生顺序或单独证明根因。", StringComparer.Ordinal), "actual diagnostic limitation present");
    }
}

public sealed record NativeContinuousDelivery(int Requested, int Inserted, int IntermediateObservations, string Mechanism = "Win32.SendInput");

// The same boundary as ordinary NativeInput, with an explicit ledger for the one
// button intentionally held between movement/readback phases.
public static class NativeContinuousGesture
{
    public static NativeContinuousDelivery Execute(CaptureIdentity target, Point start, IReadOnlyList<Point> destinations,
        Rectangle screen, INativeInputBackend backend, Action<int> observeIntermediate, Action checkDeadline,
        Action<string, object>? record = null)
    {
        if (destinations.Count == 0) throw new ArgumentException("Continuous drag requires observed movement");
        bool ownDown = false; int requested = 0, inserted = 0, observations = 0;
        void Check()
        {
            checkDeadline(); var actual = backend.Observe(target);
            if (ownDown) actual = actual with { HeldKeys = actual.HeldKeys.Where(key => key != 1).ToArray() };
            NativeInput.Check(target, actual);
        }
        void Send(NativeEvent[] events, string phase)
        {
            Check(); uint count = backend.Send(events, cleanup: false);
            if (count > events.Length) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "INPUT_INVALID_INSERTED_COUNT");
            foreach (var input in events.Take((int)count))
                if (input.Kind == "Mouse") ownDown = input.Flags == 2;
            requested += events.Length; inserted += (int)count;
            record?.Invoke(phase, new { Requested = events.Length, Inserted = count, Win32Error = count == events.Length ? (int?)null : backend.LastError });
            if (count != events.Length) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "INPUT_CONTINUOUS_PARTIAL; no replay or unowned key cleanup");
            Check();
        }
        try
        {
            Send([NativeEvent.Move(start, screen), NativeEvent.Button(false)], "continuous-down");
            for (int index = 0; index < destinations.Count; index++)
            {
                Send([NativeEvent.Move(destinations[index], screen)], "continuous-move-" + index);
                observeIntermediate(index); Check(); observations++;
            }
            Send([NativeEvent.Button(true)], "continuous-up");
            return new(requested, inserted, observations);
        }
        finally
        {
            if (ownDown)
            {
                uint released = backend.Send([NativeEvent.Button(true)], cleanup: true);
                record?.Invoke("continuous-cleanup", new { Requested = 1, Inserted = released, OwnLeftButtonOnly = true });
                if (released != 1) HarnessLog.Event(LogLevel.Error, "INPUT_CONTINUOUS_RELEASE_FAILED", "Owned left-button release incomplete");
            }
        }
    }
}
