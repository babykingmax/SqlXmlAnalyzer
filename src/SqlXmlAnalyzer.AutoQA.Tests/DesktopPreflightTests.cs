using SqlXmlAnalyzer.UiTests;
using Xunit;
namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class DesktopPreflightTests
{
    private static DesktopObservation Ready => new(0, 0, true, 0, "Default", "Default", "WinSta0", true, 0);
    [Fact] public void AllRequiredConditionsPermitLaunch() => Assert.Empty(DesktopPreflight.Failures(Ready));
    [Fact]
    public void RemoteColorQueryFailureDoesNotMeanSdrOrInputFailure()
    {
        Assert.Equal("UNKNOWN", DisplayColor.Classify(5, null).ColorState);
        Assert.Equal("ACCESS_DENIED", DisplayColor.Classify(5, null).QueryState);
        Assert.Equal("UNKNOWN", DisplayColor.Classify(0, []).ColorState);
        Assert.Equal("SDR", DisplayColor.Classify(0, [false, false]).ColorState);
        Assert.Contains("SDR_NOT_CONFIRMED", DisplayColor.Classify(0, [false, true]).ColorState);
        Assert.Empty(DesktopPreflight.Failures(Ready));
    }
    [Theory]
    [InlineData("Disconnected", "SESSION_NOT_ACTIVE")]
    [InlineData("Query", "SESSION_QUERY_UNAVAILABLE")]
    [InlineData("Denied", "INPUT_DESKTOP_ACCESS_DENIED")]
    [InlineData("Mismatch", "DESKTOP_MISMATCH")]
    [InlineData("Name", "DESKTOP_NAME_UNAVAILABLE")]
    [InlineData("Cursor", "CURSOR_ACCESS_DENIED")]
    public void EachFailureIsSpecificAndCannotLaunch(string scenario, string code)
    {
        var value = scenario switch {
            "Disconnected" => Ready with { WtsState = 4 }, "Query" => Ready with { WtsState = null, WtsError = 5 },
            "Denied" => Ready with { InputAccessible = false, InputError = 5, InputDesktop = null },
            "Mismatch" => Ready with { InputDesktop = "Winlogon" }, "Name" => Ready with { CurrentDesktop = "ERROR:5" },
            _ => Ready with { CursorSucceeded = false, CursorError = 5 } };
        Assert.Contains(DesktopPreflight.Failures(value), f => f.Code == code);
        Assert.Throws<ProbeIssue>(() => DesktopPreflight.Require(value));
    }
}
