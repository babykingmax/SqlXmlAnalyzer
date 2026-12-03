using System.IO;
using System.Text.Json;
using FluentAssertions;
using SqlXmlAnalyzer.Application.Experiments;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.ViewModels;
using SqlXmlAnalyzer.Views;

namespace SqlXmlAnalyzer.Tests.Experiments;

public sealed class ExperimentFileOperationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ExperimentFileOperations-" + Guid.NewGuid().ToString("N"));
    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_CancelPassesTokenAndDoesNotPublishLateResults(bool cooperative)
    {
        var original = await ExperimentRunnerTests.Complete();
        var replacement = original with { ExperimentId = Guid.NewGuid() };
        var entered = Gate(); var release = Gate(); CancellationToken observed = default;
        var files = new ExperimentFileOperations
        {
            Load = async (path, token) =>
            {
                if (path == "original") return original;
                observed = token; entered.SetResult();
                if (cooperative) await release.Task.WaitAsync(token); else await release.Task;
                return replacement;
            }
        };
        var model = new ExperimentViewModel(null, null, files);
        await model.ImportAsync("original");
        var selected = model.SelectedSample;
        var pending = model.ImportAsync("slow"); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.IsBusy.Should().BeTrue(); observed.CanBeCanceled.Should().BeTrue();
        await model.ImportAsync("ignored-while-busy");
        model.Cancel(); observed.IsCancellationRequested.Should().BeTrue();
        release.SetResult(); await pending.WaitAsync(TimeSpan.FromSeconds(5));
        model.Report.Should().BeSameAs(original); model.SelectedSample.Should().BeSameAs(selected);
        model.Status.Should().Contain("已取消"); model.IsBusy.Should().BeFalse();
        await model.ImportAsync("original"); model.Status.Should().NotContain("已取消");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_CancelFlowsToArchiveAndSummaryAndDoesNotPublish(bool summary)
    {
        Directory.CreateDirectory(_root);
        var report = await ExperimentRunnerTests.Complete();
        var entered = Gate(); CancellationToken observed = default;
        async Task BeforeSave(CancellationToken token)
        { observed = token; entered.SetResult(); await Task.Delay(Timeout.Infinite, token); }
        var files = new ExperimentFileOperations
        {
            Load = (_, _) => Task.FromResult(report),
            Save = async (path, value, token) => { await BeforeSave(token); await ExperimentArchive.SaveAsync(path, value, token); },
            SaveSummary = async (path, value, preview, token) => { await BeforeSave(token); await ExperimentArchive.SaveReviewedSummaryAsync(path, value, preview, token); }
        };
        var model = new ExperimentViewModel(null, null, files);
        await model.ImportAsync("synthetic");
        var pending = model.SaveAsync(Path.Combine(_root, "result"), summary ? ExperimentArchive.CreateSharePreview(report) : null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); model.Cancel();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        observed.IsCancellationRequested.Should().BeTrue(); model.IsBusy.Should().BeFalse();
        model.Status.Should().Contain("已取消"); model.Report.Should().BeSameAs(report);
        Directory.GetFiles(_root).Should().BeEmpty();
    }

    [Fact]
    public async Task Save_CancelAfterAtomicCommitDoesNotMisreportPublishedFile()
    {
        Directory.CreateDirectory(_root);
        var report = await ExperimentRunnerTests.Complete();
        var committed = Gate(); var returnFromSave = Gate();
        var files = new ExperimentFileOperations
        {
            Load = (_, _) => Task.FromResult(report),
            Save = async (path, value, token) =>
            {
                await ExperimentArchive.SaveAsync(path, value, token);
                committed.SetResult(); await returnFromSave.Task;
            }
        };
        var model = new ExperimentViewModel(null, null, files); await model.ImportAsync("synthetic");
        string path = Path.Combine(_root, "result.sqlexperiment");
        var pending = model.SaveAsync(path); await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.Cancel(); returnFromSave.SetResult(); await pending;
        model.Status.Should().Contain("保存成功"); (await ExperimentArchive.LoadAsync(path)).ExperimentId.Should().Be(report.ExperimentId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IndexImport_CancelKeepsPreviousEvidenceEvenIfReaderReturnsLate(bool before)
    {
        var capture = await new SqlXmlAnalyzer.Application.Collection.SqlServerEvidenceCollector(new Collection.EvidenceCollectorTests.FakeSession())
            .CollectAsync(Collection.EvidenceCollectorTests.Connection, Collection.EvidenceCollectorTests.Request, default);
        var entered = Gate(); var release = Gate(); CancellationToken observed = default;
        var files = new ExperimentFileOperations
        {
            LoadIndex = async (path, token) =>
            {
                if (path == "original") return capture;
                observed = token; entered.SetResult(); await release.Task;
                return capture with { StartedUtc = capture.StartedUtc.AddDays(1) };
            }
        };
        var model = new ExperimentViewModel(null, null, files);
        await model.ImportIndexEvidenceAsync("original", before);
        string original = model.IndexEvidenceDescription;
        var pending = model.ImportIndexEvidenceAsync("slow", before); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.Cancel(); release.SetResult(); await pending;
        observed.IsCancellationRequested.Should().BeTrue(); model.IndexEvidenceDescription.Should().Be(original);
        model.IsBusy.Should().BeFalse(); model.Status.Should().Contain("已取消");
    }

    [Fact]
    public void Window_CloseCancelsPendingImportThenAllowsClose() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var entered = Gate();
        var files = new ExperimentFileOperations
        {
            Load = async (_, token) => { entered.SetResult(); await Task.Delay(Timeout.Infinite, token); throw new Exception("unreachable"); }
        };
        var model = new ExperimentViewModel(null, null, files);
        var window = new ExperimentWindow(model, _ => Task.CompletedTask)
        { Left = -20000, Top = 0, ShowInTaskbar = false, WindowStartupLocation = System.Windows.WindowStartupLocation.Manual };
        bool closed = false; window.Closed += (_, _) => closed = true;
        try
        {
            window.Show(); var pending = model.ImportAsync("slow"); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            window.Close(); closed.Should().BeFalse();
            await pending.WaitAsync(TimeSpan.FromSeconds(5)); model.IsBusy.Should().BeFalse();
            window.Close(); closed.Should().BeTrue();
        }
        finally { if (!closed) { model.Cancel(); window.Close(); } }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileFailure_PreservesReportAndUsesSharedDumpAndBuildModeLogging(bool expected)
    {
        Directory.CreateDirectory(_root);
        var original = await ExperimentRunnerTests.Complete();
        Exception failure = expected ? new IOException("synthetic storage failure") : new InvalidOperationException("synthetic archive reader failure");
        var reporter = new UnexpectedErrorReporter(new WindowsMiniDumpWriter(), Path.Combine(_root, "incidents"));
        var model = new ExperimentViewModel(null, null, new ExperimentFileOperations
        { Load = (path, _) => path == "original" ? Task.FromResult(original) : Task.FromException<ExperimentReport>(failure) }, reporter);
        string log = Path.Combine(_root, "test.log");
        Logger.Shutdown(); Logger.Initialize(customLogFilePath: log);
        await model.ImportAsync("original"); await model.ImportAsync("broken");
        model.Report.Should().BeSameAs(original); model.IsBusy.Should().BeFalse();
        if (expected) Directory.Exists(Path.Combine(_root, "incidents")).Should().BeFalse();
        else
        {
            var captured = reporter.Report(failure, "Experiment.Import");
            captured.DumpCreated.Should().BeTrue(captured.Failure);
            MinidumpValidator.Validate(captured.DumpPath!);
            var fatal = ExceptionPolicy.Fatal(failure, "Experiment.TestFatalBoundary", reporter);
            fatal.IncidentId.Should().Be(captured.IncidentId);
            using var metadata = JsonDocument.Parse(File.ReadAllText(fatal.MetadataPath!));
            metadata.RootElement.GetProperty("Terminating").GetBoolean().Should().BeTrue();
        }
        Logger.Shutdown(); string text = File.ReadAllText(log);
        text.Should().Contain("[ERROR]").And.NotContain("test-server").And.NotContain(original.Definition.A.Sql);
        if (expected) text.Should().NotContain("[CRITICAL]"); else text.Should().Contain("[CRITICAL]");
#if DEBUG
        text.Should().Contain("[DEBUG]").And.Contain("EXPERIMENT_FILE_START");
#else
        text.Should().NotContain("[DEBUG]").And.NotContain("[WARN]").And.NotContain("[INFO]");
#endif
    }

    [Fact]
    public async Task Archive_PreCanceledReadAndSaveDoNotTouchPaths()
    {
        var report = await ExperimentRunnerTests.Complete();
        var token = new CancellationToken(true);
        await FluentActions.Awaiting(() => ExperimentArchive.LoadAsync(Path.Combine(_root, "missing"), token)).Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => ExperimentArchive.SaveAsync(Path.Combine(_root, "missing"), report, token)).Should().ThrowAsync<OperationCanceledException>();
        Directory.Exists(_root).Should().BeFalse();
    }

    public void Dispose()
    {
        Logger.Shutdown();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
