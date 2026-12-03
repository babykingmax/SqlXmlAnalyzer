using FluentAssertions;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Tests.Diagnostics;

public sealed class LateAnalysisFailureTests
{
    [Theory]
    [InlineData(AnalysisOperationState.Analyzing)]
    [InlineData(AnalysisOperationState.Ready)]
    [InlineData(AnalysisOperationState.Cancelled)]
    public async Task Fail_AfterReplacementKeepsOriginalAsyncIdentityAndNewSessionState(AnalysisOperationState newState)
    {
        using var parent = LogContext.BeginOperation("Caller");
        var parentIdentity = LogContext.Current;
        var reporter = new IdentityReporter();
        using var coordinator = new AnalysisSessionCoordinator(reporter);
        var old = coordinator.Begin();
        var failNow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task CompleteOldOperationAsync()
        {
            using var operation = LogContext.Push(operationId: old.OperationId, module: "OriginalAnalysis");
            await failNow.Task;
            coordinator.Fail(old.RequestId, new InvalidOperationException("late analysis failure"));
            LogContext.Current.OperationId.Should().Be(old.OperationId);
            LogContext.Current.Module.Should().Be("OriginalAnalysis");
        }

        Task pending = CompleteOldOperationAsync();
        var current = coordinator.Begin();
        if (newState == AnalysisOperationState.Cancelled) coordinator.Cancel(current.RequestId);
        else coordinator.Report(current.RequestId, newState);
        var progressBeforeFailure = coordinator.Progress;

        failNow.SetResult();
        await pending.WaitAsync(TimeSpan.FromSeconds(5));

        reporter.Identity.Should().NotBeNull();
        reporter.Identity!.OperationId.Should().Be(old.OperationId);
        reporter.Identity.Module.Should().Be("Analysis");
        coordinator.Progress.Should().BeSameAs(progressBeforeFailure);
        coordinator.Progress.OperationId.Should().Be(current.OperationId);
        LogContext.Current.Should().Be(parentIdentity);
    }

    [Fact]
    public void Fail_CurrentSessionUsesItsIdentityAndRestoresUnrelatedCallerContext()
    {
        using var parent = LogContext.BeginOperation("Caller");
        var before = LogContext.Current;
        var reporter = new IdentityReporter();
        using var coordinator = new AnalysisSessionCoordinator(reporter);
        var session = coordinator.Begin();

        coordinator.Fail(session.RequestId, new InvalidOperationException("current analysis failure"));

        reporter.Identity!.OperationId.Should().Be(session.OperationId);
        coordinator.Progress.State.Should().Be(AnalysisOperationState.Failed);
        coordinator.Progress.OperationId.Should().Be(session.OperationId);
        LogContext.Current.Should().Be(before);
    }

    [Fact]
    public void Fail_StaleRequestWithoutAmbientIdentityDoesNotInventAnOperation()
    {
        LogContext.Current.OperationId.Should().BeNull();
        var reporter = new IdentityReporter();
        using var coordinator = new AnalysisSessionCoordinator(reporter);
        var old = coordinator.Begin();
        var current = coordinator.Begin();

        coordinator.Fail(old.RequestId, new InvalidOperationException("unscoped late failure"));

        reporter.Identity.Should().NotBeNull();
        reporter.Identity!.OperationId.Should().BeNull();
        coordinator.Progress.OperationId.Should().Be(current.OperationId);
        coordinator.Progress.State.Should().Be(AnalysisOperationState.Loading);
        LogContext.Current.OperationId.Should().BeNull();
    }

    private sealed class IdentityReporter : IUnexpectedErrorReporter
    {
        public LogIdentity? Identity { get; private set; }

        public UnexpectedErrorReport Report(Exception exception, string operation)
        {
            Identity = LogContext.Current;
            return new(null, null, "synthetic capture") { OperationId = Identity.OperationId };
        }
    }
}
