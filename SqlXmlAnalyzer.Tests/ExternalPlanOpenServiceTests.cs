using System.IO;
using System.Xml.Linq;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class ExternalPlanOpenServiceTests
{
    private static XDocument Plan(string name) => SafeXmlHelper.ParseSafe($"<ShowPlanXML xmlns='http://schemas.microsoft.com/sqlserver/2004/07/showplan' Name='{name}'/>");
    private static TaskCompletionSource<XDocument> Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Fact]
    public async Task Open_OlderParseCannotReplaceNewerPlan()
    {
        using var sessions = new AnalysisSessionCoordinator();
        var gate = Gate();
        CancellationToken oldToken = default;
        var service = new ExternalPlanOpenService(sessions, (xml, token) =>
        {
            if (xml == "old") { oldToken = token; return gate.Task; }
            return Task.FromResult(Plan(xml));
        });
        var published = new List<string>();
        Task Publish(XDocument doc, string name, long id, CancellationToken token)
        {
            token.IsCancellationRequested.Should().BeFalse();
            sessions.IsCurrent(id).Should().BeTrue();
            doc.Root!.Attribute("Name")!.Value.Should().Be(name);
            published.Add(name); sessions.Report(id, AnalysisOperationState.Ready);
            return Task.CompletedTask;
        }
        var old = service.OpenAsync("old", "old", Publish);
        sessions.Progress.State.Should().Be(AnalysisOperationState.Parsing);
        await service.OpenAsync("new", "new", Publish);
        var current = sessions.Progress;
        gate.SetResult(Plan("old")); await old;
        oldToken.IsCancellationRequested.Should().BeTrue();
        published.Should().Equal("new");
        sessions.Progress.Should().BeSameAs(current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_NewFileOrCancelSupersedesAnUncooperativeParser(bool cancel)
    {
        using var sessions = new AnalysisSessionCoordinator();
        var gate = Gate();
        var service = new ExternalPlanOpenService(sessions, (_, _) => gate.Task);
        int published = 0;
        var pending = service.OpenAsync("old", "old", (_, _, _, _) => { published++; return Task.CompletedTask; });
        if (cancel) sessions.CancelCurrent(); else sessions.Begin(AnalysisDocumentKind.DeadlockXml);
        var current = sessions.Progress;
        gate.SetResult(Plan("old")); await pending;
        published.Should().Be(0); sessions.Progress.Should().BeSameAs(current);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Open_FailureUsesSharedDiagnosticsWithoutChangingReplacement(bool stale)
    {
        var reporter = new Reporter();
        using var sessions = new AnalysisSessionCoordinator(reporter);
        var gate = Gate();
        var service = new ExternalPlanOpenService(sessions, (_, _) => gate.Task);
        var pending = service.OpenAsync("old", "old", (_, _, _, _) => throw new Exception("must not publish"));
        var oldId = sessions.Current!.OperationId;
        if (stale) sessions.Begin();
        var current = sessions.Progress;
        gate.SetException(new InvalidOperationException("synthetic parse failure")); await pending;
        reporter.Calls.Should().Be(1); reporter.Identity!.OperationId.Should().Be(oldId);
        if (stale) sessions.Progress.Should().BeSameAs(current);
        else sessions.Progress.State.Should().Be(AnalysisOperationState.Failed);
    }

    [Fact]
    public async Task Open_InvalidXmlIsExpectedAndDoesNotRequestDump()
    {
        var reporter = new Reporter();
        using var sessions = new AnalysisSessionCoordinator(reporter);
        var service = new ExternalPlanOpenService(sessions);
        await service.OpenAsync("<invalid", "invalid", (_, _, _, _) => throw new Exception("must not publish"));
        sessions.Progress.State.Should().Be(AnalysisOperationState.Failed);
        reporter.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    public async Task Comparison_LatestRequestWinsPerSlotWithoutStartingAnalysis(string slot)
    {
        using var sessions = new AnalysisSessionCoordinator();
        var gate = Gate();
        var service = new ExternalPlanOpenService(sessions, (xml, _) => xml == "old" ? gate.Task : Task.FromResult(Plan(xml)));
        var published = new List<string>();
        void Publish(XDocument doc) => published.Add(doc.Root!.Attribute("Name")!.Value);
        var old = service.SetComparisonAsync("old", slot, Publish, () => true, _ => throw new Exception());
        await service.SetComparisonAsync("other-slot", slot == "A" ? "B" : "A", Publish, () => true, _ => throw new Exception());
        await service.SetComparisonAsync("new", slot, Publish, () => true, _ => throw new Exception());
        gate.SetResult(Plan("old")); await old;
        published.Should().Equal("other-slot", "new");
        sessions.Current.Should().BeNull();
    }

    [Fact]
    public async Task Comparison_ExternalSlotChangeAndLateFailureCannotOverwriteNewState()
    {
        var reporter = new Reporter();
        using var sessions = new AnalysisSessionCoordinator(reporter);
        var gate = Gate(); bool unchanged = true;
        var service = new ExternalPlanOpenService(sessions, (_, _) => gate.Task, reporter);
        int publications = 0;
        var pending = service.SetComparisonAsync("old", "A", _ => publications++, () => unchanged, _ => publications++);
        unchanged = false;
        gate.SetException(new InvalidOperationException("synthetic late failure")); await pending;
        publications.Should().Be(0); reporter.Calls.Should().Be(1);
    }

    private sealed class Reporter : IUnexpectedErrorReporter
    {
        public int Calls;
        public LogIdentity? Identity;
        public UnexpectedErrorReport Report(Exception exception, string operation)
        { Calls++; Identity = LogContext.Current; return new(null, null, "synthetic capture"); }
    }
}
