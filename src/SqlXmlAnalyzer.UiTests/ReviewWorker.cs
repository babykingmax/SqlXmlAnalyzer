using System.Text.Json;

namespace SqlXmlAnalyzer.UiTests;

public sealed record ReviewedInput(string Scope, string Path, string SHA256, long Bytes);

public sealed class ReviewInputSnapshot
{
    private readonly string _source;
    private readonly string? _reviews;
    public ReviewedInput[] Files { get; }
    private ReviewInputSnapshot(string source, string? reviews, ReviewedInput[] files)
    { _source = source; _reviews = reviews; Files = files; }

    public static ReviewInputSnapshot Capture(string source, string? reviews)
    {
        var files = new List<ReviewedInput>();
        Read(source, "source", files);
        if (reviews != null) Read(reviews, "reviews", files);
        return new(source, reviews, files.ToArray());
    }

    private static void Read(string root, string scope, List<ReviewedInput> files)
    {
        if (!Directory.Exists(root)) throw new InvalidDataException("REVIEW_INPUT_DIRECTORY_MISSING: " + scope);
        void Visit(string directory)
        {
            StepDeadline.ThrowIfExpired();
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("REVIEW_INPUT_REPARSE_POINT");
            foreach (string file in Directory.EnumerateFiles(directory).Order(StringComparer.OrdinalIgnoreCase))
            {
                StepDeadline.ThrowIfExpired();
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("REVIEW_INPUT_REPARSE_POINT");
                files.Add(new(scope, Path.GetRelativePath(root, file).Replace('\\', '/'), EvidenceBundle.Hash(file), new FileInfo(file).Length));
            }
            foreach (string child in Directory.EnumerateDirectories(directory).Order(StringComparer.OrdinalIgnoreCase)) Visit(child);
        }
        Visit(Path.GetFullPath(root));
    }

    public void Verify()
    {
        var after = Capture(_source, _reviews);
        if (!Files.SequenceEqual(after.Files))
            throw new ProbeIssue("FAIL", "EVIDENCE_INVALID", "REVIEW_SOURCE_CHANGED_DURING_REVIEW");
    }
}

public static class ReviewWorker
{
    public static readonly string[] Required = ["ReviewSource", "SourceIntegrityBefore", "VisualReview", "SourceIntegrityAfter"];

    public static void ValidateOutput(Options options, string output)
    {
        string path = Normalize(output);
        var inputs = new[] { options.EvidencePath, options.ReviewDirectory }.Where(item => item != null).Select(item => Normalize(item!)).ToArray();
        foreach (string candidate in inputs.Append(path))
            for (DirectoryInfo? ancestor = new(candidate); ancestor != null; ancestor = ancestor.Parent)
                if (ancestor.Exists && (ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new ProbeIssue("FAIL", "EVIDENCE_INVALID", "REVIEW_PATH_REPARSE_POINT");
        foreach (string input in inputs)
            if (Overlaps(path, input)) throw new ProbeIssue("FAIL", "EVIDENCE_INVALID", "REVIEW_OUTPUT_OVERLAPS_INPUT");
        if (inputs.Length == 2 && Overlaps(inputs[0], inputs[1]))
            throw new ProbeIssue("FAIL", "EVIDENCE_INVALID", "REVIEW_INPUT_DIRECTORIES_OVERLAP");
    }
    private static string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    private static bool Overlaps(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase)
        || a.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static int Run(EvidenceBundle evidence, Options options)
    {
        evidence.Result.InteractionMode = "EVIDENCE_REVIEW";
        evidence.Result.CaptureKind = "NONE";
        evidence.Result.ReadyForM1Ui = "NO";
        evidence.Write("review-worker-entered.json", new { evidence.Result.RunId, ProcessId = Environment.ProcessId,
            TimestampUtc = DateTimeOffset.UtcNow, BusinessApplicationStarted = false, InputSent = false, CaptureExecuted = false });
        // Faults here exercise the real review route, after the attached worker gate.
        if (options.SelfCheck == "review-boundary") throw new InvalidOperationException("Synthetic ReviewOnly fatal boundary");
        if (options.SelfCheck != null) return HarnessSelfCheck.Run(options.SelfCheck, evidence, options);
        string active = "SourceIntegrityBefore";
        ReviewInputSnapshot? inputs = null;
        RunResult? original = null;
        VisualReviewVerdict? pendingVerdict = null;
        bool reviewCompleted = false;
        bool inputsUnchanged = false;
        try
        {
            ValidateOutput(options, evidence.DirectoryPath);
            string source = options.EvidencePath ?? throw new InvalidDataException("ReviewOnly requires --evidence");
            using (var step = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, active))
            {
                inputs = ReviewInputSnapshot.Capture(source, options.ReviewDirectory);
                evidence.Write("source-integrity-before.json", new { evidence.Result.RunId, Files = inputs.Files });
                step.Complete();
                evidence.Add(active, "PASS", "NONE", "Source and submitted reviews snapshotted before evaluation", "Files=" + inputs.Files.Length, 0, "source-integrity-before.json");
            }
            active = "ReviewSource";
            using (var step = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, active))
            {
                original = JsonSerializer.Deserialize<RunResult>(File.ReadAllText(Path.Combine(source, "results.json")), EvidenceBundle.Json)
                    ?? throw new InvalidDataException("Missing source result");
                if (original.RunId != Path.GetFileName(Path.TrimEndingDirectorySeparator(source))
                    || original.CompletedUtc == null || original.ExitCode != EvidenceBundle.ExitCode(original.Outcome))
                    throw new InvalidDataException("REVIEW_SOURCE_IDENTITY_OR_COMPLETION");
                evidence.Write("review-source.json", new { SourceRunId = original.RunId, SourceDirectory = source,
                    original.AppManifestSHA256, original.ProbeManifestSHA256, original.Outcome,
                    ResultsSHA256 = EvidenceBundle.Hash(Path.Combine(source, "results.json")) });
                step.Complete();
                evidence.Add(active, "PASS", "NONE", "Completed source run identity and outcome", original.RunId, 0, "review-source.json");
            }
            active = "VisualReview";
            using (var step = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, active))
            {
                pendingVerdict = options.ReviewDirectory == null ? null : VisualReview.ReviewRun(source, options.ReviewDirectory);
                step.Complete();
                reviewCompleted = true;
                if (pendingVerdict?.DerivedOutcome is "FAIL" or "BLOCKED")
                    HarnessLog.Event(LogLevel.Error, "HARNESS_REVIEW_VERDICT_FAILED", "Stage=VisualReview; Outcome=" + pendingVerdict.DerivedOutcome);
                evidence.Add(active, pendingVerdict?.DerivedOutcome ?? "NOT_RUN", pendingVerdict == null ? "EVIDENCE_INSUFFICIENT" : "NONE",
                    "Complete identity-bound functional and independent visual review", pendingVerdict?.DerivedOutcome ?? "No independent review directory supplied", 0, "review-verdict.json", "review.md");
            }
        }
        catch (Exception error) when (Expected(error))
        {
            HarnessLog.ErrorOnce(error, "HARNESS_REVIEW_" + active);
            var issue = ClassifyFailure(error);
            evidence.Add(active, issue.Outcome, issue.Classification,
                "Readable immutable completed evidence", issue.Message + Environment.NewLine + error);
        }
        finally
        {
            if (inputs != null)
            {
                try
                {
                    using var step = StepDeadline.Begin(evidence, options.StepTimeoutSeconds, "SourceIntegrityAfter");
                    inputs.Verify();
                    evidence.Write("source-integrity-after.json", new { evidence.Result.RunId, Unchanged = true, Files = inputs.Files });
                    step.Complete();
                    inputsUnchanged = true;
                    evidence.Add("SourceIntegrityAfter", "PASS", "NONE", "Exact input file set and hashes unchanged", "UNCHANGED", 0, "source-integrity-after.json");
                }
                catch (Exception error) when (Expected(error))
                {
                    HarnessLog.ErrorOnce(error, "HARNESS_REVIEW_SOURCE_CHANGED");
                    var issue = ClassifyFailure(error);
                    evidence.Add("SourceIntegrityAfter", issue.Outcome, issue.Classification,
                        "Source and submitted reviews unchanged", issue.Message + Environment.NewLine + error);
                }
            }
            evidence.Add("Cleanup", "PASS", "NONE", "Read-only review closes without business application or UI actions", "No business process, desktop, input or capture created");
        }
        string derived = inputsUnchanged && reviewCompleted ? pendingVerdict?.DerivedOutcome ?? "NOT_RUN"
            : evidence.Result.Steps.Any(item => item.Outcome == "FAIL") ? "FAIL"
            : evidence.Result.Steps.Any(item => item.Outcome == "BLOCKED") ? "BLOCKED" : "NOT_RUN";
        if (pendingVerdict != null && reviewCompleted)
            evidence.Write("review-verdict.json", pendingVerdict with { DerivedOutcome = derived });
        File.WriteAllText(Path.Combine(evidence.DirectoryPath, "review.md"),
            $"# Independent evidence review\n\nSource run: {original?.RunId ?? "NOT_RUN"}\nRaw outcome: {original?.Outcome ?? "NOT_RUN"}\nDerived outcome: {derived}\nSourceIntegrityAfter: {(inputsUnchanged ? "UNCHANGED" : "NOT_VERIFIED")}\nAIReviewStatus: {(options.AIReview ? "NOT_IMPLEMENTED_M0; no data sent" : "EXTERNAL_REVIEW_ONLY")}\nThis executor did not modify original evidence or submitted reviews.\n");
        return evidence.Finish();
    }

    public static ProbeIssue ClassifyFailure(Exception error) => error switch
    {
        ProbeIssue issue => issue,
        UnauthorizedAccessException => new("BLOCKED", "ENVIRONMENT", "REVIEW_ACCESS_DENIED"),
        IOException io when (io.HResult & 0xffff) == 5 => new("BLOCKED", "ENVIRONMENT", "REVIEW_ACCESS_DENIED"),
        IOException io when (io.HResult & 0xffff) is 39 or 112 => new("BLOCKED", "ENVIRONMENT", "REVIEW_DISK_FULL"),
        TimeoutException => new("BLOCKED", "UNCONFIRMED", "REVIEW_TIMEOUT"),
        _ when Expected(error) => new("FAIL", "EVIDENCE_INVALID", "REVIEW_INPUT_OR_OUTPUT_INVALID: " + error.GetType().Name),
        _ => throw new InvalidOperationException("Unknown review failure must reach fatal boundary", error)
    };

    private static bool Expected(Exception error) => error is ProbeIssue or IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or TimeoutException;
}
