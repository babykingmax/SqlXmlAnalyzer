using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class GateEvidenceTests
{
    private static RunResult Gate()
    {
        var gate = new RunResult { RunId = "m0", Mode = "Probe", CaseId = "M0-Desktop", ReadyForM1Ui = "YES",
            AppManifestSHA256 = "APP", ProbeManifestSHA256 = "PROBE", Outcome = "BLOCKED", ExitCode = 3,
            CompletedUtc = DateTimeOffset.UtcNow };
        foreach (string step in EvidenceBundle.UiGate)
            gate.Steps.Add(new(gate.CaseId, step, "PASS", "NONE", "required", "observed", 1, DateTimeOffset.UtcNow, []));
        return gate;
    }

    [Fact]
    public void MissingM0DesktopPreflightCannotBeImportedAsReady()
    {
        var gate = Gate();
        gate.Steps.RemoveAll(s => s.Step == "DesktopPreflight");
        Assert.Throws<ProbeIssue>(() => NativeAcceptance.RequireGate(gate, "APP", "PROBE", "APP", "PROBE"));
    }

    [Fact]
    public void ConflictingDuplicateStepCannotBeImportedAsReady()
    {
        var gate = Gate();
        gate.Steps.Add(new(gate.CaseId, "NativeInput", "FAIL", "ENVIRONMENT", "input", "rejected", 0, DateTimeOffset.UtcNow, []));
        Assert.Throws<ProbeIssue>(() => NativeAcceptance.RequireGate(gate, "APP", "PROBE", "APP", "PROBE"));
    }

    [Fact]
    public void ResultManifestIdentityMustMatchPayloadIdentity()
    {
        var gate = Gate(); gate.ProbeManifestSHA256 = "DIFFERENT";
        Assert.Throws<ProbeIssue>(() => NativeAcceptance.RequireGate(gate, "APP", "PROBE", "APP", "PROBE"));
    }
}
