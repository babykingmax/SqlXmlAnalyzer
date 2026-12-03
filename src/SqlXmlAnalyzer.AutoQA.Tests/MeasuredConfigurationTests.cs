using System.Text.Json;
using System.Text.Json.Nodes;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class MeasuredConfigurationTests
{
    public static JsonObject Observed(int scale = 100, bool negativeMonitor = false)
    {
        int monitorX = negativeMonitor ? -1920 : 0;
        return JsonSerializer.SerializeToNode(new
        {
            Requested = new { Id = $"1366x768-{scale}-Light" },
            Metrics = new
            {
                Handle = 123L, OuterPixels = new { X = monitorX + 20, Y = 20, Width = 1366, Height = 768 },
                ClientPixels = new { X = 0, Y = 0, Width = 1350, Height = 730 }, WindowDpi = scale * 96 / 100,
                ClientDip = new { Width = 1350.0 * 100 / scale, Height = 730.0 * 100 / scale }
            },
            Screen = new
            {
                Bounds = new { X = monitorX, Y = 0, Width = 1920, Height = 1200 },
                WorkingArea = new { X = monitorX, Y = 0, Width = 1920, Height = 1160 }
            },
            Theme = "Light"
        })!.AsObject();
    }

    private static RunResult Run(JsonObject observation, int scale = 100)
    {
        var result = new RunResult
        {
            RunId = "measured", Mode = "Matrix", CaseId = "M1-Matrix-Plan", ConfigurationId = $"1366x768-{scale}-Light",
            AppManifestSHA256 = "app", ProbeManifestSHA256 = "probe", DisplayObservation = observation
        };
        result.Steps.Add(new(result.CaseId, "Configuration", "PASS", "TEST", "fixed configuration", "observed", 0, DateTimeOffset.UtcNow, ["display.json"]));
        return result;
    }

    [Theory]
    [InlineData("missing-screen")]
    [InlineData("empty-screen")]
    [InlineData("small-workarea")]
    [InlineData("outside-screen")]
    [InlineData("outside-workarea")]
    [InlineData("missing-client")]
    [InlineData("missing-dip")]
    [InlineData("mismatched-dip")]
    [InlineData("oversized-client")]
    public void CompleteDisplayObservationIsRequiredForMatrixApproval(string change)
    {
        var actual = Observed();
        var metrics = actual["Metrics"]!.AsObject();
        var screen = actual["Screen"]!.AsObject();
        switch (change)
        {
            case "missing-screen": actual.Remove("Screen"); break;
            case "empty-screen": screen["Bounds"]!["Width"] = 0; break;
            case "small-workarea": screen["WorkingArea"]!["Height"] = 700; break;
            case "outside-screen": screen["WorkingArea"]!["X"] = 1920; break;
            case "outside-workarea": metrics["OuterPixels"]!["X"] = 1000; break;
            case "missing-client": metrics.Remove("ClientPixels"); break;
            case "missing-dip": metrics.Remove("ClientDip"); break;
            case "mismatched-dip": metrics["ClientDip"]!["Width"] = 1500; break;
            case "oversized-client": metrics["ClientPixels"]!["Width"] = 1400; break;
        }
        Assert.False(NativeAcceptance.ObservedConfigurationMatches(Run(actual)));
    }

    [Theory]
    [InlineData(100, false)]
    [InlineData(150, false)]
    [InlineData(200, false)]
    [InlineData(100, true)]
    [InlineData(150, true)]
    [InlineData(200, true)]
    public void PhysicalWindowMayBeSmallerThanDisplayAndUseNegativeMonitorCoordinates(int scale, bool negativeMonitor)
        => Assert.True(NativeAcceptance.ObservedConfigurationMatches(Run(Observed(scale, negativeMonitor), scale)));
}
