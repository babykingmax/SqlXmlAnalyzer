using System.Text.Json;
using System.Text.RegularExpressions;

namespace SqlXmlAnalyzer.UiTests;

public sealed record DisplayConfiguration(string Id, int Width, int Height, int Scale, string Theme)
{
    public static DisplayConfiguration Parse(string id)
    {
        var match = Regex.Match(id, @"^(1366x768|1920x1080)-(100|150|200)-(Light|Dark)$", RegexOptions.CultureInvariant);
        if (!match.Success) throw new ArgumentException("ConfigurationId must be <1366x768|1920x1080>-<100|150|200>-<Light|Dark>");
        string[] size = match.Groups[1].Value.Split('x');
        return new(id, int.Parse(size[0]), int.Parse(size[1]), int.Parse(match.Groups[2].Value), match.Groups[3].Value);
    }
    public void Verify(int width, int height, uint dpi, string theme)
    {
        if (width != Width || height != Height || dpi * 100 != Scale * 96 || theme != Theme)
            throw new ProbeIssue("BLOCKED", "ENVIRONMENT", $"DISPLAY_CONFIGURATION_MISMATCH requested={Id}; actual={width}x{height},dpi={dpi},theme={theme}");
    }
    public static DisplayConfiguration[] All() => (from size in new[] { "1366x768", "1920x1080" }
        from scale in new[] { 100, 150, 200 } from theme in new[] { "Light", "Dark" } select Parse($"{size}-{scale}-{theme}")).ToArray();
}

public static class NativeAcceptance
{
    public static readonly string[] Cases = ["M1-DeadlockIdentity", "M1-DeadlockInteraction", "M1-AsyncStates", "M1-PlanNavigation", "M1-Matrix-Plan", "M1-Matrix-Deadlock"];
    public static bool IsCase(string mode, string caseId) => (mode == "Smoke" && Cases.Take(4).Contains(caseId))
        || (mode == "Matrix" && Cases.Skip(4).Contains(caseId));
    public static string[] Requirements(string caseId) => caseId switch
    {
        "M1-DeadlockIdentity" => ["U01", "U04", "U07"],
        "M1-DeadlockInteraction" => ["U02", "U03", "U05", "U06"],
        "M1-AsyncStates" => ["U08"], "M1-PlanNavigation" => ["U10"],
        "M1-Matrix-Plan" or "M1-Matrix-Deadlock" => ["U09"], _ => []
    };
    public static string[] Required(string caseId) => new[] { "Validation", "PayloadBefore", "M0Gate", "Isolation", "DesktopPreflight", "Launch", "UIARead", "Foreground", "Configuration", "Import", "Load" }
        .Concat(Requirements(caseId)).Concat(["Workflow", "WindowFrameCapture", "VisualReview", "Cleanup", "PayloadAfter", "FixturesAfter"]).ToArray();

    public static void RequireGate(RunResult gate, string gateApp, string gateProbe, string app, string probe)
    {
        if (gate.Mode != "Probe" || gate.CaseId != "M0-Desktop" || gate.InteractionMode != "NATIVE_INPUT"
            || gate.CompletedUtc == null || gate.ReadyForM1Ui != "YES" || !EvidenceBundle.IsReady(gate.Steps)
            || gate.ExitCode != EvidenceBundle.ExitCode(gate.Outcome)
            || string.IsNullOrWhiteSpace(app) || string.IsNullOrWhiteSpace(probe)
            || gate.AppManifestSHA256 != app || gate.ProbeManifestSHA256 != probe
            || gateApp != app || gateProbe != probe)
            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "M0_GATE_MISSING_OR_DIFFERENT_COMBINATION");
    }
    public static object Gate(string? directory, string app, string probe)
    {
        if (directory == null) throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "M0 gate requires --evidence <same-combination M0 run>");
        return M0GateEvidence.Validate(directory, app, probe);
    }

    public static object Matrix(RunResult result) => new
    {
        Configurations = DisplayConfiguration.All().Select(config => new
        {
            Configuration = config,
            RunId = result.ConfigurationId == config.Id ? result.RunId : null,
            Outcome = result.ConfigurationId == config.Id && result.Mode == "Matrix"
                ? result.Outcome == "PASS" && !ObservedConfigurationMatches(result) ? "NOT_RUN" : result.Outcome : "NOT_RUN",
            Actual = result.ConfigurationId == config.Id ? result.DisplayObservation : null,
            result.AppManifestSHA256, result.ProbeManifestSHA256,
            Reason = "Only this run's observed configuration is attributed; no historical or cross-case PASS inferred"
        }),
        Requirements = Enumerable.Range(1, 10).Select(n => $"U{n:00}").Select(id => new
        {
            Id = id, RunId = result.RunId,
            Outcome = result.Steps.SingleOrDefault(s => s.Step == id)?.Outcome ?? "NOT_RUN",
            Actual = result.Steps.SingleOrDefault(s => s.Step == id)?.Actual ?? "NOT_RUN"
        }),
        Risks = new[] { "R-01", "R-02", "R-03", "R-04" }.Select(id => new { Id = id,
            Outcome = result.Steps.Any(s => s.Step.StartsWith('U') && s.Step.Length == 3 && s.Outcome != "NOT_RUN") ? "NEEDS_REVIEW" : "NOT_RUN",
            Reason = "Requires mapped current-run native and visual observations" })
    };
    public static bool ObservedConfigurationMatches(RunResult result)
    {
        if (result.ConfigurationId == null || result.DisplayObservation == null || string.IsNullOrWhiteSpace(result.AppManifestSHA256)
            || string.IsNullOrWhiteSpace(result.ProbeManifestSHA256) || result.Steps == null
            || !result.Steps.Any(s => s != null && s.Step == "Configuration" && s.Outcome == "PASS")) return false;
        var json = JsonSerializer.SerializeToElement(result.DisplayObservation);
        try
        {
            var config = DisplayConfiguration.Parse(result.ConfigurationId);
            if (json.GetProperty("Requested").GetProperty("Id").GetString() != config.Id) return false;
            var metrics = json.GetProperty("Metrics");
            var outer = Rectangle(metrics.GetProperty("OuterPixels"));
            uint dpi = metrics.GetProperty("WindowDpi").GetUInt32();
            config.Verify(outer.Width, outer.Height, dpi, json.GetProperty("Theme").GetString()!);
            if (metrics.GetProperty("Handle").GetInt64() == 0) return false;
            var screen = json.GetProperty("Screen");
            var bounds = Rectangle(screen.GetProperty("Bounds"));
            var working = Rectangle(screen.GetProperty("WorkingArea"));
            if (!Contains(bounds, working) || !Contains(working, outer)) return false;
            var client = Rectangle(metrics.GetProperty("ClientPixels"));
            if (client.Width > outer.Width || client.Height > outer.Height) return false;
            var dip = metrics.GetProperty("ClientDip");
            double widthDip = dip.GetProperty("Width").GetDouble(), heightDip = dip.GetProperty("Height").GetDouble();
            return double.IsFinite(widthDip) && double.IsFinite(heightDip) && widthDip > 0 && heightDip > 0
                && Math.Abs(widthDip - client.Width * 96.0 / dpi) <= 0.001
                && Math.Abs(heightDip - client.Height * 96.0 / dpi) <= 0.001;

            static (int X, int Y, int Width, int Height) Rectangle(JsonElement element)
            {
                int x = element.GetProperty("X").GetInt32(), y = element.GetProperty("Y").GetInt32();
                int width = element.GetProperty("Width").GetInt32(), height = element.GetProperty("Height").GetInt32();
                if (width <= 0 || height <= 0) throw new ArgumentException("Measured rectangle must have positive dimensions");
                return (x, y, width, height);
            }
            static bool Contains((int X, int Y, int Width, int Height) parent, (int X, int Y, int Width, int Height) child)
                => child.X >= parent.X && child.Y >= parent.Y
                    && (long)child.X + child.Width <= (long)parent.X + parent.Width
                    && (long)child.Y + child.Height <= (long)parent.Y + parent.Height;
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or ArgumentException or ProbeIssue or FormatException or OverflowException) { return false; }
    }
}
