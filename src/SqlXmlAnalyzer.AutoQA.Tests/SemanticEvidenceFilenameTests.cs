using System.Text.Json;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class SemanticEvidenceFilenameTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AutoQA-semantic-filenames", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("PrimarySelection/Batch")]
    [InlineData("SecondarySelection/Evidence")]
    [InlineData("OperatorSelection/Node1")]
    public void SlashStepDumpIsPublishedAsOneFilenameWithoutCreatingSubdirectory(string stepId)
    {
        var evidence = new EvidenceBundle(_root, new() { RunId = "synthetic", CaseId = "UIA-Plan" });
        string token = SemanticWorkflow.StepEvidenceToken(stepId);
        evidence.Write("uia/failed-" + token + ".json", new { StepId = stepId, SyntheticToolTest = true });
        Assert.DoesNotContain('/', token); Assert.DoesNotContain('\\', token);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, "uia")));
        Assert.True(File.Exists(Path.Combine(_root, "uia", "failed-" + token + ".json")));
        Assert.Equal(token, SemanticWorkflow.StepEvidenceToken(stepId));
    }

    [Fact]
    public void FilenameEncodingIsUnambiguousEvenOnCaseInsensitiveWindows()
    {
        string[] ids = ["PrimarySelection/Batch", "PrimarySelection-Batch", "PrimarySelection%2FBatch", "PrimarySelection\\Batch", "primaryselection/batch"];
        var tokens = ids.Select(SemanticWorkflow.StepEvidenceToken).ToArray();
        Assert.Equal(ids.Length, tokens.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void DumpFailureSidecarKeepsOriginalClassificationAndOriginalStepIdentity()
    {
        const string stepId = "SecondarySelection/Evidence";
        var evidence = new EvidenceBundle(_root, new() { RunId = "synthetic", CaseId = "UIA-Plan" });
        var original = new ProbeIssue("BLOCKED", "ENVIRONMENT", "original permission failure");
        evidence.Add(stepId, original.Outcome, original.Classification, "Live selected evidence", original.Message);
        SemanticWorkflow.WriteFailureObservationError(evidence, stepId, new IOException("synthetic dump read failure"));
        var initial = Assert.Single(evidence.Result.Steps, s => s.Step == stepId);
        Assert.Equal("BLOCKED", initial.Outcome); Assert.Equal("ENVIRONMENT", initial.Classification); Assert.Equal(original.Message, initial.Actual);
        var observation = Assert.Single(evidence.Result.Steps, s => s.Step == "FailureObservation/" + stepId);
        string path = Assert.Single(observation.Evidence);
        using var sidecar = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, path)));
        Assert.Equal(stepId, sidecar.RootElement.GetProperty("StepId").GetString());
        Assert.Contains("synthetic dump read failure", sidecar.RootElement.GetProperty("Error").GetString());
        Assert.Empty(Directory.GetDirectories(Path.Combine(_root, "uia")));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
