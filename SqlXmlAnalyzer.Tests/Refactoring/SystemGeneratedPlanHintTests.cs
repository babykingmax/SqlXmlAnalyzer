using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Refactoring;

namespace SqlXmlAnalyzer.Tests.Refactoring;

public sealed class SystemGeneratedPlanHintTests
{
    [Theory]
    [InlineData("SELECT 1 option (PLAN PER VALUE(ObjectID=0, QueryVariantID=1, predicate_range([db].[dbo].[t].[c]=@p, 10, 100)))", "predicate_range")]
    [InlineData("SELECT 1 PLAN /* diagnostic */ PER VALUE(ObjectID=123, QueryVariantID=7, optional_predicate(@p IS NULL))", "optional_predicate")]
    public void Read_SystemHintPreservesIdentityAndPredicateEvidence(string sql, string kind)
    {
        var hint = SystemGeneratedPlanHint.Read(sql)!;
        hint.HasInvalidIdentity.Should().BeFalse();
        hint.QueryVariantId.Should().BeGreaterThan(0);
        hint.Predicates.Should().ContainSingle(p => p.Kind == kind);
    }

    [Theory]
    [InlineData("SELECT N'PLAN PER VALUE(ObjectID=0, QueryVariantID=1)' AS description;")]
    [InlineData("SELECT 1; -- PLAN PER VALUE(ObjectID=0, QueryVariantID=1)")]
    [InlineData("SELECT 1; /* PLAN PER VALUE(ObjectID=0, QueryVariantID=1) */")]
    [InlineData("SELECT [PLAN PER VALUE(ObjectID=0, QueryVariantID=1)] FROM t;")]
    public void Contains_QuotedContentAndCommentsDoNotBlockValidSql(string sql)
    {
        SystemGeneratedPlanHint.Contains(sql).Should().BeFalse();
        var result = Engine().Run(sql, new AnalysisReport(Array.Empty<IAnalysisIssue>()), new(), true);
        result.IsSuccess.Should().BeTrue();
        result.OutputSql.Should().Be(sql);
    }

    [Theory]
    [InlineData("SELECT 1 PLAN PER VALUE(ObjectID=0, QueryVariantID=1, optional_predicate(@p IS NULL))")]
    [InlineData("SELECT 1 PLAN PER VALUE(ObjectID=0, QueryVariantID=oops, optional_predicate(@p IS NULL))")]
    [InlineData("SELECT 1 PLAN PER VALUE(")]
    public void Run_InternalHintNeverBecomesAnExecutableProposal(string sql)
    {
        var result = Engine().Run(sql, new AnalysisReport(Array.Empty<IAnalysisIssue>()), new(), false);
        result.IsSuccess.Should().BeFalse();
        result.OutputSql.Should().Be(sql);
        result.Errors.Should().Contain(e => e.Contains("SYSTEM_GENERATED_PLAN_HINT"));
        result.Context.Changed.Should().BeFalse();
        result.Context.RefactorChanges.Should().BeEmpty();
        result.Review.Should().BeNull();
    }

    [Theory]
    [InlineData("ObjectID=0, QueryVariantID=2147483648")]
    [InlineData("ObjectID=0, QueryVariantID=0")]
    [InlineData("ObjectID=0, QueryVariantID=1, QueryVariantID=2")]
    [InlineData("QueryVariantID=1")]
    public void Read_InvalidOrRepeatedIdentityIsUnconfirmed(string body) =>
        SystemGeneratedPlanHint.Read("SELECT 1 PLAN PER VALUE(" + body + ")")!.HasInvalidIdentity.Should().BeTrue();

    [Fact]
    public void Read_ConflictingRepeatedHintsRemainUnconfirmed() =>
        SystemGeneratedPlanHint.Read("SELECT 1 PLAN PER VALUE(ObjectID=0,QueryVariantID=1) PLAN PER VALUE(ObjectID=0,QueryVariantID=2)")!
            .HasInvalidIdentity.Should().BeTrue();

    private static SqlRefactoringEngine Engine() => new(Array.Empty<ISqlRefactorRule>(),
        new DefaultRuleFilter(), NullLogger<SqlRefactoringEngine>.Instance);
}
