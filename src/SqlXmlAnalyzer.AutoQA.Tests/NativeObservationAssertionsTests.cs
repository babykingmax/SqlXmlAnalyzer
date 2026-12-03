using System.Drawing;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class NativeObservationAssertionsTests
{
    private static NativeGraphObservation Graph(string selected = "a", bool evidence = false) => new("canvas", new(30, 40, 1600, 1200), new(10, 20, 600, 400),
        new Dictionary<string, Rectangle> { ["a"] = new(60, 80, 120, 80), ["b"] = new(250, 80, 120, 80) }, selected, evidence, null);

    [Fact]
    public void SingleClickRequiresSelectionNodeViewportAndClosedEvidence()
    {
        var before = Graph(); var after = Graph("b");
        NativeObservationAssertions.SingleClick(before, after, "b");
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.SingleClick(before, after with { EvidenceVisible = true }, "b"));
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.SingleClick(before, after with { Canvas = new(31, 40, 1600, 1200) }, "b"));
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.SingleClick(before, Graph("a"), "b"));
    }

    [Fact]
    public void DragCannotOpenEvidenceMoveViewportOrChangePreviousSelection()
    {
        var before = Graph();
        var after = before with { Nodes = new Dictionary<string, Rectangle>(before.Nodes) { ["b"] = new(280, 80, 120, 80) } };
        NativeObservationAssertions.NodeDrag(before, after, "b");
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.NodeDrag(before, after with { EvidenceVisible = true }, "b"));
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.NodeDrag(before, after with { SelectedProcess = "b" }, "b"));
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.NodeDrag(before, before, "b"));
    }

    [Fact]
    public void BelowThresholdClickRequiresTheClickedProcessToBeSelected()
    {
        var before = Graph();
        NativeObservationAssertions.BelowThreshold(before, Graph("b"), "b");
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.BelowThreshold(before, before, "b"));
    }

    [Fact]
    public void PanZoomAndLocateHaveDifferentObservableContracts()
    {
        var before = Graph(); var pan = before with { Canvas = new(80, 40, 1600, 1200) };
        NativeObservationAssertions.Panned(before, pan);
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.Panned(before, before));
        var zoom = pan with { Canvas = new(80, 40, 1760, 1320) };
        NativeObservationAssertions.Zoomed(pan, zoom);
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.Zoomed(pan, pan));
        NativeObservationAssertions.ScalePreserved(before, pan);
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.ScalePreserved(before, zoom));
    }

    [Fact]
    public void LayoutTranslationDoesNotInventViewportPan()
    {
        var before = Graph();
        var shiftedLayout = before with { Canvas = new(130, 140, 1600, 1200), Viewport = new(110, 120, 600, 400) };
        NativeObservationAssertions.ViewportPreserved(before, shiftedLayout);
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.ViewportPreserved(before, shiftedLayout with { CanvasRuntimeId = "rebuilt" }));
    }

    [Fact]
    public void FitNeedsBothChangedScaleAndAllNodeBoundsInActualViewport()
    {
        var before = Graph(); var fitted = before with { Canvas = new(10, 20, 800, 600) };
        NativeObservationAssertions.Fitted(before, fitted);
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.Fitted(before, before));
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.Fitted(before, fitted with { Nodes = new Dictionary<string, Rectangle> { ["a"] = new(1000, 800, 10, 10) } }));
    }

    [Fact]
    public void ResizeRequiresObservedDistinctIntermediateWidthsAtSameHeight()
    {
        NativeObservationAssertions.ContinuousResize([new(0, 0, 900, 600), new(0, 0, 850, 600), new(0, 0, 800, 600), new(0, 0, 750, 600)]);
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.ContinuousResize([new(0, 0, 900, 600), new(0, 0, 800, 600)]));
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.ContinuousResize([new(0, 0, 900, 600), new(0, 0, 900, 600), new(0, 0, 900, 600), new(0, 0, 800, 600)]));
    }

    [Fact]
    public void DiagnosticRequiresActualConfidenceLimitationsAndRestoredSource()
    {
        NativeObservationAssertions.DiagnosticText(["置信度：高"], "推荐措施: 检查\n死锁 XML 是捕获时的依赖快照，不能还原真实发生顺序或单独证明根因。");
        Assert.Throws<ProbeIssue>(() => NativeObservationAssertions.DiagnosticText(["严重度：警告"], "建议：检查"));
    }

    [Theory]
    [InlineData("U01")][InlineData("U03")][InlineData("U04")][InlineData("U05")][InlineData("U06")]
    [InlineData("U07")][InlineData("U08")][InlineData("U09")][InlineData("U10")]
    public void EveryRequirementRegistersLeafEvidenceAndMissingLeafCannotPass(string id)
    {
        string[] required = NativeSubchecks.Required(id); Assert.NotEmpty(required);
        var run = new RunResult { RunId = "r", AppManifestSHA256 = "app", ProbeManifestSHA256 = "probe" };
        foreach (string item in required.Skip(1)) run.Subchecks.Add(new("r", "app", "probe", id, item, "required", "observed", "PASS", "OBSERVED", DateTimeOffset.UtcNow, []));
        Assert.Equal("NOT_RUN", NativeSubchecks.Outcome(run, id));
    }

    [Fact]
    public void UnexpectedLeafCannotReplaceMissingRequiredObservation()
    {
        var run = new RunResult { RunId = "r", AppManifestSHA256 = "app", ProbeManifestSHA256 = "probe" };
        run.Subchecks.Add(new("r", "app", "probe", "U03", "InputInserted", "required", "observed", "PASS", "OBSERVED", DateTimeOffset.UtcNow, []));
        Assert.NotEqual("PASS", NativeSubchecks.Outcome(run, "U03"));
    }
}
