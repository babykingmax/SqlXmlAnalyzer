using System.Text.Json;
using System.Diagnostics.CodeAnalysis;

namespace SqlXmlAnalyzer.UiTests;

// Import qualification from one completed M0. Desktop sampling and visual approval
// remain independent outcomes; neither is substituted for the native/WGC gate.
public static class M0GateEvidence
{
    public static object Validate(string directory, string app, string probe)
    {
        string root = Path.GetFullPath(directory);
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        JsonElement Read(string relative)
        {
            string path = CaptureEvidenceStore.Resolve(root, relative);
            hashes[relative] = EvidenceBundle.Hash(path);
            return JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(path), EvidenceBundle.Json);
        }
        void Bound(JsonElement document, string runId)
        {
            Require(document.GetProperty("RunId").GetString() == runId, "RUN_IDENTITY");
            Require(document.GetProperty("AppManifestSHA256").GetString() == app
                && document.GetProperty("ProbeManifestSHA256").GetString() == probe, "MANIFEST_IDENTITY");
        }
        try
        {
            var result = Read("results.json").Deserialize<RunResult>(EvidenceBundle.Json)
                ?? throw new InvalidDataException("M0_GATE_EMPTY_RESULT");
            Require(result.Steps != null && result.Steps.All(s => s != null) && result.Captures != null, "RESULT_STRUCTURE");
            Require(result.EvidenceSchemaVersion == 2, "LEGACY_EVIDENCE_INSUFFICIENT");
            Require(result.RunId == Path.GetFileName(Path.TrimEndingDirectorySeparator(root)), "DIRECTORY_IDENTITY");
            var before = Read("payload-before.json"); var after = Read("payload-after.json");
            foreach (var payload in new[] { before, after })
            {
                Require(payload.GetProperty("RunId").GetString() == result.RunId, "PAYLOAD_RUN_IDENTITY");
                Require(payload.GetProperty("App").GetProperty("ManifestSHA256").GetString() == app
                    && payload.GetProperty("Probe").GetProperty("ManifestSHA256").GetString() == probe, "PAYLOAD_IDENTITY");
            }
            NativeAcceptance.RequireGate(result, app, probe, app, probe);
            var supervisor = Read("supervisor-completion.json");
            Require(supervisor.GetProperty("RunId").GetString() == result.RunId
                && supervisor.GetProperty("CompletedWithinDeadline").GetBoolean()
                && supervisor.GetProperty("OwnedJobClosed").GetBoolean(), "SUPERVISOR_COMPLETION");
            var environment = Read("environment-preflight.json"); Bound(environment, result.RunId);
            var observed = environment.GetProperty("Environment");
            Require(observed.GetProperty("ProcessId").GetInt32() == supervisor.GetProperty("WorkerPid").GetInt32()
                && environment.GetProperty("WorkerStartTicks").GetInt64() == supervisor.GetProperty("WorkerStartTicks").GetInt64(), "PREFLIGHT_WORKER");
            var desktop = observed.GetProperty("DesktopObservation").Deserialize<DesktopObservation>(EvidenceBundle.Json);
            Require(desktop != null && DesktopPreflight.Failures(desktop).Length == 0, "DESKTOP_PREFLIGHT");

            var owned = Read("owned-app.json");
            Require(observed.GetProperty("TimestampUtc").GetDateTimeOffset() <= owned.GetProperty("StartUtc").GetDateTimeOffset(), "PREFLIGHT_AFTER_LAUNCH");
            var intent = Read("uia/input-intent.json"); Bound(intent, result.RunId);
            var action = Read("uia/native-action.json"); Bound(action, result.RunId);
            var identity = new CaptureIdentity(owned.GetProperty("Id").GetInt32(),
                owned.GetProperty("StartUtc").GetDateTime().ToUniversalTime().Ticks, intent.GetProperty("TargetHwnd").GetInt64());
            Require(identity.ProcessId == intent.GetProperty("TargetPid").GetInt32() && identity.Hwnd != 0, "OWNED_PROCESS");
            var inputTime = intent.GetProperty("TimestampUtc").GetDateTimeOffset();
            long inputQpc = intent.GetProperty("QpcTicks").GetInt64(), actionQpc = action.GetProperty("QpcTicks").GetInt64();
            Require(action.GetProperty("TimestampUtc").GetDateTimeOffset() >= inputTime && inputQpc > 0 && actionQpc > inputQpc, "ACTION_OBSERVATION_ORDER");
            string initial = intent.GetProperty("Before").GetString()!;
            string expected = intent.GetProperty("Expected").GetString()!;
            Require(initial is "On" or "Off" && expected == (initial == "On" ? "Off" : "On"), "EXPECTED_TRANSITION");
            Require(action.GetProperty("Before").GetString() == initial && action.GetProperty("Expected").GetString() == expected
                && action.GetProperty("Actual").GetString() == expected, "ACTUAL_TRANSITION");
            var delivery = action.GetProperty("Action").Deserialize<NativeDelivery>(EvidenceBundle.Json);
            Require(delivery != null && delivery.Requested > 0 && delivery.Inserted == delivery.Requested
                && delivery.Mechanism == "Win32.SendInput" && delivery.Before?.HeldKeys != null && delivery.After?.HeldKeys != null, "NATIVE_DELIVERY");
            NativeInput.Check(identity, delivery!.Before); NativeInput.Check(identity, delivery.After!);

            CaptureEvidenceStore.ValidateInventory(root, result);
            foreach (string filename in new[] { "window-before.png", "window-after.png" })
            {
                var captures = result.Captures.Where(c => c.Image == "screenshots/" + filename).ToArray();
                Require(captures.Length == 1, "WGC_CAPTURE_COUNT");
                var capture = captures.Single();
                Require(capture.Kind == WindowFrameCapture.Kind && capture.Identity == identity, "WGC_IDENTITY");
                Require(filename == "window-before.png" ? capture.CompletedUtc <= inputTime : capture.StartedUtc >= inputTime, "WGC_ACTION_ORDER");
                CaptureEvidenceStore.ValidateCapture(root, result, capture);
                var metadata = Read(capture.Sidecar).Deserialize<CaptureSidecar>(EvidenceBundle.Json)!.Metadata;
                Require(filename == "window-before.png" ? metadata.GetProperty("FrameQpcTicks").GetInt64() < inputQpc
                    : capture.OperationQpcTicks >= actionQpc, "WGC_QPC_ACTION_ORDER");
                foreach (string relative in new[] { capture.Image, capture.Sidecar, capture.StateEvidence, capture.ReviewTemplate })
                    hashes[relative] = EvidenceBundle.Hash(CaptureEvidenceStore.Resolve(root, relative));
                var state = Read(capture.StateEvidence).Deserialize<CaptureState>(EvidenceBundle.Json)!;
                var snapshot = state.Snapshot;
                string actual = filename == "window-before.png" ? initial : expected;
                foreach (string phase in new[] { "Before", "After" })
                {
                    var observedState = snapshot.GetProperty(phase);
                    Require(observedState.GetProperty("Identity").Deserialize<CaptureIdentity>(EvidenceBundle.Json) == identity
                        && observedState.GetProperty("ThemeState").GetString() == actual
                        && observedState.GetProperty("ForegroundHwnd").GetInt64() == identity.Hwnd, "CAPTURE_STATE");
                }
                Require(snapshot.GetProperty("Before").GetProperty("RuntimeId").GetRawText()
                    == snapshot.GetProperty("After").GetProperty("RuntimeId").GetRawText(), "CAPTURE_CONTROL_REBUILT");
                var controlRuntime = snapshot.GetProperty("Before").GetProperty("RuntimeId").Deserialize<int[]>();
                var inputRuntime = intent.GetProperty("ControlRuntimeId").Deserialize<int[]>();
                Require(controlRuntime is { Length: > 0 } && inputRuntime is { Length: > 0 }
                    && controlRuntime.SequenceEqual(inputRuntime), "INPUT_CAPTURE_CONTROL_IDENTITY");
            }
            _ = WindowFrameCapture.CompareFrames(Path.Combine(root, "screenshots/window-before.png"), Path.Combine(root, "screenshots/window-after.png"));
            foreach (var file in hashes)
                Require(EvidenceBundle.Hash(CaptureEvidenceStore.Resolve(root, file.Key)) == file.Value, "INPUT_CHANGED_DURING_IMPORT");
            return new { result.RunId, AppManifestSHA256 = app, ProbeManifestSHA256 = probe,
                Qualified = true, UiGate = "PASS", DesktopSampling = result.Steps.SingleOrDefault(s => s.Step == "DesktopPixelCapture")?.Outcome ?? "NOT_RUN",
                VerifiedFiles = hashes, Source = root, ImportedUtc = DateTimeOffset.UtcNow };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "M0_GATE_EVIDENCE_INVALID: " + error.Message); }
    }

    private static void Require([DoesNotReturnIf(false)] bool condition, string reason)
    { if (!condition) throw new InvalidDataException("M0_GATE_" + reason); }
}
