using System.IO;
using System.Text.Json;
using FluentAssertions;
using SqlXmlAnalyzer.Application.Experiments;
using SqlXmlAnalyzer.ViewModels;

namespace SqlXmlAnalyzer.Tests.Experiments;

public class ExperimentArchiveTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ExperimentTests-" + Guid.NewGuid().ToString("N"));
    public ExperimentArchiveTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, true);
    [Fact] public async Task Archive_RoundTripsWithIndependentFormatAndPreservesSamples()
    {
        var report = await ExperimentRunnerTests.Complete(); var path = Path.Combine(_directory, "report.sqlexperiment");
        await ExperimentArchive.SaveAsync(path, report); var loaded = await ExperimentArchive.LoadAsync(path);
        loaded.Should().BeEquivalentTo(report);
        (await File.ReadAllTextAsync(path)).Should().Contain("ExperimentArchive/1").And.NotContain("Password").And.NotContain("ConnectionString");
    }
    [Fact] public async Task Archive_RejectsCorruptionAndPreservesExistingFile()
    {
        var report = await ExperimentRunnerTests.Complete(); var path = Path.Combine(_directory, "report.sqlexperiment");
        await ExperimentArchive.SaveAsync(path, report);
        await FluentActions.Awaiting(() => ExperimentArchive.SaveAsync(path, report)).Should().ThrowAsync<IOException>();
        Directory.GetFiles(_directory).Should().ContainSingle();
        await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("test-server", "prod-server"));
        await FluentActions.Awaiting(() => ExperimentArchive.LoadAsync(path)).Should().ThrowAsync<InvalidDataException>();
    }
    [Fact] public async Task Archive_CanceledSaveDoesNotPublishOrLeaveTemporaryFile()
    {
        var report = await ExperimentRunnerTests.Complete(); using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await FluentActions.Awaiting(() => ExperimentArchive.SaveAsync(Path.Combine(_directory, "canceled"), report, cancellation.Token)).Should().ThrowAsync<OperationCanceledException>();
        Directory.GetFiles(_directory).Should().BeEmpty();
    }
    [Fact] public async Task Archive_RejectsIdentityScheduleAndSuccessForgery()
    {
        var report = await ExperimentRunnerTests.Complete();
        foreach (var bad in new[] { report with { AHash = "bad" }, report with { Samples = report.Samples.RemoveAt(0) },
            report with { Samples = report.Samples.SetItem(0, report.Samples[0] with { FullyConsumed = false }) },
            report with { Samples = report.Samples.SetItem(0, report.Samples[0] with { Metrics = new(-1, null, null, null, null, null) }) } })
            FluentActions.Invoking(() => ExperimentArchive.Validate(bad)).Should().Throw<InvalidDataException>();
    }
    [Theory]
    [InlineData("<other/>")]
    [InlineData("<!DOCTYPE x [<!ENTITY e SYSTEM 'file:///secret'>]><x>&e;</x>")]
    public void Archive_ValidatesXmlSafely(string plan) => FluentActions.Invoking(() => ExperimentArchive.ValidatePlan(plan)).Should().Throw<Exception>();
    [Fact] public async Task Share_AllowlistExcludesSensitiveContentAndRequiresExactReviewedPreview()
    {
        var report = await ExperimentRunnerTests.Complete(); var preview = ExperimentArchive.CreateSharePreview(report);
        preview.Should().NotContain("test-server").And.NotContain("SxaExperiment_Test").And.NotContain("SELECT").And.NotContain("sxa_experiment_reader").And.NotContain("isolated immutable fixture");
        using var json = JsonDocument.Parse(preview); json.RootElement.GetProperty("Excluded").GetArrayLength().Should().Be(8);
        await FluentActions.Awaiting(() => ExperimentArchive.SaveReviewedSummaryAsync(Path.Combine(_directory, "share.json"), report, preview + " ")).Should().ThrowAsync<InvalidDataException>();
        await ExperimentArchive.SaveReviewedSummaryAsync(Path.Combine(_directory, "share.json"), report, preview);
    }
    [Fact] public async Task ViewModel_ImportFailurePreservesPreviousReportAndProbeClearsConsent()
    {
        var report = await ExperimentRunnerTests.Complete(); var path = Path.Combine(_directory, "report.sqlexperiment"); await ExperimentArchive.SaveAsync(path, report);
        var model = new ExperimentViewModel(new ExperimentRunnerTests.FakeSession());
        await model.ImportAsync(path); var original = model.Report;
        await model.ImportAsync(Path.Combine(_directory, "absent")); model.Report.Should().BeSameAs(original); model.IsBusy.Should().BeFalse();
        model.TestTargetConfirmed = true; await model.ProbeAsync(""); model.TestTargetConfirmed.Should().BeFalse(); model.TargetDescription.Should().Contain("SxaExperiment_Test");
    }
    [Fact] public async Task ViewModel_ExecutionRequiresProbeAndExplicitConfirmations()
    {
        var fake = new ExperimentRunnerTests.FakeSession(); var model = new ExperimentViewModel(fake);
        await model.RunAsync(""); fake.Calls.Should().Be(0); model.Report.Should().BeNull();
        await model.ProbeAsync(""); await model.RunAsync(""); fake.Calls.Should().Be(0); model.Report.Should().BeNull();
        model.TestTargetConfirmed = model.CandidatesReviewed = true; model.CaptureActualPlans = false; model.DataStateDeclaration = ExperimentPolicyTests.Definition.DataStateDeclaration;
        await model.RunAsync(""); model.Report!.State.Should().Be(ExperimentState.Completed); model.IsBusy.Should().BeFalse();
    }
}
