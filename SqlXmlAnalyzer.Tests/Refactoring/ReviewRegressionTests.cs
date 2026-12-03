using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Refactoring;
using SqlXmlAnalyzer.Refactoring.Rules;

namespace SqlXmlAnalyzer.Tests.Refactoring;

public sealed class ReviewRegressionTests
{
    private static SqlRefactoringEngine Engine(ISqlRefactorRule rule) =>
        new([rule], new DefaultRuleFilter(), NullLogger<SqlRefactoringEngine>.Instance);

    public static TheoryData<string, string> UnsafeMembershipCases => new()
    {
        { "IN", "SELECT a.Id FROM A a WHERE a.Id IN (SELECT b.Id FROM B b);" },
        { "IN", "SELECT * FROM A a WHERE a.Id IN (SELECT TOP (0) b.Id FROM B b);" },
        { "IN", "SELECT a.Id FROM A a WHERE a.Id IN (SELECT TOP (1) WITH TIES b.Id FROM B b ORDER BY b.Id);" },
        { "IN", "SELECT a.Id FROM A a WHERE a.Id IN (SELECT MAX(b.Id) FROM B b);" },
        { "IN", "SELECT a.Id FROM A a WHERE a.Id IN (SELECT DISTINCT b.Id FROM B b WHERE b.K=a.K);" },
        { "IN", "SELECT a.Id FROM A a WHERE a.Id NOT IN (SELECT b.Id FROM B b);" },
        { "EXISTS", "SELECT a.Id FROM A a WHERE EXISTS (SELECT 1 FROM B b WHERE b.Id=a.Id);" },
        { "EXISTS", "SELECT a.Id FROM A a WHERE NOT EXISTS (SELECT 1 FROM B b WHERE b.Id=a.Id OR b.Id IS NULL);" },
        { "EXISTS", "SELECT a.Id FROM A a WHERE NOT EXISTS (SELECT TOP (0) 1 FROM B b WHERE b.Id=a.Id);" },
        { "EXISTS", "SELECT a.Id FROM A a WHERE EXISTS (SELECT COUNT(*) FROM B b WHERE b.Id=a.Id);" },
        { "EXISTS", "SELECT * FROM A a WHERE EXISTS (SELECT 1 FROM B b LEFT JOIN C c ON c.Id=b.Id WHERE c.Id=a.Id OR c.Id IS NULL);" }
    };

    [Theory]
    [MemberData(nameof(UnsafeMembershipCases))]
    public void Membership_WithoutSemanticProof_PreservesSourceForAllEntryPoints(string kind, string sql)
    {
        ISqlRefactorRule rule = kind == "IN" ? new SubqueryToJoinRule() : new ExistsToJoinRule();
        string reason = kind == "IN" ? "UnprovenInSemiJoinEquivalence" : "UnprovenExistsJoinEquivalence";
        foreach (bool dryRun in new[] { false, true })
        {
            var result = Engine(rule).Run(sql, new AnalysisReport([]), new(EnabledRuleIds: [rule.RuleId]), dryRun);
            result.IsSuccess.Should().BeTrue();
            result.OutputSql.Should().Be(sql);
            result.Review!.PreviewSql.Should().Be(sql);
            result.Review.Proposals.Should().BeEmpty();
            result.Context.RefactorChanges.Should().BeEmpty();
            result.Context.SafetySkips.Should().ContainSingle(s => s.ReasonCode == reason);
        }
        var fragment = Parse(sql);
        var context = new RefactorContext(sql);
        rule.Apply(fragment, context).IsApplied.Should().BeFalse();
        rule.Apply(fragment, context).Fragment.Should().BeSameAs(fragment);
        context.SafetySkips.Should().ContainSingle();
        Render(fragment).Should().Be(Render(Parse(sql)));
    }

    [Theory]
    [InlineData("ISNULL(c, 0.5)=0")]
    [InlineData("0=ISNULL(c, 0.5)")]
    [InlineData("ISNULL(c, 'AB')='AB'")]
    [InlineData("COALESCE(c, 0.5)=0")]
    [InlineData("ISNULL(c, N'é')=N'e'")]
    [InlineData("NOT (ISNULL(c,0.5)=0)")]
    [InlineData("ISNULL(c,0.5) IN (0,NULL)")]
    [InlineData("COALESCE(c,0.5) NOT IN (0,NULL)")]
    public void NullReplacement_WithoutTypeEvidence_IsPreservedInLayeredAndCompatibilityPaths(string predicate)
    {
        string sql = $"SELECT c FROM dbo.T WHERE {predicate};";
        var result = Engine(new IsNullComparisonRefactorRule()).Run(sql, new AnalysisReport([]), new(), false);
        result.OutputSql.Should().Be(sql);
        result.Review!.Proposals.Should().BeEmpty();
        result.Context.SafetySkips.Should().ContainSingle(s => s.ReasonCode == "UnprovenNullReplacementEquivalence");
        var legacy = new Core.Refactoring.SqlRefactorEngine().Refactor(sql, out var errors);
        errors.Should().BeEmpty();
        Render(Parse(legacy)).Should().Be(Render(Parse(sql)));
    }

    [Theory]
    [InlineData("t_sub_0", "Id")]
    [InlineData("T_SUB_0", "Id")]
    [InlineData("[t_sub_0]", "Id")]
    [InlineData("a", "agg_0")]
    [InlineData("a", "[AGG_0]")]
    public void ScalarRewrite_ReservesExistingAliasesAndProjectedColumns(string alias, string key)
    {
        string sql = $"SELECT {alias}.Id, (SELECT COUNT(*) FROM B b WHERE b.{key}={alias}.Id) AS n FROM A {alias};";
        var engine = Engine(new ScalarSubqueryToJoinRule());
        var result = engine.Run(sql, new AnalysisReport([]), new(), false);
        result.IsSuccess.Should().BeTrue();
        result.Context.RefactorChanges.Should().ContainSingle();
        result.OutputSql.Should().Contain("AS t_sub_1").And.Contain("COUNT(*) AS agg_1");
        engine.Run(sql, new AnalysisReport([]), new(), false).OutputSql.Should().Be(result.OutputSql);
        var subquery = ScalarSubqueryToJoinRule.GetRewriteableSubqueries(sql).Single();
        ScalarSubqueryToJoinRule.TryRewriteSelectedSubquery(sql, subquery.StartOffset, subquery.FragmentLength, out var quickFix).Should().BeTrue();
        Render(Parse(quickFix)).Should().Be(Render(Parse(result.OutputSql)));
        var quickFixReview = new Core.Services.SqlQuickFixService()
            .TryRewriteSelectedSubquery(sql, subquery.StartOffset, subquery.FragmentLength);
        quickFixReview.IsAvailable.Should().BeTrue();
        quickFixReview.Review!.Proposals.Should().ContainSingle()
            .Which.RuleVersion.Should().Be(new ScalarSubqueryToJoinRule().RuleVersion);
    }

    [Fact]
    public void ScalarRewrite_ReservesNamesAcrossExistingDerivedTablesAndMultipleNewJoins()
    {
        const string sql = "SELECT a.Id, (SELECT COUNT(*) FROM B b WHERE b.Id=a.Id) AS n, (SELECT SUM(c.Value) FROM C c WHERE c.Id=a.Id) AS s FROM (SELECT Id FROM A) a CROSS JOIN (SELECT 1 x) t_sub_0 CROSS JOIN (SELECT 2 y) t_sub_1;";
        var result = Engine(new ScalarSubqueryToJoinRule()).Run(sql, new AnalysisReport([]), new(), false);
        result.OutputSql.Should().Contain("AS t_sub_2").And.Contain("AS t_sub_3");
        result.OutputSql.Should().Contain("AS agg_2").And.Contain("AS agg_3");
        result.IsSuccess.Should().BeTrue();
    }

    private static TSqlFragment Parse(string sql)
    {
        var fragment = new TSql160Parser(true).Parse(new StringReader(sql), out var errors);
        errors.Should().BeEmpty();
        return fragment;
    }

    private static string Render(TSqlFragment fragment)
    {
        new Sql160ScriptGenerator().GenerateScript(fragment, out string sql);
        return sql;
    }
}
