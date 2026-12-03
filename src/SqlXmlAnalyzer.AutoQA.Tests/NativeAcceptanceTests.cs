using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class NativeAcceptanceTests
{
    [Fact]
    public void MissingStrictGestureEvidenceCannotBecomeOuterPass()
    {
        string root = Path.Combine(Path.GetTempPath(), "AutoQA.Subchecks", Guid.NewGuid().ToString("N"));
        try
        {
            var result = new RunResult { RunId = "current", Mode = "Smoke", CaseId = "M1-DeadlockInteraction", AppManifestSHA256 = "app", ProbeManifestSHA256 = "probe" };
            result.Steps.AddRange(NativeAcceptance.Required(result.CaseId).Select(s => new StepResult(result.CaseId, s, "PASS", "NONE", "required", "actual", 1, DateTimeOffset.UtcNow, [])));
            new EvidenceBundle(root, result).Finish();
            Assert.NotEqual("PASS", result.FunctionalOutcome);
            Assert.NotEqual("PASS", result.Steps.Single(s => s.Step == "Workflow").Outcome);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Theory]
    [InlineData("1280x720-100-Light")]
    [InlineData("1366x768-125-Light")]
    [InlineData("1366x768-100-Dark-extra")]
    public void MatrixRejectsUndeclaredConfigurations(string id) => Assert.Throws<ArgumentException>(() => DisplayConfiguration.Parse(id));

    [Fact]
    public void GateRejectsHistoricalOrSemanticSuccess()
    {
        var gate = new RunResult { RunId = "m0", Mode = "Probe", CaseId = "M0-Desktop", ReadyForM1Ui = "YES", CompletedUtc = DateTimeOffset.UtcNow,
            AppManifestSHA256 = "app", ProbeManifestSHA256 = "probe", Outcome = "PASS", ExitCode = 0 };
        gate.Steps.AddRange(EvidenceBundle.UiGate.Select(s => new StepResult("M0-Desktop", s, "PASS", "NONE", "", "actual", 1, DateTimeOffset.UtcNow, [])));
        NativeAcceptance.RequireGate(gate, "app", "probe", "app", "probe");
        Assert.Throws<ProbeIssue>(() => NativeAcceptance.RequireGate(gate, "app", "old-probe", "app", "probe"));
        gate.InteractionMode = "UIA_SEMANTIC";
        Assert.Throws<ProbeIssue>(() => NativeAcceptance.RequireGate(gate, "app", "probe", "app", "probe"));
        gate.InteractionMode = "NATIVE_INPUT"; gate.Steps.RemoveAll(s => s.Step == "NativeInput");
        Assert.Throws<ProbeIssue>(() => NativeAcceptance.RequireGate(gate, "app", "probe", "app", "probe"));
    }

    [Fact]
    public void NativeWorkflowCannotPassWithMissingRequirementOrUnreviewedImage()
    {
        var required = NativeAcceptance.Required("M1-DeadlockIdentity");
        var steps = required.Select(s => new StepResult("M1-DeadlockIdentity", s, s == "VisualReview" ? "NEEDS_REVIEW" : "PASS", "NONE", "", "actual", 1, DateTimeOffset.UtcNow, [])).ToArray();
        Assert.Equal("NEEDS_REVIEW", EvidenceBundle.Aggregate(steps, required));
        Assert.Equal("NOT_RUN", EvidenceBundle.Aggregate(steps.Where(s => s.Step != "U07"), required));
    }

    [Fact]
    public void MatrixOnlyAttributesThisRunsActualCell()
    {
        var result = new RunResult { RunId = "current", Mode = "Matrix", CaseId = "M1-Matrix-Plan", ConfigurationId = "1366x768-100-Light", Outcome = "NEEDS_REVIEW", AppManifestSHA256 = "app", ProbeManifestSHA256 = "new-tool" };
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(NativeAcceptance.Matrix(result)));
        var cells = json.RootElement.GetProperty("Configurations").EnumerateArray().ToArray();
        Assert.Equal(12, cells.Length);
        Assert.Single(cells, c => c.GetProperty("Outcome").GetString() == "NEEDS_REVIEW");
        Assert.Equal(11, cells.Count(c => c.GetProperty("Outcome").GetString() == "NOT_RUN"));
    }
    [Fact]
    public void MatrixCannotAcceptEquivalentDipOrWrongActualScale()
    {
        var config = DisplayConfiguration.Parse("1366x768-150-Light");
        Assert.Throws<ProbeIssue>(() => config.Verify(911, 512, 144, "Light"));
        Assert.Throws<ProbeIssue>(() => config.Verify(1366, 768, 96, "Light"));
        Assert.Throws<ProbeIssue>(() => config.Verify(1366, 768, 144, "Dark"));
        config.Verify(1366, 768, 144, "Light");
    }
    [Fact]
    public void MatrixCannotPublishPassWithoutObservedConfiguration()
    {
        var result = new RunResult { RunId = "r", Mode = "Matrix", CaseId = "M1-Matrix-Plan", ConfigurationId = "1366x768-100-Light", Outcome = "PASS" };
        using var json = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(NativeAcceptance.Matrix(result)));
        Assert.DoesNotContain(json.RootElement.GetProperty("Configurations").EnumerateArray(), x => x.GetProperty("Outcome").GetString() == "PASS");
    }
}
