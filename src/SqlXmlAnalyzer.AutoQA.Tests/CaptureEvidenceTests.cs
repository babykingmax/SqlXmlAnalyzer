using System.Text.Json;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

[Collection("Runtime boundary process globals")]
public sealed class CaptureEvidenceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "AutoQA.CaptureEvidence", Guid.NewGuid().ToString("N"));
    private readonly EvidenceBundle _evidence;
    private readonly CaptureIdentity _identity = new(42, 638000000000000000, 123);

    public CaptureEvidenceTests()
    {
        _evidence = new(_directory, new RunResult
        {
            EvidenceSchemaVersion = 2, RunId = Path.GetFileName(_directory), Mode = "Probe", CaseId = "M0-Desktop",
            AppManifestSHA256 = "APP", ProbeManifestSHA256 = "PROBE"
        });
    }

    private string ImagePath => Path.Combine(_directory, "screenshots", "frame.png");
    private CaptureAttempt Begin(string kind = WindowFrameCapture.Kind) => CaptureEvidenceStore.Begin(_evidence, ImagePath, kind, _identity, 100);
    private void Image()
    {
        using var bitmap = new System.Drawing.Bitmap(8, 6);
        bitmap.Save(ImagePath, System.Drawing.Imaging.ImageFormat.Png);
    }
    private CapturedWindow Metadata() => new(_identity, 101, 100, 8, 6, 0, 0, "frame.png", EvidenceBundle.Hash(ImagePath));
    private CaptureEvidence Complete(CaptureAttempt attempt) => CaptureEvidenceStore.Complete(_evidence, attempt, Metadata(),
        new { Before = new { ToggleState = "Off" }, After = new { ToggleState = "On" }, SyntheticTest = true }, "SDR");

    [Fact]
    public void BeginCheckpointsAttemptBeforeCaptureAndFailedAttemptCannotBecomeSuccess()
    {
        var attempt = Begin();
        var saved = JsonSerializer.Deserialize<RunResult>(File.ReadAllText(Path.Combine(_directory, "results.json")), EvidenceBundle.Json)!;
        Assert.Equal("PENDING", Assert.Single(saved.Captures).Status);
        CaptureEvidenceStore.Fail(_evidence, attempt, new ProbeIssue("BLOCKED", "ENVIRONMENT", "CAPTURE_ACCESS_DENIED"));
        var failed = Assert.Single(_evidence.Result.Captures);
        Assert.Equal("BLOCKED", failed.Status);
        Assert.Empty(failed.ImageSHA256);
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.ValidateCapture(_directory, _evidence.Result, failed));
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.Fail(_evidence, attempt, new IOException("second attempt")));
    }

    [Fact]
    public void CompletedCaptureBindsFourFilesAndSurvivesLaterResultsCheckpoints()
    {
        var attempt = Begin(); Image(); var capture = Complete(attempt);
        Assert.Equal("PASS", capture.Status);
        foreach (var (path, hash, bytes) in new[] { (capture.Image, capture.ImageSHA256, capture.ImageBytes), (capture.Sidecar, capture.SidecarSHA256, capture.SidecarBytes),
                     (capture.StateEvidence, capture.StateEvidenceSHA256, capture.StateEvidenceBytes), (capture.ReviewTemplate, capture.ReviewTemplateSHA256, capture.ReviewTemplateBytes) })
        {
            Assert.Equal(hash, EvidenceBundle.Hash(Path.Combine(_directory, path)));
            Assert.Equal(bytes, new FileInfo(Path.Combine(_directory, path)).Length);
        }
        _evidence.Add("StateAssertion", "PASS", "TEST", "On", "On");
        CaptureEvidenceStore.ValidateInventory(_directory, _evidence.Result);
        CaptureEvidenceStore.ValidateCapture(_directory, _evidence.Result, capture);
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.Complete(_evidence, attempt, Metadata(), new { State = "Off" }, "SDR"));
    }

    [Theory]
    [InlineData("image")]
    [InlineData("state")]
    [InlineData("metadata")]
    [InlineData("template")]
    public void EveryCaptureFileIsBoundAtCaptureTime(string file)
    {
        var attempt = Begin(); Image(); var capture = Complete(attempt);
        string relative = file switch { "image" => capture.Image, "state" => capture.StateEvidence, "metadata" => capture.Sidecar, _ => capture.ReviewTemplate };
        File.AppendAllText(Path.Combine(_directory, relative), " ");
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.ValidateCapture(_directory, _evidence.Result, capture));
    }

    [Theory]
    [InlineData("run")]
    [InlineData("case")]
    [InlineData("app")]
    [InlineData("probe")]
    [InlineData("window")]
    [InlineData("sequence")]
    public void CaptureFromAnotherIdentityCannotBeReused(string mismatch)
    {
        var attempt = Begin(); Image(); var capture = Complete(attempt);
        capture = mismatch switch
        {
            "run" => capture with { RunId = "old-run" }, "case" => capture with { CaseId = "old-case" },
            "app" => capture with { AppManifestSHA256 = "old-app" }, "probe" => capture with { ProbeManifestSHA256 = "old-probe" },
            "window" => capture with { Identity = _identity with { Hwnd = 124 } }, _ => capture with { Sequence = 2 }
        };
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.ValidateCapture(_directory, _evidence.Result, capture));
    }

    [Fact]
    public void InventoryRejectsMissingCaptureExtraImageAndDuplicateRecord()
    {
        var attempt = Begin(); Image(); var capture = Complete(attempt);
        File.Copy(ImagePath, Path.Combine(_directory, "screenshots", "unregistered.png"));
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.ValidateInventory(_directory, _evidence.Result));
        File.Delete(Path.Combine(_directory, "screenshots", "unregistered.png"));
        _evidence.Result.Captures.Add(capture);
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.ValidateInventory(_directory, _evidence.Result));
        _evidence.Result.Captures.RemoveAt(1);
        foreach (string path in new[] { capture.Image, capture.Sidecar, capture.ReviewTemplate }) File.Delete(Path.Combine(_directory, path));
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.ValidateInventory(_directory, _evidence.Result));
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("hwnd")]
    [InlineData("dimensions")]
    [InlineData("hash")]
    public void ReportedCaptureMustMatchActualFileAndOperation(string mismatch)
    {
        var attempt = Begin(); Image(); var metadata = Metadata();
        metadata = mismatch switch
        {
            "stale" => metadata with { FrameQpcTicks = 100 },
            "hwnd" => metadata with { Identity = _identity with { Hwnd = 124 } },
            "dimensions" => metadata with { ContentWidth = 7 }, _ => metadata with { SHA256 = "wrong" }
        };
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.Complete(_evidence, attempt, metadata, new { State = "On" }, "SDR"));
        Assert.Equal("PENDING", Assert.Single(_evidence.Result.Captures).Status);
    }

    [Fact]
    public void DesktopCaptureRequiresActualPostCaptureWindowIdentity()
    {
        var attempt = Begin(CaptureEvidenceStore.DesktopKind); Image();
        var desktop = new { Path = "frame.png", SHA256 = EvidenceBundle.Hash(ImagePath), TargetPid = 42,
            CaptureKind = CaptureEvidenceStore.DesktopKind, CropPixels = new { Width = 8, Height = 6 } };
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.Complete(_evidence, attempt, desktop, new { State = "On" }, "SDR"));
        var capture = CaptureEvidenceStore.Complete(_evidence, attempt, new { Capture = desktop, IdentityAfter = _identity }, new { State = "On" }, "SDR");
        CaptureEvidenceStore.ValidateCapture(_directory, _evidence.Result, capture);
    }

    [Theory]
    [InlineData("no-iend")]
    [InlineData("crc")]
    [InlineData("trailing")]
    public void CompletePngValidationRejectsPartiallyValidFiles(string damage)
    {
        Image();
        byte[] bytes = File.ReadAllBytes(ImagePath);
        if (damage == "no-iend") bytes = bytes[..^12];
        else if (damage == "crc") bytes[29] ^= 1;
        else bytes = bytes.Concat(new byte[] { 0 }).ToArray();
        File.WriteAllBytes(ImagePath, bytes);
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.DecodePng(ImagePath));
    }

    [Fact]
    public void LedgerCannotBeStartedForLegacyOrOverwriteExistingFiles()
    {
        _evidence.Result.EvidenceSchemaVersion = 1;
        Assert.Throws<InvalidDataException>(() => Begin());
        _evidence.Result.EvidenceSchemaVersion = 2;
        Begin();
        Assert.Throws<InvalidDataException>(() => Begin());
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.Begin(_evidence, Path.Combine(_directory, "..", "outside.png"),
            WindowFrameCapture.Kind, _identity, 100));
    }

    [Fact]
    public void CaptureCompletionRejectsExpiredRunBeforePublishingPass()
    {
        var attempt = Begin(); Image();
        var original = RunDeadline.Current;
        try
        {
            RunDeadline.Current = DateTimeOffset.UtcNow.AddSeconds(-1);
            var error = Assert.Throws<ProbeIssue>(() => Complete(attempt));
            Assert.Equal("BLOCKED", error.Outcome);
            Assert.Equal("PENDING", Assert.Single(_evidence.Result.Captures).Status);
        }
        finally { RunDeadline.Current = original; }
    }

    [Fact]
    public void CheckpointWriteFailurePreservesOriginalErrorAndCanBeRecordedAsFailed()
    {
        var attempt = Begin(); Image();
        string collision = Path.Combine(_directory, "results.json.tmp");
        Directory.CreateDirectory(collision);
        var error = Assert.Throws<UnauthorizedAccessException>(() => Complete(attempt));
        Assert.Equal("PENDING", Assert.Single(_evidence.Result.Captures).Status);
        Directory.Delete(collision);
        CaptureEvidenceStore.Fail(_evidence, attempt, error);
        var failed = Assert.Single(_evidence.Result.Captures);
        Assert.Equal("FAIL", failed.Status);
        Assert.Contains(nameof(UnauthorizedAccessException), failed.Failure);
        Assert.Empty(failed.ImageSHA256);
    }

    [Fact]
    public void LatePublicationCannotBeImportedAsCompletedCapture()
    {
        var attempt = Begin(); Image(); var capture = Complete(attempt);
        Assert.True(capture.PublishedUtc < capture.DeadlineUtc);
        Assert.True(capture.DeadlineUtc <= capture.StartedUtc.AddSeconds(12));
        Assert.Throws<InvalidDataException>(() => CaptureEvidenceStore.ValidateCapture(_directory, _evidence.Result,
            capture with { PublishedUtc = capture.DeadlineUtc }));
    }

    public void Dispose() => Directory.Delete(_directory, true);
}
