using System.Text.Json;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

[Collection("Runtime boundary process globals")]
public sealed class VisualReviewWorkflowTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AutoQA.VisualReview", Guid.NewGuid().ToString("N"));
    private readonly string _run;
    private readonly string _reviews;
    private readonly string _image;
    private readonly string _results;
    private string StatePath => Path.Combine(_run, ReadRun().Captures.Single(item => item.Image == "screenshots/frame.png").StateEvidence);

    public VisualReviewWorkflowTests()
    {
        _run = Path.Combine(_root, "run-1");
        _reviews = Path.Combine(_root, "reviews");
        _image = Path.Combine(_run, "screenshots", "frame.png");
        _results = Path.Combine(_run, "results.json");
        Directory.CreateDirectory(_reviews);
        CreateRun();
    }

    private RunResult ReadRun() => JsonSerializer.Deserialize<RunResult>(File.ReadAllText(_results), EvidenceBundle.Json)!;

    private void CreateRun(string mode = "Smoke", string caseId = "M1-DeadlockIdentity", string color = "SDR")
    {
        if (Directory.Exists(_run)) Directory.Delete(_run, true);
        foreach (string review in Directory.GetFiles(_reviews)) File.Delete(review);
        var run = new RunResult
        {
            EvidenceSchemaVersion = 2, RunId = "run-1", Mode = mode, CaseId = caseId, Outcome = "NEEDS_REVIEW", ExitCode = 5,
            FunctionalOutcome = "PASS", AppManifestSHA256 = "APP", ProbeManifestSHA256 = "PROBE", CompletedUtc = DateTimeOffset.UtcNow
        };
        foreach (var step in mode == "Probe" ? EvidenceBundle.Required : NativeAcceptance.Required(run.CaseId))
            run.Steps.Add(new(run.CaseId, step, step == "VisualReview" ? "NEEDS_REVIEW" : "PASS", "TEST", "required", "observed", 0, DateTimeOffset.UtcNow, []));
        foreach (string requirement in NativeAcceptance.Requirements(caseId))
            foreach (string item in NativeSubchecks.Required(requirement))
                run.Subchecks.Add(new(run.RunId, run.AppManifestSHA256, run.ProbeManifestSHA256, requirement, item,
                    "Synthetic tool-test observation", "observed", "PASS", "TEST", DateTimeOffset.UtcNow, ["uia/synthetic-observation.json"]));
        var evidence = new EvidenceBundle(_run, run);
        evidence.Write("uia/synthetic-observation.json", new { SyntheticToolTest = true, Observed = "Fixture only; no real UI success" });
        CreateCapture(evidence, "frame.png", color);
    }

    private static void CreateCapture(EvidenceBundle evidence, string name, string color = "SDR")
    {
        string image = Path.Combine(evidence.DirectoryPath, "screenshots", name);
        var identity = new CaptureIdentity(42, 638000000000000000, 123);
        var attempt = CaptureEvidenceStore.Begin(evidence, image, WindowFrameCapture.Kind, identity, 100);
        using (var bitmap = new System.Drawing.Bitmap(4, 3)) bitmap.Save(image, System.Drawing.Imaging.ImageFormat.Png);
        var metadata = new CapturedWindow(identity, 101, 100, 4, 3, 0, 0, name, EvidenceBundle.Hash(image));
        CaptureEvidenceStore.Complete(evidence, attempt, metadata, new { Visible = true, State = "On", TestFixture = true }, color);
    }

    private VisualObservation Approved(string? image = null) =>
        JsonSerializer.Deserialize<VisualObservation>(File.ReadAllText((image ?? _image) + ".review.json"), EvidenceBundle.Json)! with
        {
            Clipping = "PASS", Occlusion = "PASS", Readability = "PASS", Focus = "PASS",
            AiReviewer = "Codex", AiConclusion = "PASS", HumanReviewer = "reviewer", HumanConclusion = "PASS"
        };

    private void Save(VisualObservation review) => File.WriteAllText(Path.Combine(_reviews, "frame.png.review.json"), JsonSerializer.Serialize(review, EvidenceBundle.Json));

    [Fact]
    public void ApprovedImageProducesDerivedPassWithoutChangingOriginalRun()
    {
        Save(Approved());
        string before = EvidenceBundle.Hash(_results);
        var verdict = VisualReview.ReviewRun(_run, _reviews);
        Assert.Equal("PASS", verdict.VisualOutcome);
        Assert.Equal("PASS", verdict.DerivedOutcome);
        Assert.Equal(before, EvidenceBundle.Hash(_results));
    }

    [Fact]
    public void ReviewOnlyPublishesSeparateVerdictAndPreservesRawResult()
    {
        Save(Approved());
        string before = EvidenceBundle.Hash(_results);
        string output = Path.Combine(_root, "derived");
        var evidence = new EvidenceBundle(Path.Combine(output, "review-run"), new RunResult { RunId = "review-run", Mode = "ReviewOnly" });
        foreach (string step in new[] { "PayloadBefore", "PayloadAfter" })
            evidence.Add(step, "PASS", "TEST", "Synthetic supervisor state", "observed");
        int exit = ReviewWorker.Run(evidence, new Options { Mode = "ReviewOnly", EvidencePath = _run, ReviewDirectory = _reviews });
        Assert.Equal(0, exit);
        string directory = Assert.Single(Directory.GetDirectories(output));
        var verdict = JsonSerializer.Deserialize<VisualReviewVerdict>(
            File.ReadAllText(Path.Combine(directory, "review-verdict.json")), EvidenceBundle.Json)!;
        Assert.Equal("PASS", verdict.DerivedOutcome);
        Assert.Equal(before, EvidenceBundle.Hash(_results));
    }

    [Fact]
    public void MissingHumanReviewAndUnknownSdrRemainPending()
    {
        Save(Approved() with { HumanReviewer = "", HumanConclusion = "NOT_RUN" });
        Assert.Equal("NEEDS_REVIEW", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
        CreateRun(color: "UNKNOWN");
        Save(Approved());
        Assert.Equal("NEEDS_REVIEW", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void MissingReviewRemainsPending()
    {
        Assert.Equal("NEEDS_REVIEW", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("app")]
    [InlineData("probe")]
    [InlineData("image")]
    [InlineData("state")]
    [InlineData("visual")]
    public void IncorrectOrTamperedEvidenceCannotPass(string kind)
    {
        var review = Approved();
        if (kind == "run") review = review with { Identity = review.Identity with { RunId = "old" } };
        if (kind == "app") review = review with { Identity = review.Identity with { AppManifestSHA256 = "old" } };
        if (kind == "probe") review = review with { Identity = review.Identity with { ProbeManifestSHA256 = "old" } };
        if (kind == "visual") review = review with { Clipping = "FAIL" };
        Save(review);
        if (kind == "image") File.WriteAllBytes(_image, [1, 2, 3]);
        if (kind == "state") File.Delete(StatePath);
        Assert.Equal("FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void VisualApprovalCannotOverrideUnobservedFunctionalStep()
    {
        Save(Approved());
        var run = JsonSerializer.Deserialize<RunResult>(File.ReadAllText(_results), EvidenceBundle.Json)!;
        int index = run.Steps.FindIndex(step => step.Step == "U01");
        run.Steps[index] = run.Steps[index] with { Outcome = "NOT_RUN", Actual = "NOT_RUN" };
        File.WriteAllText(_results, JsonSerializer.Serialize(run, EvidenceBundle.Json));
        Assert.Equal("NOT_RUN", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void VisualApprovalCannotProveFrozenDoubleClickHandlerCount()
    {
        CreateRun(caseId: "M1-DeadlockInteraction");
        Save(Approved());
        var run = JsonSerializer.Deserialize<RunResult>(File.ReadAllText(_results), EvidenceBundle.Json)!;
        run.CaseId = "M1-DeadlockInteraction";
        run.Steps = NativeAcceptance.Required(run.CaseId).Select(step =>
            new StepResult(run.CaseId, step, step == "VisualReview" ? "NEEDS_REVIEW" : "PASS", "TEST", "required", "observed", 0,
                DateTimeOffset.UtcNow, [])).ToList();
        Assert.All(run.Subchecks, item => Assert.Equal("PASS", item.Outcome));
        File.WriteAllText(_results, JsonSerializer.Serialize(run, EvidenceBundle.Json));
        Assert.Equal("NEEDS_REVIEW", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void DuplicateOrEscapingReviewCannotPass()
    {
        Save(Approved() with { Image = "../frame.png" });
        Assert.Equal("FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
        Save(Approved());
        File.WriteAllText(Path.Combine(_reviews, "extra.review.json"), JsonSerializer.Serialize(Approved(), EvidenceBundle.Json));
        Assert.Equal("FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void MissingOrMalformedCaptureSidecarCannotPass()
    {
        Save(Approved());
        File.Delete(_image + ".review.json");
        Assert.Equal("FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
        File.WriteAllText(_image + ".review.json", "not json");
        Assert.Equal("FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void CaptureStateContentChangedAfterCaptureCannotPass()
    {
        Save(Approved());
        File.WriteAllText(StatePath, "{\"Visible\":false,\"FromAnotherRun\":true}");
        Assert.Equal("FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovingCapturedImageCannotHideItFromReview(bool removeSidecar)
    {
        Save(Approved());
        string second = Path.Combine(_run, "screenshots", "second.png");
        CreateCapture(new EvidenceBundle(_run, ReadRun()), "second.png");
        var secondReview = Approved(second);
        File.WriteAllText(Path.Combine(_reviews, "second.png.review.json"), JsonSerializer.Serialize(secondReview, EvidenceBundle.Json));
        File.Delete(second);
        File.Delete(Path.Combine(_reviews, "second.png.review.json"));
        if (removeSidecar) File.Delete(second + ".review.json");
        Assert.Equal("FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void MatrixVisualApprovalCannotOverrideMissingMeasuredConfiguration()
    {
        CreateRun(mode: "Matrix", caseId: "M1-Matrix-Plan");
        Save(Approved());
        var run = JsonSerializer.Deserialize<RunResult>(File.ReadAllText(_results), EvidenceBundle.Json)!;
        run.Mode = "Matrix";
        run.CaseId = "M1-Matrix-Plan";
        run.ConfigurationId = "1366x768-100-Light";
        run.DisplayObservation = null;
        run.Steps = NativeAcceptance.Required(run.CaseId).Select(step =>
            new StepResult(run.CaseId, step, step == "VisualReview" ? "NEEDS_REVIEW" : "PASS", "TEST", "required", "observed", 0,
                DateTimeOffset.UtcNow, [])).ToList();
        run.Subchecks = NativeSubchecks.Required("U09").Select(item =>
            new NativeSubcheck(run.RunId, run.AppManifestSHA256, run.ProbeManifestSHA256, "U09", item, "required",
                "observed", "PASS", "TEST", DateTimeOffset.UtcNow, ["uia/synthetic-observation.json"])).ToList();
        File.WriteAllText(_results, JsonSerializer.Serialize(run, EvidenceBundle.Json));
        Assert.Equal("FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void M0CaptureCanBeReviewedUsingM0Requirements()
    {
        CreateRun(mode: "Probe", caseId: "M0-Desktop");
        Save(Approved());
        var run = JsonSerializer.Deserialize<RunResult>(File.ReadAllText(_results), EvidenceBundle.Json)!;
        run.Mode = "Probe";
        run.CaseId = "M0-Desktop";
        run.Steps = EvidenceBundle.Required.Select(step =>
            new StepResult(run.CaseId, step, "PASS", "TEST", "required", "observed", 0, DateTimeOffset.UtcNow, [])).ToList();
        File.WriteAllText(_results, JsonSerializer.Serialize(run, EvidenceBundle.Json));
        Assert.Equal("PASS", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void M0VisualApprovalCannotOverrideBlockedDesktopSampling()
    {
        CreateRun(mode: "Probe", caseId: "M0-Desktop");
        Save(Approved());
        var run = ReadRun();
        int desktop = run.Steps.FindIndex(step => step.Step == "DesktopPixelCapture");
        run.Steps[desktop] = run.Steps[desktop] with { Outcome = "BLOCKED", Actual = "AccessDenied" };
        run.Outcome = "BLOCKED"; run.ExitCode = 3;
        File.WriteAllText(_results, JsonSerializer.Serialize(run, EvidenceBundle.Json));
        var verdict = VisualReview.ReviewRun(_run, _reviews);
        Assert.Equal("PASS", verdict.VisualOutcome);
        Assert.Equal("BLOCKED", verdict.DerivedOutcome);
        Assert.True(EvidenceBundle.IsReady(run.Steps));
    }

    [Theory]
    [InlineData("Smoke", "M1-DeadlockIdentity")]
    [InlineData("Probe", "M0-Desktop")]
    public void LegacyEvidenceRemainsReadableButCannotBeApproved(string mode, string caseId)
    {
        CreateRun(mode, caseId);
        Save(Approved());
        var run = ReadRun(); run.EvidenceSchemaVersion = 1; run.Captures.Clear();
        File.WriteAllText(_results, JsonSerializer.Serialize(run, EvidenceBundle.Json));
        var verdict = VisualReview.ReviewRun(_run, _reviews);
        Assert.Equal("NEEDS_REVIEW", verdict.DerivedOutcome);
        Assert.Contains(verdict.Images, image => image.Reason == "LEGACY_CAPTURE_SCHEMA_UNVERIFIABLE");
    }

    [Theory]
    [InlineData("dpi")]
    [InlineData("width")]
    [InlineData("theme")]
    [InlineData("requested")]
    [InlineData("valid")]
    public void MatrixRequiresMatchingMeasuredConfigurationEvenWithApprovedImages(string change)
    {
        CreateRun(mode: "Matrix", caseId: "M1-Matrix-Plan");
        Save(Approved());
        var run = ReadRun();
        run.ConfigurationId = "1366x768-100-Light";
        var observed = MeasuredConfigurationTests.Observed();
        if (change == "requested") observed["Requested"]!["Id"] = "1920x1080-100-Light";
        if (change == "width") observed["Metrics"]!["OuterPixels"]!["Width"] = 1200;
        if (change == "dpi") observed["Metrics"]!["WindowDpi"] = 144;
        if (change == "theme") observed["Theme"] = "Dark";
        run.DisplayObservation = observed;
        run.Subchecks = NativeSubchecks.Required("U09").Select(item =>
            new NativeSubcheck(run.RunId, run.AppManifestSHA256, run.ProbeManifestSHA256, "U09", item, "required", "observed", "PASS", "TEST", DateTimeOffset.UtcNow, ["uia/synthetic-observation.json"])).ToList();
        File.WriteAllText(_results, JsonSerializer.Serialize(run, EvidenceBundle.Json));
        Assert.Equal(change == "valid" ? "PASS" : "FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void HumanApprovalWithoutAiReviewRemainsPending()
    {
        Save(Approved() with { AiReviewer = "", AiConclusion = "NOT_RUN" });
        Assert.Equal("NEEDS_REVIEW", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void SubmittedStateHashMustMatchCaptureTimeSnapshot()
    {
        Save(Approved() with { StateEvidenceSHA256 = "different" });
        Assert.Equal("FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void NewSchemaWithoutInventoryCannotBeApproved()
    {
        Save(Approved());
        var run = ReadRun(); run.Captures.Clear();
        File.WriteAllText(_results, JsonSerializer.Serialize(run, EvidenceBundle.Json));
        Assert.Equal("FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void NullCaptureInventoryIsExpectedInvalidEvidence()
    {
        Save(Approved());
        var run = ReadRun(); run.Captures = null!;
        File.WriteAllText(_results, JsonSerializer.Serialize(run, EvidenceBundle.Json));
        Assert.Equal("FAIL", VisualReview.ReviewRun(_run, _reviews).DerivedOutcome);
    }

    [Fact]
    public void NullStepsIsExpectedInvalidEvidence()
    {
        Save(Approved());
        var run = ReadRun(); run.Steps = null!;
        File.WriteAllText(_results, JsonSerializer.Serialize(run, EvidenceBundle.Json));
        Assert.Throws<InvalidDataException>(() => VisualReview.ReviewRun(_run, _reviews));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
