using System.Text.Json;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class NativeFixtureTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AutoQA.NativeFixtures", Guid.NewGuid().ToString("N"));

    [Fact]
    public void AuthoringPreservesOriginalsAndFreezesIndependentLongMissingAndScaleFacts()
    {
        string fixtureSource = Path.Combine(AppContext.BaseDirectory, "Fixtures", "NativeSource");
        string original = Path.Combine(fixtureSource, "SqlXmlAnalyzer.Tests/TestData/imp13_overlapping_deadlock.xdl");
        string before = EvidenceBundle.Hash(original);
        NativeFixtures.Prepare(fixtureSource, _root);
        Validation.Fixtures(Path.Combine(_root, "fixtures.json"));
        Assert.Equal(before, EvidenceBundle.Hash(original));
        Assert.Equal(before, EvidenceBundle.Hash(Path.Combine(_root, "imp13_overlapping_deadlock.xdl")));
        var longXml = SafeXmlHelper.ParseSafe(File.ReadAllText(Path.Combine(_root, "long-missing.xdl")));
        var a = longXml.Root!.Element("process-list")!.Elements("process").Single(e => (string?)e.Attribute("id") == "a");
        string sql = a.Element("inputbuf")!.Value;
        Assert.Equal(24015, sql.Length); Assert.StartsWith("SELECT xxx", sql); Assert.EndsWith("\n-- tail", sql);
        var b = longXml.Root.Element("process-list")!.Elements("process").Single(e => (string?)e.Attribute("id") == "b");
        Assert.Null(b.Element("inputbuf")); Assert.Null(b.Element("executionStack"));
        var graph = SafeXmlHelper.ParseSafe(File.ReadAllText(Path.Combine(_root, "large.xdl"))).Root!;
        Assert.Equal(81, graph.Element("process-list")!.Elements().Count());
        Assert.Equal(80, graph.Element("resource-list")!.Elements().Count());
        Assert.Throws<IOException>(() => NativeFixtures.Prepare(fixtureSource, _root));
        File.AppendAllText(Path.Combine(_root, "native-expected.json"), " ");
        Assert.Throws<ProbeIssue>(() => Validation.Fixtures(Path.Combine(_root, "fixtures.json")));
    }
    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
