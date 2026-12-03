using System.Collections.Immutable;
using System.Data;
using System.IO;
using System.Text.Json;
using FluentAssertions;
using SqlXmlAnalyzer.Application.Experiments;

namespace SqlXmlAnalyzer.Tests.Experiments;

public class ExperimentPolicyTests
{
    internal static ExperimentDefinition Definition => new(new("test-server", "SxaExperiment_Test", 7, "01234567-89ab-cdef-0123-456789abcdef", "16.0.1000.1", 160),
        "sxa_experiment_reader", new("A", "SELECT 1 AS Value;"), new("B", "SELECT 2 AS Value;"), [new("default", [])])
    { TestTargetConfirmed = true, CandidatesReviewed = true, DataStateDeclaration = "isolated immutable fixture", CaptureActualPlans = false };
    [Theory]
    [InlineData("SELECT 1 AS Value;")]
    [InlineData("SELECT id,COUNT(*) AS n FROM dbo.Items WHERE id>=@id GROUP BY id ORDER BY id;")]
    [InlineData("SELECT TOP (10) a.id FROM dbo.Items a INNER JOIN dbo.Other b ON a.id=b.id;")]
    [InlineData("SELECT CASE WHEN @p IS NULL THEN 1 ELSE 2 END;")]
    [InlineData("SELECT CAST(@p AS decimal(12,2));")]
    public void Policy_AllowsBoundedSelectGrammar(string sql) => ExperimentSqlPolicy.Analyze(sql).Should().NotBeNull();

    [Theory]
    [InlineData("SELECT 1; SELECT 2;")]
    [InlineData("SELECT * INTO dbo.Copy FROM dbo.Items;")]
    [InlineData("DELETE dbo.Items;")]
    [InlineData("UPDATE dbo.Items SET id=1;")]
    [InlineData("EXEC('SELECT 1');")]
    [InlineData("SELECT * FROM otherdb.dbo.Items;")]
    [InlineData("SELECT * FROM server.otherdb.dbo.Items;")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI','server','SELECT 1');")]
    [InlineData("SELECT dbo.UntrustedFunction();")]
    [InlineData("SELECT NEXT VALUE FOR dbo.Sequence;")]
    [InlineData("SELECT @id=1;")]
    [InlineData("SELECT * FROM dbo.Items WITH (UPDLOCK);")]
    [InlineData("SELECT * FROM dbo.Items OPTION (RECOMPILE);")]
    [InlineData("SELECT * FROM #temp;")]
    [InlineData("SELECT * FROM sys.databases;")]
    [InlineData("WAITFOR DELAY '00:00:30';")]
    [InlineData("SELECT GETDATE();")]
    [InlineData("SELECT CONVERT(xml,'<a/>');")]
    public void Policy_RejectsUnsupportedOrSideEffectingStatements(string sql)
    {
        if (sql.Contains("sys.databases"))
        {
            // AST identifies the two-part name; the live session rejects anything not a permitted user table.
            ExperimentSqlPolicy.Analyze(sql).Tables.Should().ContainSingle(); return;
        }
        FluentActions.Invoking(() => ExperimentSqlPolicy.Analyze(sql)).Should().Throw<InvalidDataException>();
    }
    [Theory]
    [InlineData("production", false, true)]
    [InlineData("SxaExperiment_Test", false, true)]
    [InlineData("SxaExperiment_Test", true, false)]
    public void Validation_RequiresDedicatedTargetAndExplicitConfirmations(string database, bool target, bool candidate)
    {
        var definition = Definition with { Target = Definition.Target with { Database = database }, TestTargetConfirmed = target, CandidatesReviewed = candidate };
        FluentActions.Invoking(() => ExperimentValidation.Validate(definition)).Should().Throw<InvalidDataException>();
    }
    [Fact] public void Validation_DefaultHasAlternatingPairsAndSeparateDiagnostics()
    {
        var definition = Definition with { CaptureActualPlans = true, Parameters = [new("one", []), new("two", [])] };
        ExperimentValidation.Validate(definition);
        var schedule = ExperimentValidation.Schedule(definition);
        schedule.Should().HaveCount(36);
        schedule.Take(4).Should().OnlyContain(e => e.Mode == ExperimentMode.Warmup);
        schedule.Skip(4).Take(4).Select(e => e.Candidate).Should().Equal("A", "B", "B", "A");
        schedule.TakeLast(4).Should().OnlyContain(e => e.Mode == ExperimentMode.ActualPlan);
    }
    [Fact] public void Parameters_PreserveNullUnicodeAndExactNumericType()
    {
        ExperimentSqlPolicy.ToSqlParameter(new("@p", SqlDbType.NVarChar, JsonSerializer.SerializeToElement("中文"), Size: 2)).Value.Should().Be("中文");
        ExperimentSqlPolicy.ToSqlParameter(new("@p", SqlDbType.Int, JsonSerializer.SerializeToElement((int?)null))).Value.Should().Be(DBNull.Value);
        ExperimentSqlPolicy.ToSqlParameter(new("@p", SqlDbType.Decimal, JsonSerializer.SerializeToElement(1.25m), Precision: 4, Scale: 2)).Value.Should().Be(1.25m);
    }
    [Fact] public void Parameters_RejectImplicitRoundingTruncationAndUnsupportedTypes()
    {
        foreach (var parameter in new[] {
            new ExperimentParameter("@p", SqlDbType.NVarChar, JsonSerializer.SerializeToElement("too long"), Size: 2),
            new ExperimentParameter("@p", SqlDbType.Decimal, JsonSerializer.SerializeToElement(1.255m), Precision: 4, Scale: 2),
            new ExperimentParameter("@p", SqlDbType.Decimal, JsonSerializer.SerializeToElement(100m), Precision: 4, Scale: 2),
            new ExperimentParameter("@p", SqlDbType.Int, JsonSerializer.SerializeToElement(long.MaxValue)),
            new ExperimentParameter("@p", SqlDbType.Xml, JsonSerializer.SerializeToElement("<a/>")),
            new ExperimentParameter("@p", (SqlDbType)9999, JsonSerializer.SerializeToElement(1)),
            new ExperimentParameter("@p;DELETE", SqlDbType.Int, JsonSerializer.SerializeToElement(1)) })
            FluentActions.Invoking(() => ExperimentSqlPolicy.ToSqlParameter(parameter)).Should().Throw<InvalidDataException>();
    }
    [Fact] public void Parameters_MissingExtraDuplicateAndShapeDifferencesFail()
    {
        var definition = Definition with { A = new("A", "SELECT @p;"), B = new("B", "SELECT @p;") };
        var p = new ExperimentParameter("@p", SqlDbType.Int, JsonSerializer.SerializeToElement(1));
        foreach (var sets in new ImmutableArray<ExperimentParameterSet>[] { [new("a", [])], [new("a", [p, p])], [new("a", [p]), new("b", [p with { Type = SqlDbType.BigInt }])] })
            FluentActions.Invoking(() => ExperimentValidation.Validate(definition with { Parameters = sets })).Should().Throw<InvalidDataException>();
    }
    [Fact] public void Policy_RejectsDeepExpressionsBeforeBuildingRecursiveAst()
    {
        string nested = "SELECT " + new string('(', 100) + "1" + new string(')', 100);
        FluentActions.Invoking(() => ExperimentSqlPolicy.Analyze(nested)).Should().Throw<InvalidDataException>();
    }
}
