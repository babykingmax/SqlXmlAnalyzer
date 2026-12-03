using System.Text.Json;
using SqlXmlAnalyzer.Core.Configuration;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class HarnessTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer.AutoQA.SelfTests", Guid.NewGuid().ToString("N"));
    public HarnessTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void Aggregate_ZeroCasesCannotPass() => Assert.Equal("NOT_RUN", EvidenceBundle.Aggregate([], []));

    [Fact]
    public void Aggregate_MissingMandatoryStepCannotPass()
    {
        var pass = new StepResult("M0", "Launch", "PASS", "UNCONFIRMED", "", "", 0, DateTimeOffset.UtcNow, []);
        Assert.Equal("NOT_RUN", EvidenceBundle.Aggregate([pass], ["Launch", "NativeInput"]));
    }

    [Fact]
    public void Aggregate_UnreviewedRequiredEvidenceCannotPass()
    {
        var review = new StepResult("M0", "ScreenCapture", "NEEDS_REVIEW", "UNCONFIRMED", "", "", 0, DateTimeOffset.UtcNow, []);
        Assert.Equal("NEEDS_REVIEW", EvidenceBundle.Aggregate([review], ["ScreenCapture"]));
    }

    [Theory]
    [InlineData("PASS", 0)] [InlineData("FAIL", 2)] [InlineData("BLOCKED", 3)] [InlineData("NOT_RUN", 4)] [InlineData("NEEDS_REVIEW", 5)]
    public void ExitCodes_DistinguishOutcome(string outcome, int code) => Assert.Equal(code, EvidenceBundle.ExitCode(outcome));

    [Fact]
    public void HashGuard_MissingFileFails() => Assert.Throws<ProbeIssue>(() => Validation.RequireHash(Path.Combine(_root, "missing.xdl"), new string('0', 64)));

    [Fact]
    public void NegativeSelfCheck_TemporaryWrongExpectedIdentityIsReportedWithoutChangingApprovedExpected()
    {
        string fixture = Path.Combine(_root, "synthetic.xml");
        File.WriteAllText(fixture, "<synthetic id='a'/>");
        string approved = Path.Combine(_root, "approved.json");
        File.WriteAllText(approved, JsonSerializer.Serialize(new { sha256 = EvidenceBundle.Hash(fixture) }));
        string original = EvidenceBundle.Hash(approved);
        string candidate = Path.Combine(_root, "negative-expected.json");
        File.WriteAllText(candidate, JsonSerializer.Serialize(new { sha256 = new string('0', 64) }));
        using var json = JsonDocument.Parse(File.ReadAllText(candidate));
        var error = Assert.Throws<ProbeIssue>(() => Validation.RequireHash(fixture, json.RootElement.GetProperty("sha256").GetString()!));
        Assert.Contains("expected=0000", error.Message);
        Assert.Contains("actual=" + EvidenceBundle.Hash(fixture), error.Message);
        Assert.Equal(original, EvidenceBundle.Hash(approved));
        var bundle = new EvidenceBundle(Path.Combine(_root, "negative-evidence"), new() { RunId = "negative-self-check", Scope = "Harness negative self-check; excluded from app defects" });
        bundle.Add("Validation", error.Outcome, error.Classification, "approved identity", error.Message);
        Assert.Equal(2, bundle.Finish());
        Assert.Contains("SHA256 mismatch", File.ReadAllText(Path.Combine(bundle.DirectoryPath, "results.json")));
    }

    [Fact]
    public void FixtureGuard_MissingManifestAndZeroFixturesFail()
    {
        Assert.Throws<ProbeIssue>(() => Validation.Fixtures(Path.Combine(_root, "missing.json")));
        string manifest = Path.Combine(_root, "fixtures.json");
        File.WriteAllText(manifest, "{\"fixtures\":[]}");
        Assert.Throws<ProbeIssue>(() => Validation.Fixtures(manifest));
    }

    [Fact]
    public void FixtureGuard_MissingSampleAndWrongHashFail()
    {
        string manifest = Path.Combine(_root, "fixtures.json");
        File.WriteAllText(manifest, "{\"fixtures\":[{\"path\":\"sample.xml\",\"sha256\":\"BAD\"}]}");
        Assert.Contains("Missing file", Assert.Throws<ProbeIssue>(() => Validation.Fixtures(manifest)).Message);
        File.WriteAllText(Path.Combine(_root, "sample.xml"), "<synthetic/>");
        Assert.Contains("SHA256 mismatch", Assert.Throws<ProbeIssue>(() => Validation.Fixtures(manifest)).Message);
    }

    [Fact]
    public void HtmlReport_EncodesUntrustedTextAndDoesNotChangeDeterministicOutcomeForAIStatus()
    {
        var result = new RunResult { RunId = "self-check", AIReviewStatus = "FAILED" };
        var bundle = new EvidenceBundle(Path.Combine(_root, "report"), result);
        bundle.Add("Validation", "FAIL", "HARNESS_DEFECT", "safe", "<script>alert('x')</script>");
        Assert.Equal(2, bundle.Finish());
        string html = File.ReadAllText(Path.Combine(bundle.DirectoryPath, "report.html"));
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Equal("FAIL", result.Outcome);
        Assert.Equal("FAILED", result.AIReviewStatus);
    }

    [Fact]
    public void Options_UnknownSwitchAndInvalidTimeoutFail()
    {
        Assert.Throws<ArgumentException>(() => Options.Parse(["--unknown"]));
        Assert.Throws<ArgumentException>(() => Options.Parse(["--timeout", "0"]));
    }

    [Fact]
    public void ApplicationDataRoot_DefaultIsUnchangedAndOverrideMustBeAbsolute()
    {
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlXmlAnalyzer"), ApplicationDataPaths.Resolve(null));
        Assert.Equal(Path.GetFullPath(_root), ApplicationDataPaths.Resolve(_root));
        Assert.Throws<ArgumentException>(() => ApplicationDataPaths.Resolve("relative"));
    }

    [Fact]
    public void StateWait_ReReadsLiveStateUntilExpected()
    {
        int reads = 0;
        var samples = new List<StateSample>();
        string actual = StateObservation.WaitFor(() => ++reads < 3 ? "Off" : "On", "On",
            TimeSpan.FromSeconds(1), samples.Add, pollMilliseconds: 1);
        Assert.Equal("On", actual);
        Assert.Equal(3, reads);
        Assert.Equal("Off", samples[0].Actual);
        Assert.Equal("MATCH", samples[^1].Status);
        Assert.Equal("On", samples[^1].Actual);
    }

    [Fact]
    public void StateWait_TimeoutPreservesExpectedAndActualFinalState()
    {
        var samples = new List<StateSample>();
        var error = Assert.Throws<ProbeIssue>(() => StateObservation.WaitFor(() => "Off", "On",
            TimeSpan.FromMilliseconds(15), samples.Add, pollMilliseconds: 1));
        Assert.Contains("expected=On; actual=Off", error.Message);
        Assert.Equal("TIMEOUT", samples[^1].Status);
        Assert.Equal("On", samples[^1].Expected);
        Assert.Equal("Off", samples[^1].Actual);
        Assert.InRange(samples.Count, 2, 41);
    }

    [Fact]
    public void StateWait_ProviderExceptionIsRecordedAndNotConvertedToTimeout()
    {
        var samples = new List<StateSample>();
        var original = new InvalidOperationException("element replaced / provider unavailable");
        var actual = Assert.Throws<InvalidOperationException>(() => StateObservation.WaitFor(() => throw original,
            "On", TimeSpan.FromSeconds(1), samples.Add));
        Assert.Same(original, actual);
        Assert.Equal("READ_ERROR", Assert.Single(samples).Status);
        Assert.Equal(original.HResult, samples[0].HResult);
        Assert.Equal(original.Message, samples[0].Error);
    }

    [Fact]
    public void CaptureDeadline_ExpiresIndependentlyOfOverallRunBudget()
    {
        var start = DateTimeOffset.UtcNow;
        var deadline = new CaptureDeadline("run", "failure.png", start, start.AddSeconds(20));
        Assert.False(deadline.IsExpired(start.AddSeconds(19)));
        Assert.True(deadline.IsExpired(start.AddSeconds(20)));
    }

    [Theory]
    [InlineData(99, 100, false)]
    [InlineData(100, 100, false)]
    [InlineData(101, 100, true)]
    public void WindowFrame_RequiresStrictlyPostOperationTimestamp(long frame, long operation, bool expected) =>
        Assert.Equal(expected, WindowFrameCapture.IsFresh(frame, operation));

    [Fact]
    public void UiGate_SeparatesDesktopFailureButRequiresCleanupAndPayloadVerification()
    {
        var steps = EvidenceBundle.UiGate.Select(id => new StepResult("M0", id, "PASS", "UNCONFIRMED", "", "", 0, DateTimeOffset.UtcNow, [])).ToList();
        steps.Add(new("M0", "DesktopPixelCapture", "BLOCKED", "ENVIRONMENT", "", "", 0, DateTimeOffset.UtcNow, []));
        Assert.True(EvidenceBundle.IsReady(steps));
        Assert.Equal("BLOCKED", EvidenceBundle.Aggregate(steps, EvidenceBundle.Required));
        steps.RemoveAll(s => s.Step == "PayloadAfter");
        Assert.False(EvidenceBundle.IsReady(steps));
    }

    [Fact]
    public void UiGate_WindowFrameWithoutNativeStateNeverAuthorizesM1Ui()
    {
        var steps = EvidenceBundle.UiGate.Where(id => id != "NativeInput" && id != "StateAssertion")
            .Select(id => new StepResult("M0", id, "PASS", "UNCONFIRMED", "", "", 0, DateTimeOffset.UtcNow, []));
        Assert.False(EvidenceBundle.IsReady(steps));
    }

    [Fact]
    public void FrozenPayload_DetectsModifiedAndAdditionalDependency()
    {
        string dir = Path.Combine(_root, "frozen"); Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "dependency.dll"); File.WriteAllText(file, "synthetic dependency");
        File.WriteAllText(dir + ".manifest.json", JsonSerializer.Serialize(new PayloadManifest("synthetic", dir, true,
            [new("dependency.dll", EvidenceBundle.Hash(file), new FileInfo(file).Length)])));
        FrozenPayload.Verify(dir);
        File.WriteAllText(file, "changed");
        Assert.Throws<ProbeIssue>(() => FrozenPayload.Verify(dir));
        File.WriteAllText(file, "synthetic dependency"); File.WriteAllText(Path.Combine(dir, "added.dll"), "extra");
        Assert.Throws<ProbeIssue>(() => FrozenPayload.Verify(dir));
    }

    [Fact]
    public void FrozenApplication_ReportsActualVersionWithoutChangingBaselineExpected()
    {
        string dir = WriteSyntheticApplication();
        string expected = Path.Combine(_root, "ui-expected.json");
        File.WriteAllText(expected, "{\"AppBuildId\":\"old-baseline\"}");
        string original = EvidenceBundle.Hash(expected);
        var actual = FrozenPayload.VerifyApplication(Path.Combine(dir, "SqlXmlAnalyzer.exe"));
        Assert.Equal("new-build", actual.AppBuildId);
        Assert.Equal(EvidenceBundle.Hash(Path.Combine(dir, "SqlXmlAnalyzer.Core.dll")), actual.CoreSHA256);
        Assert.Equal(EvidenceBundle.Hash(dir + ".manifest.json"), actual.Payload.ManifestSHA256);
        Assert.Equal(original, EvidenceBundle.Hash(expected));
    }

    [Theory]
    [InlineData("SqlXmlAnalyzer.exe")]
    [InlineData("SqlXmlAnalyzer.Core.dll")]
    public void FrozenApplication_TamperedCurrentPayloadFailsBeforeIdentityIsReported(string file)
    {
        string dir = WriteSyntheticApplication();
        File.AppendAllText(Path.Combine(dir, file), "tampered");
        Assert.Throws<ProbeIssue>(() => FrozenPayload.VerifyApplication(Path.Combine(dir, "SqlXmlAnalyzer.exe")));
    }

    [Fact]
    public void FrozenApplication_ManifestForDifferentDestinationIsRejected()
    {
        string dir = WriteSyntheticApplication();
        string manifestPath = dir + ".manifest.json";
        var manifest = JsonSerializer.Deserialize<PayloadManifest>(File.ReadAllText(manifestPath))!;
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest with { Destination = Path.Combine(_root, "wrong", "app") }));
        Assert.Throws<ProbeIssue>(() => FrozenPayload.VerifyApplication(Path.Combine(dir, "SqlXmlAnalyzer.exe")));
    }

    private string WriteSyntheticApplication()
    {
        string dir = Path.Combine(_root, "new-build", "app");
        Directory.CreateDirectory(dir);
        var files = new[] { "SqlXmlAnalyzer.exe", "SqlXmlAnalyzer.Core.dll" }.Select(name =>
        {
            string path = Path.Combine(dir, name);
            File.WriteAllText(path, "synthetic " + name);
            return new PayloadFile(name, EvidenceBundle.Hash(path), new FileInfo(path).Length);
        }).ToArray();
        File.WriteAllText(dir + ".manifest.json", JsonSerializer.Serialize(new PayloadManifest("synthetic", dir, true, files)));
        return dir;
    }

    public void Dispose()
    {
        // Only this test's GUID directory under the fixed self-test parent can be removed.
        string parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer.AutoQA.SelfTests")) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(_root).StartsWith(parent, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Cleanup outside self-test root");
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void SemanticWorkflow_PassCannotBecomeNativeInputGatePass()
    {
        var result = new RunResult { RunId = "semantic-self-check", Mode = "UiaSemantic", InteractionMode = "UIA_SEMANTIC", CaseId = "UIA-Deadlock" };
        var bundle = new EvidenceBundle(Path.Combine(_root, "semantic-self-check"), result);
        foreach (var id in EvidenceBundle.SemanticRequired) bundle.Add(id, "PASS", "NONE", "synthetic", "synthetic");
        Assert.Equal(0, bundle.Finish());
        Assert.Equal("NO", result.ReadyForM1Ui);
        Assert.DoesNotContain(result.Steps, s => s.Step == "NativeInput");
        Assert.All(result.Steps, s => Assert.Equal("UIA-Deadlock", s.CaseId));
    }

    [Fact]
    public void SemanticOptionalProperty_PreservesUnsupportedReasonButDoesNotHideAccessErrors()
    {
        var missing = SemanticWorkflow.ObserveOptional(() => throw new FlaUI.Core.Exceptions.PropertyNotSupportedException("IsOffscreen unavailable", null!));
        string json = JsonSerializer.Serialize(missing);
        Assert.Contains("UNAVAILABLE", json);
        Assert.Contains("IsOffscreen unavailable", json);
        Assert.Equal(false, SemanticWorkflow.ObserveOptional(() => false));
        Assert.Throws<UnauthorizedAccessException>(() => SemanticWorkflow.ObserveOptional(() => throw new UnauthorizedAccessException("UIA denied")));
    }
}
