using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class NativeSubcheckActualTests
{
    [Theory]
    [InlineData("NOT_RUN")][InlineData("")][InlineData(" ")]
    public void PassLabelCannotReplaceMissingActual(string actual)
    {
        var result = Complete(); result.Subchecks[0] = result.Subchecks[0] with { Actual = actual };
        Assert.Equal("NOT_RUN", NativeSubchecks.Outcome(result, "U03"));
    }
    [Fact]
    public void PassWithoutAnyEvidencePathIsRejected()
    {
        var result = Complete(); result.Subchecks[0] = result.Subchecks[0] with { Evidence = [] };
        Assert.NotEqual("PASS", NativeSubchecks.Outcome(result, "U03"));
    }
    private static RunResult Complete()
    {
        var result = new RunResult { RunId = "r", AppManifestSHA256 = "a", ProbeManifestSHA256 = "p" };
        result.Subchecks.AddRange(NativeSubchecks.Required("U03").Select(item => new NativeSubcheck("r", "a", "p", "U03", item,
            "required", "live observation", "PASS", "OBSERVED", DateTimeOffset.UtcNow, ["uia/check-" + item + ".json"])));
        return result;
    }
}
