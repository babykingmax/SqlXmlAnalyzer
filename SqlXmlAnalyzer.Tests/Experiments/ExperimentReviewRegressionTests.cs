using System.Collections.Immutable;
using System.Data;
using System.Globalization;
using System.IO;
using System.Text.Json;
using FluentAssertions;
using SqlXmlAnalyzer.Application.Experiments;
using SqlXmlAnalyzer.ViewModels;

namespace SqlXmlAnalyzer.Tests.Experiments;

public class ExperimentReviewRegressionTests
{
    [Theory]
    [InlineData("1e-29", 4, 2)]
    [InlineData("-1e-29", 28, 28)]
    [InlineData("1.00000000000000000000000000001", 4, 2)]
    [InlineData("99.99999999999999999999999999999", 4, 2)]
    [InlineData("1e2147483647", 28, 0)]
    [InlineData("1e-2147483648", 28, 28)]
    [InlineData("1e99999999999999999999999999", 28, 2)]
    public void Decimal_RejectsValuesBeforeTheyCanBeRounded(string json, byte precision, byte scale)
    {
        using var document = JsonDocument.Parse(json);
        FluentActions.Invoking(() => ExperimentSqlPolicy.ToSqlParameter(new("@p", SqlDbType.Decimal, document.RootElement, Precision: precision, Scale: scale)))
            .Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData("125e-2", 4, 2, "1.25")]
    [InlineData("-1.250000000000000000000000000000", 4, 2, "-1.25")]
    [InlineData("0e-1000", 4, 2, "0")]
    [InlineData("1e-28", 28, 28, "0.0000000000000000000000000001")]
    [InlineData("9999999999999999999999999999", 28, 0, "9999999999999999999999999999")]
    [InlineData("1000000000000000000000000000e-27", 4, 2, "1")]
    public void Decimal_PreservesExactlyRepresentableValues(string json, byte precision, byte scale, string expected)
    {
        using var document = JsonDocument.Parse(json);
        ExperimentSqlPolicy.ToSqlParameter(new("@p", SqlDbType.Decimal, document.RootElement, Precision: precision, Scale: scale))
            .Value.Should().Be(decimal.Parse(expected, CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("Table 'logical reads 999'. Scan count 1, logical reads 2, physical reads 0.")]
    [InlineData("Table 'a'. Scan count 1, logical reads 999, b'. Scan count 1, logical reads 2, physical reads 0.")]
    [InlineData("Table 'a\nSQL Server Execution Times: CPU time = 999 ms, elapsed time = 999 ms.\nb'. Scan count 1, logical reads 2, physical reads 0.")]
    [InlineData("表“逻辑读取次数 999”。扫描计数 1，逻辑读取次数 2，物理读取次数 0。")]
    [InlineData("表 '逻辑读取 999'。扫描计数 1，逻辑读取 2，物理读取 0。")]
    public void Messages_KeepIdentifiersOutsideMetricParsing(string message)
    {
        var metrics = ExperimentMessageParser.Parse(["SQL Server Execution Times: CPU time = 3 ms, elapsed time = 4 ms.", message], 5);
        metrics.LogicalReads.Should().Be(2); metrics.CpuMs.Should().Be(3); metrics.ServerElapsedMs.Should().Be(4);
    }

    [Fact]
    public void Messages_UnknownTableFormatDoesNotPublishPartialTotals()
    {
        ExperimentMessageParser.Parse(["Table 'a'. Scan count 1, logical reads 2, physical reads 0.", "Table 'b'. unrecognized"], 5)
            .LogicalReads.Should().BeNull();
    }

    [Theory]
    [InlineData("Language", null)]
    [InlineData("Language", " ")]
    [InlineData("DateFormat", null)]
    [InlineData("DateFormat", "unknown")]
    [InlineData("DateFirst", "0")]
    [InlineData("DateFirst", "8")]
    [InlineData("SchemaFingerprint", "XXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXX")]
    public async Task Archive_RejectsIncompleteEnvironmentAndComparisonExplainsIt(string field, string? value)
    {
        var report = await ExperimentRunnerTests.Complete();
        ExperimentEnvironment Change(ExperimentEnvironment e) => field switch
        {
            "Language" => e with { Language = value! },
            "DateFormat" => e with { DateFormat = value! },
            "DateFirst" => e with { DateFirst = int.Parse(value!, CultureInfo.InvariantCulture) },
            _ => e with { SchemaFingerprint = value! }
        };
        report = report with { Samples = report.Samples.Select(s => s with { Before = Change(s.Before!), After = Change(s.After!) }).ToImmutableArray() };
        FluentActions.Invoking(() => ExperimentArchive.Validate(report)).Should().Throw<InvalidDataException>();
        ExperimentStatistics.Compare(report).Single().Reasons.Should().Contain(r => r.Contains("缺失"));
    }

    [Fact]
    public async Task ViewModel_ImportedDefinitionIsVisibleAndDoesNotAuthorizeReplay()
    {
        var definition = ExperimentPolicyTests.Definition with
        {
            A = new("A", "SELECT @p;"), B = new("B", "SELECT @p+0;"),
            Parameters = [new("中文参数组", [new("@p", SqlDbType.Decimal, JsonSerializer.SerializeToElement(1.25m), Precision: 4, Scale: 2)])]
        };
        var report = await new PerformanceExperimentRunner(new ExperimentRunnerTests.FakeSession()).RunAsync(new(), definition);
        string directory = Path.Combine(Path.GetTempPath(), "ExperimentReview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "report.sqlexperiment");
            await ExperimentArchive.SaveAsync(path, report);
            var model = new ExperimentViewModel { SqlA = "SELECT 987;" };
            var notifications = new List<string?>(); model.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
            await model.ImportAsync(path);
            var displayed = JsonSerializer.Deserialize<ExperimentDefinition>(model.ArchivedDefinition,
                new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
            displayed.Should().BeEquivalentTo(report.Definition, options => options
                .Using<JsonElement>(context => context.Subject.GetRawText().Should().Be(context.Expectation.GetRawText()))
                .WhenTypeIs<JsonElement>());
            model.ArchivedDefinition.Should().Contain("SELECT @p+0;").And.Contain("中文参数组");
            model.SqlA.Should().Be("SELECT 987;"); model.TestTargetConfirmed.Should().BeFalse(); model.CandidatesReviewed.Should().BeFalse();
            notifications.Should().Contain(nameof(model.ArchivedDefinition));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("success", ExperimentSampleStatus.Completed)]
    [InlineData("dispose", ExperimentSampleStatus.Failed)]
    [InlineData("reset", ExperimentSampleStatus.Failed)]
    [InlineData("cancel-before-reset", ExperimentSampleStatus.Canceled)]
    [InlineData("cancel-during-reset", ExperimentSampleStatus.Canceled)]
    [InlineData("timeout-reset", ExperimentSampleStatus.Timeout)]
    [InlineData("observer", ExperimentSampleStatus.CleanupUncertain)]
    [InlineData("observer-after-reset", ExperimentSampleStatus.CleanupUncertain)]
    public async Task Completion_RetainsEvidenceWhenCleanupFails(string failure, ExperimentSampleStatus status)
    {
        using var cancellation = new CancellationTokenSource();
        var source = new ExperimentSample(new(0, 0, "A", 0, ExperimentMode.Measurement), ExperimentSampleStatus.Completed,
            DateTimeOffset.UtcNow.AddSeconds(-1), Rows: 42, Bytes: 1024, FullyConsumed: true,
            Metrics: new(100, 2, 3, 0, 0, 4), Messages: ["raw evidence"], ActualPlan: "captured plan");
        bool released = false; int observations = 0, resets = 0;
        var result = await ExperimentSampleCompletion.CompleteAsync(() => source,
            () => failure == "dispose" ? Task.FromException(new IOException("dispose failed")) : Task.CompletedTask,
            () => released = true,
            () =>
            {
                observations++;
                if (failure == "cancel-before-reset") cancellation.Cancel();
                if (failure == "observer" || failure == "observer-after-reset" && observations == 2) throw new IOException("observer failed");
                return Task.FromResult(true);
            },
            token =>
            {
                resets++;
                if (failure == "success") return Task.CompletedTask;
                if (failure == "cancel-during-reset") { cancellation.Cancel(); token.ThrowIfCancellationRequested(); }
                if (failure == "timeout-reset") throw new TimeoutException();
                throw new IOException("reset failed");
            }, cancellation.Token);
        released.Should().BeTrue(); result.Status.Should().Be(status);
        if (failure == "success") result.ErrorCode.Should().BeNull(); else result.ErrorCode.Should().NotBeNull();
        result.Rows.Should().Be(source.Rows); result.Bytes.Should().Be(source.Bytes); result.StartedUtc.Should().Be(source.StartedUtc);
        result.FullyConsumed.Should().BeTrue(); result.Metrics.Should().Be(source.Metrics); result.Messages.Should().Equal(source.Messages); result.ActualPlan.Should().Be(source.ActualPlan);
        result.CleanupConfirmed.Should().Be(status != ExperimentSampleStatus.CleanupUncertain);
        if (failure is "dispose" or "observer" or "cancel-before-reset") resets.Should().Be(0);
        if (resets != 0) observations.Should().Be(failure == "success" ? 1 : 2);
    }
}
