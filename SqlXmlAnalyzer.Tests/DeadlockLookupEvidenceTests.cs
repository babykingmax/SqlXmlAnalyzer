using System.Text;
using System.IO;
using FluentAssertions;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Tests.Utilities;

namespace SqlXmlAnalyzer.Tests;

public sealed class DeadlockLookupEvidenceTests
{
    private static DeadlockAnalysisOutput Analyze(string xml)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return new DeadlockAnalysisService().Analyze(SafeXmlHelper.LoadSafe(stream));
    }

    private static string Sample => EmbeddedResourceHelper.GetResourceContent("imp13_overlapping_deadlock.xdl");

    [Fact]
    public void Analyze_SameIndexResources_DoNotImplyLookup()
        => Analyze(Sample).Patterns.Should().NotContain(p => p.RuleId == "RULE_DEADLOCK_LOOKUP");

    [Theory]
    [InlineData("indexname=\"synthetic.Index\"", "")]
    [InlineData("objectname=\"synthetic.Table\"", "")]
    [InlineData("objectname=\"synthetic.Table\"", "objectname=\"(未知)\"")]
    public void Analyze_MissingIdentity_DoesNotInventAccessPaths(string field, string replacement)
    {
        string xml = Sample.Replace(field, replacement);
        Analyze(xml).Patterns.Should().NotContain(p => p.RuleId == "RULE_DEADLOCK_LOOKUP");
    }

    [Fact]
    public void Analyze_DifferentIndexNames_ReportsNamesWithoutInventingTypesOrLookup()
    {
        var document = SafeXmlHelper.LoadSafe(new MemoryStream(Encoding.UTF8.GetBytes(Sample)));
        document.Descendants("keylock").Last().SetAttributeValue("indexname", "another.Index");
        var diagnostic = new DeadlockAnalysisService().Analyze(document).Patterns.Single(p => p.RuleId == "RULE_DEADLOCK_LOOKUP");
        diagnostic.Description.Should().Contain("不同 indexname").And.NotContain("SQL 文本");
        diagnostic.Confidence.ToString().Should().Be("Low");
        diagnostic.Evidence.Should().HaveCount(2).And.OnlyContain(e => e.Name == "resource");
        diagnostic.Evidence.Select(e => e.Value).Should().Contain(v => v.Contains("another.Index"));
        diagnostic.LikelyCause.Should().Contain("不能证明").And.Contain("索引类型未知").And.Contain("完整事务");
    }

    [Fact]
    public void Analyze_SameObjectNameInDifferentDatabases_DoesNotCombineIndexClues()
    {
        var document = SafeXmlHelper.LoadSafe(new MemoryStream(Encoding.UTF8.GetBytes(Sample)));
        var second = document.Descendants("keylock").Last();
        second.SetAttributeValue("dbid", "6"); second.SetAttributeValue("indexname", "another.Index");
        new DeadlockAnalysisService().Analyze(document).Patterns.Should().NotContain(p => p.RuleId == "RULE_DEADLOCK_LOOKUP");
    }

    [Fact]
    public void Analyze_ExistingSqlTextHeuristic_RemainsCandidateWithTextOnlyReason()
    {
        var document = SafeXmlHelper.LoadSafe(new MemoryStream(Encoding.UTF8.GetBytes(Sample)));
        document.Descendants("inputbuf").First().Value = "select * from T where Id=1; update T set X=2";
        var diagnostic = new DeadlockAnalysisService().Analyze(document).Patterns.Single(p => p.RuleId == "RULE_DEADLOCK_LOOKUP");
        diagnostic.Description.Should().Contain("SQL 文本").And.NotContain("不同 indexname");
        diagnostic.Evidence.Should().ContainSingle().Which.Name.Should().Be("sql-text-hint");
        diagnostic.LikelyCause.Should().Contain("不能证明").And.Contain("完整事务");
    }
}
