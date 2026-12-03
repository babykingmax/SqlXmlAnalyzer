using SqlXmlAnalyzer.UiTests;
using Xunit;
namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class NativeEvidenceTests
{
    private static RunResult Run() => new() { RunId = "r", AppManifestSHA256 = "a", ProbeManifestSHA256 = "p" };
    private static NativeSubcheck Item(string item, string actual = "observed", string outcome = "PASS") =>
        new("r", "a", "p", "U02", item, "required", actual, outcome, "OBSERVED", DateTimeOffset.UtcNow, ["uia/a.json"]);
    [Fact]
    public void UnobservableCountAndForgedCountCannotPass()
    {
        var run = Run(); run.Subchecks.AddRange(NativeSubchecks.Required("U02").Select(x => Item(x)));
        Assert.Equal("NEEDS_REVIEW", NativeSubchecks.Outcome(run, "U02"));
        run.Subchecks.RemoveAll(x => x.Item == "HandlerCount");
        run.Subchecks.Add(Item("HandlerCount", "NOT_OBSERVABLE", "NEEDS_REVIEW"));
        Assert.Equal("NEEDS_REVIEW", NativeSubchecks.Outcome(run, "U02"));
        run.Subchecks.RemoveAll(x => x.Item == "Drag");
        Assert.Equal("NOT_RUN", NativeSubchecks.Outcome(run, "U02"));
    }
    [Theory] [InlineData("run")] [InlineData("app")] [InlineData("probe")] [InlineData("duplicate")]
    public void SubchecksCannotBeSpliced(string kind)
    {
        var run = Run(); run.Subchecks.AddRange(NativeSubchecks.Required("U02").Select(x => Item(x)));
        var first = run.Subchecks[0];
        run.Subchecks[0] = kind switch { "run" => first with { RunId = "old" }, "app" => first with { AppManifestSHA256 = "old" }, "probe" => first with { ProbeManifestSHA256 = "old" }, _ => first };
        if (kind == "duplicate") run.Subchecks.Add(first);
        Assert.Equal("FAIL", NativeSubchecks.Outcome(run, "U02"));
    }
    [Fact]
    public void AiReviewAloneUnknownSdrOrDifferentImageCannotApproveVisualBaseline()
    {
        var identity = new VisualIdentity("r", "a", "p", "hash");
        var review = VisualReview.Pending(identity, "frame.png", "uia/state.json", "SDR");
        review = review with { AiReviewer = "assistant", AiConclusion = "PASS", Clipping = "PASS", Occlusion = "PASS", Readability = "PASS", Focus = "PASS" };
        Assert.Equal("NEEDS_REVIEW", VisualReview.Outcome(review, identity));
        review = review with { HumanReviewer = "user", HumanConclusion = "PASS" };
        Assert.Equal("PASS", VisualReview.Outcome(review, identity));
        Assert.Equal("NEEDS_REVIEW", VisualReview.Outcome(review with { ColorState = "UNKNOWN" }, identity));
        Assert.Equal("FAIL", VisualReview.Outcome(review, identity with { ImageSHA256 = "different" }));
        Assert.Equal("NEEDS_REVIEW", VisualReview.Outcome(review with { Focus = "NOT_OBSERVABLE" }, identity));
    }
}
