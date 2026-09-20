using System.IO;
using FluentAssertions;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.ViewModels;

namespace SqlXmlAnalyzer.Tests.Collection;

public class EvidenceArchiveTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "EvidenceTests-" + Guid.NewGuid().ToString("N"));
    public EvidenceArchiveTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, true);
    private static async Task<EvidenceCapture> Capture() => await new SqlServerEvidenceCollector(new EvidenceCollectorTests.FakeSession())
        .CollectAsync(EvidenceCollectorTests.Connection, EvidenceCollectorTests.Request, default);

    [Fact] public async Task Archive_RoundTripPreservesProvenanceAndHasNoCredentials()
    {
        string path = Path.Combine(_directory, "capture.sqlevidence");
        var original = await Capture();
        await EvidenceArchive.SaveAsync(path, original);
        var loaded = await EvidenceArchive.LoadAsync(path);
        loaded.Should().BeEquivalentTo(original);
        (await File.ReadAllTextAsync(path)).Should().NotContain("Password").And.NotContain("ConnectionString");
    }
    [Fact] public async Task Archive_TamperedPayloadIsRejected()
    {
        string path = Path.Combine(_directory, "capture.sqlevidence");
        await EvidenceArchive.SaveAsync(path, await Capture());
        await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("actual-host", "other-host"));
        await FluentActions.Awaiting(() => EvidenceArchive.LoadAsync(path)).Should().ThrowAsync<InvalidDataException>();
    }
    [Fact] public async Task Archive_SaveDoesNotReplaceOriginalAndCleansTemporaryFile()
    {
        string path = Path.Combine(_directory, "capture.sqlevidence");
        await File.WriteAllTextAsync(path, "original");
        await FluentActions.Awaiting(async () => await EvidenceArchive.SaveAsync(path, await Capture())).Should().ThrowAsync<IOException>();
        (await File.ReadAllTextAsync(path)).Should().Be("original");
        Directory.GetFiles(_directory).Should().ContainSingle();
    }
    [Fact] public async Task Archive_RejectsDtdAndUnexpectedRoot()
    {
        var capture = await Capture();
        var bad = capture with { Plans = [new("a", 1, 1, "QueryStoreCompiledPlan", DateTimeOffset.UtcNow, "<!DOCTYPE x [<!ENTITY x SYSTEM 'file:///secret'>]><x>&x;</x>", null)] };
        FluentActions.Invoking(() => EvidenceArchive.Validate(bad)).Should().Throw<System.Xml.XmlException>();
        bad = bad with { Plans = [bad.Plans[0] with { Xml = "<wrong/>" }] };
        FluentActions.Invoking(() => EvidenceArchive.Validate(bad)).Should().Throw<InvalidDataException>();
    }
    [Fact] public async Task ViewModel_ReimportReplacesSnapshotAndClearsSelection()
    {
        var capture = (await Capture()) with { History = QueryHistoryAggregation.Aggregate([QueryHistoryAggregationTests.Row()]) };
        var model = new DatabaseEvidenceViewModel();
        model.Publish(capture); model.SelectedHistory = model.History[0]; model.Publish(capture);
        model.History.Should().ContainSingle(); model.History[0].Executions.Should().Be(2); model.SelectedHistory.Should().BeNull();
        model.Publish(capture with { History = [] }); model.History.Should().BeEmpty();
    }
    [Fact] public async Task ViewModel_FailedImportKeepsCurrentEvidence()
    {
        var model = new DatabaseEvidenceViewModel(); var capture = await Capture(); model.Publish(capture);
        await model.ImportAsync(Path.Combine(_directory, "missing"));
        model.Capture.Should().BeSameAs(capture); model.IsBusy.Should().BeFalse();
    }
    [Fact] public async Task Archive_OversizedStreamIsRejectedBeforeParsing()
    {
        string path = Path.Combine(_directory, "large.sqlevidence");
        using (var stream = File.Create(path)) stream.SetLength(EvidenceArchive.MaximumBytes + 1);
        await FluentActions.Awaiting(() => EvidenceArchive.LoadAsync(path)).Should().ThrowAsync<InvalidDataException>();
    }
    [Fact] public async Task Capture_PackageBudgetIncludesJsonOverheadAndMarksPartial()
    {
        var capture = (await Capture()) with
        {
            Request = EvidenceCollectorTests.Request with { MaxBytes = 16384 },
            Plans = [new("QS/1/1", 1, 1, "QueryStoreCompiledPlan", DateTimeOffset.UtcNow,
                "<ShowPlanXML xmlns='http://schemas.microsoft.com/sqlserver/2004/07/showplan'>" + new string(' ', 20000) + "</ShowPlanXML>", null)]
        };
        var limited = EvidenceArchive.FitBudget(capture);
        limited.Status.Should().Be(CaptureStatus.Partial);
        EvidenceArchive.Encode(limited).Length.Should().BeLessThanOrEqualTo(16384);
        limited.Notices.Should().Contain(n => n.Contains("BUDGET_EXCEEDED"));
    }
    [Fact] public async Task Archive_CanceledSaveDoesNotPublishOrLeaveTemporaryFile()
    {
        string path = Path.Combine(_directory, "canceled.sqlevidence");
        await FluentActions.Awaiting(async () => await EvidenceArchive.SaveAsync(path, await Capture(), new CancellationToken(true)))
            .Should().ThrowAsync<OperationCanceledException>();
        Directory.GetFiles(_directory).Should().BeEmpty();
    }
}
