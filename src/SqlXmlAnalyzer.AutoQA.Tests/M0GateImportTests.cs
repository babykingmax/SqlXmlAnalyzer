using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class M0GateImportTests
{
    [Fact]
    public void RealGateContractAllowsSeparateDesktopSamplingFailure()
    {
        using var source = new Source();
        var receipt = JsonSerializer.SerializeToElement(M0GateEvidence.Validate(source.Root, "app", "probe"));
        Assert.True(receipt.GetProperty("Qualified").GetBoolean());
        Assert.Equal("BLOCKED", receipt.GetProperty("DesktopSampling").GetString());
    }

    [Theory]
    [InlineData("environment-preflight.json")]
    [InlineData("owned-app.json")]
    [InlineData("uia/input-intent.json")]
    [InlineData("uia/native-action.json")]
    [InlineData("payload-after.json")]
    [InlineData("supervisor-completion.json")]
    [InlineData("screenshots/window-after.png")]
    public void MissingActualEvidenceRejectsReadyFlag(string file)
    {
        using var source = new Source();
        File.Delete(Path.Combine(source.Root, file));
        Assert.Throws<ProbeIssue>(() => M0GateEvidence.Validate(source.Root, "app", "probe"));
    }

    [Theory]
    [InlineData("DeniedDesktop")]
    [InlineData("DifferentWorker")]
    [InlineData("WrongRun")]
    [InlineData("NoActualTransition")]
    [InlineData("DifferentProcess")]
    [InlineData("Legacy")]
    [InlineData("LateWorker")]
    [InlineData("ControlRebuilt")]
    [InlineData("InputAfterFrame")]
    public void CrossRunOrUnobservedStateCannotQualify(string mutation)
    {
        using var source = new Source();
        switch (mutation)
        {
            case "DeniedDesktop": source.Environment(22, false); break;
            case "DifferentWorker": source.Environment(999, true); break;
            case "WrongRun": source.Evidence.Result.RunId = "other"; source.Evidence.Checkpoint(); break;
            case "Legacy": source.Evidence.Result.EvidenceSchemaVersion = 1; source.Evidence.Checkpoint(); break;
            case "NoActualTransition": source.Action("Off"); break;
            case "DifferentProcess": source.Evidence.Write("owned-app.json", new { Id = 88, StartUtc = source.Start }); break;
            case "LateWorker": source.Supervisor(false); break;
            case "ControlRebuilt": source.ChangeIntent("ControlRuntimeId", JsonSerializer.SerializeToNode(new[] { 8, 9 })!); break;
            case "InputAfterFrame": source.ChangeIntent("QpcTicks", JsonSerializer.SerializeToNode(300)!); break;
        }
        Assert.Throws<ProbeIssue>(() => M0GateEvidence.Validate(source.Root, "app", "probe"));
    }

    private sealed class Source : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "AutoQA.GateImport", Guid.NewGuid().ToString("N"));
        public EvidenceBundle Evidence { get; }
        public DateTime Start { get; } = DateTime.UtcNow.AddSeconds(-2);
        private CaptureIdentity Identity => new(33, Start.Ticks, 55);
        public Source()
        {
            var result = new RunResult { EvidenceSchemaVersion = 2, RunId = Path.GetFileName(Root), Mode = "Probe", CaseId = "M0-Desktop",
                AppManifestSHA256 = "app", ProbeManifestSHA256 = "probe", ReadyForM1Ui = "YES", Outcome = "BLOCKED", ExitCode = 3 };
            Evidence = new(Root, result);
            foreach (string step in EvidenceBundle.UiGate)
                result.Steps.Add(new(result.CaseId, step, "PASS", "NONE", "required", "observed", 1, DateTimeOffset.UtcNow, []));
            result.Steps.Add(new(result.CaseId, "DesktopPixelCapture", "BLOCKED", "ENVIRONMENT", "desktop", "denied", 1, DateTimeOffset.UtcNow, []));
            var payload = new { result.RunId, App = new { ManifestSHA256 = "app" }, Probe = new { ManifestSHA256 = "probe" } };
            Evidence.Write("payload-before.json", payload); Evidence.Write("payload-after.json", payload);
            Environment(22, true); Supervisor(true);
            Evidence.Write("owned-app.json", new { Id = 33, StartUtc = Start });
            Capture("window-before.png", "Off", false);
            Evidence.Write("uia/input-intent.json", new { result.RunId, result.AppManifestSHA256, result.ProbeManifestSHA256,
                TargetPid = 33, TargetHwnd = 55, Before = "Off", Expected = "On", ControlRuntimeId = new[] { 1, 2 }, QpcTicks = 150, TimestampUtc = DateTimeOffset.UtcNow });
            Action("On");
            Capture("window-after.png", "On", true);
            result.CompletedUtc = DateTimeOffset.UtcNow; Evidence.Checkpoint();
        }
        public void Environment(int pid, bool ready) => Evidence.Write("environment-preflight.json", new
        {
            Evidence.Result.RunId, Evidence.Result.AppManifestSHA256, Evidence.Result.ProbeManifestSHA256,
            WorkerStartTicks = Start.Ticks,
            Environment = new { ProcessId = pid, TimestampUtc = Start.AddSeconds(-1), DesktopObservation = new DesktopObservation(ready ? 0 : 4, 0, ready, ready ? 0 : 5,
                "Default", "Default", "WinSta0", ready, ready ? 0 : 5) }
        });
        public void Supervisor(bool completed) => Evidence.Write("supervisor-completion.json", new
        { Evidence.Result.RunId, WorkerPid = 22, WorkerStartTicks = Start.Ticks, CompletedWithinDeadline = completed, OwnedJobClosed = true });
        public void ChangeIntent(string key, System.Text.Json.Nodes.JsonNode value)
        {
            string path = Path.Combine(Root, "uia/input-intent.json");
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            json[key] = value;
            File.WriteAllText(path, json.ToJsonString());
        }
        public void Action(string actual)
        {
            var state = new NativeInputState(Identity, 55, 33, true, []);
            Evidence.Write("uia/native-action.json", new { Evidence.Result.RunId, Evidence.Result.AppManifestSHA256, Evidence.Result.ProbeManifestSHA256,
                Before = "Off", Expected = "On", Actual = actual, Action = new NativeDelivery(3, 3, state, state), QpcTicks = 175, TimestampUtc = DateTimeOffset.UtcNow });
        }
        private void Capture(string name, string theme, bool invert)
        {
            string path = Path.Combine(Root, "screenshots", name);
            long operation = invert ? 200 : 100;
            var attempt = CaptureEvidenceStore.Begin(Evidence, path, WindowFrameCapture.Kind, Identity, operation);
            using (var bitmap = new Bitmap(64, 64))
            {
                for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++)
                    bitmap.SetPixel(x, y, Color.FromArgb(invert ? 255 - x : x, invert ? 255 - y : y, invert ? 200 : 20));
                bitmap.Save(path, ImageFormat.Png);
            }
            var state = new { Identity, ThemeState = theme, RuntimeId = new[] { 1, 2 }, ForegroundHwnd = 55 };
            CaptureEvidenceStore.Complete(Evidence, attempt, new CapturedWindow(Identity, operation + 1, operation, 64, 64, 0, 0, name, EvidenceBundle.Hash(path)),
                new { Before = state, After = state }, "SDR");
        }
        public void Dispose() { if (Directory.Exists(Root)) Directory.Delete(Root, true); }
    }
}
