using System.Text.Json;

namespace SqlXmlAnalyzer.UiTests;

public sealed record VisualIdentity(string RunId, string? AppManifestSHA256, string? ProbeManifestSHA256, string ImageSHA256);
public sealed record VisualObservation(VisualIdentity Identity, string Image, string StateEvidence, string ColorState,
    string Clipping, string Occlusion, string Readability, string Focus, string AiReviewer, string AiConclusion,
    string HumanReviewer, string HumanConclusion, DateTimeOffset CreatedUtc)
{
    public int EvidenceSchemaVersion { get; init; } = 1;
    public string? CaseId { get; init; }
    public string? CaptureId { get; init; }
    public string? CaptureKind { get; init; }
    public string? StateEvidenceSHA256 { get; init; }
    public string? CaptureSidecarSHA256 { get; init; }
}
public sealed record ReviewedImage(string Image, string Outcome, string Reason, string ImageSHA256, string StateEvidenceSHA256);
public sealed record VisualReviewVerdict(string RunId, string CaseId, string ResultsSHA256, string AppManifestSHA256,
    string ProbeManifestSHA256, string RawOutcome, string FunctionalOutcome, string VisualOutcome, string DerivedOutcome,
    ReviewedImage[] Images, DateTimeOffset ReviewedUtc);

public static class VisualReview
{
    public static VisualObservation Pending(VisualIdentity identity, string image, string stateEvidence, string colorState) =>
        new(identity, image, stateEvidence, colorState, "NOT_RUN", "NOT_RUN", "NOT_RUN", "NOT_RUN", "", "NOT_RUN", "", "NOT_RUN", DateTimeOffset.UtcNow);
    public static string Outcome(VisualObservation review, VisualIdentity actual)
    {
        if (review.Identity != actual || string.IsNullOrWhiteSpace(actual.RunId) || string.IsNullOrWhiteSpace(actual.AppManifestSHA256)
            || string.IsNullOrWhiteSpace(actual.ProbeManifestSHA256) || string.IsNullOrWhiteSpace(actual.ImageSHA256)) return "FAIL";
        var checks = new[] { review.Clipping, review.Occlusion, review.Readability, review.Focus, review.AiConclusion, review.HumanConclusion };
        if (checks.Any(x => x == "FAIL")) return "FAIL";
        return checks.All(x => x == "PASS") && review.ColorState == "SDR" && !string.IsNullOrWhiteSpace(review.AiReviewer)
            && !string.IsNullOrWhiteSpace(review.HumanReviewer) && !string.IsNullOrWhiteSpace(review.StateEvidence) ? "PASS" : "NEEDS_REVIEW";
    }

    public static VisualReviewVerdict ReviewRun(string runDirectory, string reviewDirectory)
    {
        string run = Path.TrimEndingDirectorySeparator(Path.GetFullPath(runDirectory));
        string reviews = Path.TrimEndingDirectorySeparator(Path.GetFullPath(reviewDirectory));
        if (reviews.Equals(run, StringComparison.OrdinalIgnoreCase) ||
            reviews.StartsWith(run + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Review records must be separate from the original run");
        string resultPath = Path.Combine(run, "results.json");
        var result = JsonSerializer.Deserialize<RunResult>(File.ReadAllText(resultPath), EvidenceBundle.Json)
            ?? throw new InvalidDataException("Missing run result");
        if (result.Steps == null || result.Subchecks == null || result.Steps.Any(step => step == null) || result.Subchecks.Any(item => item == null))
            throw new InvalidDataException("REVIEW_RUN_COLLECTION_INVALID");
        bool m0 = result.Mode == "Probe" && result.CaseId == "M0-Desktop";
        if (result.RunId != Path.GetFileName(run) || result.ExitCode != EvidenceBundle.ExitCode(result.Outcome)
            || result.CompletedUtc == null || !m0 && !NativeAcceptance.IsCase(result.Mode, result.CaseId)
            || result.EvidenceSchemaVersion == 2 && (string.IsNullOrWhiteSpace(result.AppManifestSHA256) || string.IsNullOrWhiteSpace(result.ProbeManifestSHA256)))
            throw new InvalidDataException("Run identity, completion or native case does not match");
        var records = new List<ReviewedImage>();
        bool legacy = result.EvidenceSchemaVersion != 2;
        if (legacy)
        {
            // Historical evidence remains readable. Missing capture-time hashes and
            // inventory cannot be reconstructed from the files present today.
            records.Add(new("", "NEEDS_REVIEW", "LEGACY_CAPTURE_SCHEMA_UNVERIFIABLE", "", ""));
        }
        else
        {
            try { CaptureEvidenceStore.ValidateInventory(run, result); }
            catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException)
            { records.Add(new("", "FAIL", "CAPTURE_INVENTORY_INVALID: " + error.Message, "", "")); }
            foreach (var capture in (result.Captures ?? []).Where(item => item != null).OrderBy(item => item.Sequence))
                records.Add(ReviewCapture(run, reviews, result, capture));
        }
        if (!legacy && Directory.Exists(reviews))
        {
            var expected = (result.Captures ?? []).Where(item => item != null).Select(capture => Path.GetFileName(capture.ReviewTemplate)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string extra in Directory.GetFiles(reviews, "*.review.json", SearchOption.TopDirectoryOnly)
                         .Where(path => !expected.Contains(Path.GetFileName(path))))
                records.Add(new(Path.GetFileName(extra), "FAIL", "UNRELATED_REVIEW_FILE", "", ""));
        }
        string visual = records.Any(item => item.Outcome == "FAIL") ? "FAIL"
            : records.Any(item => item.Outcome == "BLOCKED") ? "BLOCKED"
            : records.Count == 0 || records.Any(item => item.Outcome == "NOT_RUN") ? "NOT_RUN"
            : records.All(item => item.Outcome == "PASS") ? "PASS" : "NEEDS_REVIEW";
        string[] required = m0 ? EvidenceBundle.Required : NativeAcceptance.Required(result.CaseId).Where(step => step != "VisualReview").ToArray();
        var steps = result.Steps.Where(step => step.Step != "VisualReview").ToList();
        foreach (string requirement in NativeAcceptance.Requirements(result.CaseId).Where(item => NativeSubchecks.Required(item).Length > 0))
        {
            int index = steps.FindIndex(step => step.Step == requirement);
            if (index >= 0 && steps[index].Outcome is "PASS" or "NEEDS_REVIEW")
                steps[index] = steps[index] with { Outcome = NativeSubchecks.Outcome(result, requirement) };
        }
        string functional = EvidenceBundle.Aggregate(steps, required);
        if (result.Mode == "Matrix" && steps.Any(step => step.Step == "Configuration" && step.Outcome == "PASS")
            && !NativeAcceptance.ObservedConfigurationMatches(result)) functional = "FAIL";
        if (result.Steps.Any(step => step.Step == "VisualReview" && step.Outcome == "FAIL")) visual = "FAIL";
        else if (visual != "FAIL" && result.Steps.Any(step => step.Step == "VisualReview" && step.Outcome == "BLOCKED")) visual = "BLOCKED";
        string derived = functional == "FAIL" || visual == "FAIL" ? "FAIL"
            : functional == "BLOCKED" || visual == "BLOCKED" ? "BLOCKED"
            : functional == "NOT_RUN" || visual == "NOT_RUN" ? "NOT_RUN"
            : functional == "NEEDS_REVIEW" || visual == "NEEDS_REVIEW" ? "NEEDS_REVIEW" : "PASS";
        return new(result.RunId, result.CaseId, EvidenceBundle.Hash(resultPath), result.AppManifestSHA256 ?? "",
            result.ProbeManifestSHA256 ?? "", result.Outcome, functional, visual, derived, records.ToArray(), DateTimeOffset.UtcNow);
    }

    private static ReviewedImage ReviewCapture(string run, string reviews, RunResult result, CaptureEvidence capture)
    {
        string name = Path.GetFileName(capture.Image ?? "");
        if (capture.Status != "PASS")
            return new(name, capture.Status is "FAIL" or "BLOCKED" ? capture.Status : "NOT_RUN",
                "CAPTURE_NOT_COMPLETED: " + capture.Failure, capture.ImageSHA256, capture.StateEvidenceSHA256);
        try
        {
            CaptureEvidenceStore.ValidateCapture(run, result, capture);
            string submittedPath = Path.Combine(reviews, Path.GetFileName(capture.ReviewTemplate));
            if (!File.Exists(submittedPath))
                return new(name, "NEEDS_REVIEW", "REVIEW_NOT_SUBMITTED", capture.ImageSHA256, capture.StateEvidenceSHA256);
            try
            {
                var submitted = ReadObservation(submittedPath);
                if (!CaptureEvidenceStore.ReviewMatches(capture, submitted))
                    return new(name, "FAIL", "REVIEW_IMAGE_STATE_OR_COLOR_MISMATCH", capture.ImageSHA256, capture.StateEvidenceSHA256);
                string outcome = Outcome(submitted, new(result.RunId, result.AppManifestSHA256, result.ProbeManifestSHA256, capture.ImageSHA256));
                return new(name, outcome, outcome == "PASS" ? "APPROVED" : "REVIEW_INCOMPLETE_OR_FAILED", capture.ImageSHA256, capture.StateEvidenceSHA256);
            }
            catch (JsonException) { return new(name, "FAIL", "REVIEW_JSON_INVALID", capture.ImageSHA256, capture.StateEvidenceSHA256); }
        }
        catch (UnauthorizedAccessException)
        { return new(name, "BLOCKED", "CAPTURE_EVIDENCE_ACCESS_DENIED", capture.ImageSHA256, capture.StateEvidenceSHA256); }
        catch (Exception error) when (error is InvalidDataException or IOException or JsonException or ArgumentException)
        { return new(name, "FAIL", "CAPTURE_EVIDENCE_INVALID: " + error.Message, capture.ImageSHA256, capture.StateEvidenceSHA256); }
    }

    private static VisualObservation ReadObservation(string path) =>
        JsonSerializer.Deserialize<VisualObservation>(File.ReadAllText(path), EvidenceBundle.Json)
        ?? throw new JsonException("Empty visual observation");

    public static void WritePending(EvidenceBundle evidence, string path, string stateEvidence)
    {
        string app = evidence.Result.AppManifestSHA256 ?? "", probe = evidence.Result.ProbeManifestSHA256 ?? "";
        // M0 records payload identity in payload-before.json rather than RunResult.
        string payload = Path.Combine(evidence.DirectoryPath, "payload-before.json");
        if ((app.Length == 0 || probe.Length == 0) && File.Exists(payload))
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(payload));
            app = json.RootElement.GetProperty("App").GetProperty("ManifestSHA256").GetString()!;
            probe = json.RootElement.GetProperty("Probe").GetProperty("ManifestSHA256").GetString()!;
        }
        var pending = Pending(new(evidence.Result.RunId, app, probe, EvidenceBundle.Hash(path)), Path.GetFileName(path), stateEvidence, DisplayColor.Observe().ColorState);
        evidence.Write(Path.GetRelativePath(evidence.DirectoryPath, path) + ".review.json", pending);
    }
}
