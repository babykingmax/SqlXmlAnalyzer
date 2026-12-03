using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class NativeReadbackTests
{
    [Fact]
    public void MissingCancellationOpportunityIsEvidenceInsufficiency()
    {
        var error = Assert.Throws<ProbeIssue>(() => NativeReadback.CancellationAvailable(false));
        Assert.Equal("BLOCKED", error.Outcome); Assert.Equal("UNCONFIRMED", error.Classification);
    }
    [Theory]
    [InlineData("分析完成")]
    [InlineData("未取消")]
    public void OtherStatesCannotPassCancellation(string status) => Assert.Throws<ProbeIssue>(() => NativeReadback.CancellationCompleted(status));

    [Fact]
    public void FullCopyRejectsTruncationAndWhitespaceChangesButAllowsNewlineNormalization()
    {
        NativeReadback.FullCopy("SELECT 1;\r\n-- tail", "SELECT 1;\n-- tail");
        Assert.Throws<ProbeIssue>(() => NativeReadback.FullCopy("SELECT 1;", "SELECT 1;\n-- tail"));
        Assert.Throws<ProbeIssue>(() => NativeReadback.FullCopy("SELECT 1; ", "SELECT 1;"));
    }

    [Fact]
    public void ClipboardPreservationMaterializesSafeFormatsAndRejectsUnknownObjects()
    {
        var source = new System.Windows.Forms.DataObject();
        source.SetData(System.Windows.Forms.DataFormats.UnicodeText, false, "private original");
        var snapshot = NativeReadback.ClipboardSnapshot(source)!;
        source.SetData(System.Windows.Forms.DataFormats.UnicodeText, false, "changed");
        Assert.Equal("private original", snapshot.GetData(System.Windows.Forms.DataFormats.UnicodeText, false));
        source.SetData("unknown-binary-format", false, new byte[] { 1, 2 });
        Assert.Throws<ProbeIssue>(() => NativeReadback.ClipboardSnapshot(source));
    }
}
