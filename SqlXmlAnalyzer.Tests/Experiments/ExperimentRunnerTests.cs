using System.Collections.Immutable;
using System.IO;
using FluentAssertions;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.Application.Experiments;

namespace SqlXmlAnalyzer.Tests.Experiments;

public class ExperimentRunnerTests
{
    internal sealed class FakeSession : IExperimentSessionFactory, IExperimentSession
    {
        public int Calls, Observations, StopCalls;
        public bool Cleanup = true, ChangedTarget;
        public int FailAt = -1;
        public ExperimentSampleStatus Failure = ExperimentSampleStatus.Timeout;
        public Func<CancellationToken, Task>? Wait;
        public ExperimentEnvironment Environment = new(ExperimentPolicyTests.Definition.Target, 5496, "us_english", "mdy", 7, new string('A',64), ExperimentPolicyTests.Definition.DataStateDeclaration);
        public Task<ExperimentTarget> ProbeAsync(EvidenceConnection c, string u, CancellationToken t) => Task.FromResult(Environment.Target);
        public Task<IExperimentSession> OpenAsync(EvidenceConnection c, ExperimentDefinition d, CancellationToken t) => Task.FromResult<IExperimentSession>(this);
        public Task<ExperimentEnvironment> ObserveAsync(CancellationToken token)
        {
            Observations++;
            return Task.FromResult(ChangedTarget ? Environment with { Target = Environment.Target with { DatabaseId = 99 } } : Environment);
        }
        public async Task<ExperimentSample> ExecuteAsync(ExperimentScheduleEntry e, CancellationToken token)
        {
            Calls++; var start = DateTimeOffset.UtcNow;
            if (Wait != null) await Wait(token);
            bool success = e.Sequence != FailAt;
            return new(e, success ? ExperimentSampleStatus.Completed : Failure, start, DateTimeOffset.UtcNow, 1, 32, success, true,
                new(10 + (e.Sequence % 2), 1, 1, 0, 0, 2), Messages: [], ErrorCode: success ? null : "FAULT");
        }
        public Task<bool> StopAndConfirmAsync() { StopCalls++; return Task.FromResult(Cleanup); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    internal static async Task<ExperimentReport> Complete() => await new PerformanceExperimentRunner(new FakeSession()).RunAsync(new(), ExperimentPolicyTests.Definition);
    [Fact] public async Task Runner_CompletesAllSamplesWithPairedEnvironmentAndHashes()
    {
        var fake = new FakeSession(); var result = await new PerformanceExperimentRunner(fake).RunAsync(new(), ExperimentPolicyTests.Definition);
        result.State.Should().Be(ExperimentState.Completed); result.Samples.Should().HaveCount(16);
        result.Samples.Should().OnlyContain(s => s.CleanupConfirmed && s.FullyConsumed && s.Before == s.After);
        fake.StopCalls.Should().Be(1); ExperimentArchive.Validate(result);
    }
    [Theory]
    [InlineData(ExperimentSampleStatus.Timeout)]
    [InlineData(ExperimentSampleStatus.BudgetExceeded)]
    [InlineData(ExperimentSampleStatus.Failed)]
    [InlineData(ExperimentSampleStatus.CleanupUncertain)]
    public async Task Runner_RetainsFailureAndNeverStartsNextSample(ExperimentSampleStatus status)
    {
        var fake = new FakeSession { FailAt = 2, Failure = status };
        var result = await new PerformanceExperimentRunner(fake).RunAsync(new(), ExperimentPolicyTests.Definition);
        fake.Calls.Should().Be(3); result.State.Should().Be(ExperimentState.Partial);
        result.Samples[2].Status.Should().Be(status); result.Samples.Skip(3).Should().OnlyContain(s => s.Status == ExperimentSampleStatus.NotRun);
        ExperimentArchive.Validate(result);
    }
    [Fact] public async Task Runner_UncertainCleanupLatchesAcrossRuns()
    {
        var fake = new FakeSession { Cleanup = false }; var runner = new PerformanceExperimentRunner(fake);
        var result = await runner.RunAsync(new(), ExperimentPolicyTests.Definition);
        result.State.Should().Be(ExperimentState.Partial); result.Samples.Last().Status.Should().Be(ExperimentSampleStatus.CleanupUncertain);
        await FluentActions.Awaiting(() => runner.RunAsync(new(), ExperimentPolicyTests.Definition)).Should().ThrowAsync<InvalidDataException>();
    }
    [Fact] public async Task Runner_TargetRevalidationPreventsExecution()
    {
        var fake = new FakeSession { ChangedTarget = true };
        var result = await new PerformanceExperimentRunner(fake).RunAsync(new(), ExperimentPolicyTests.Definition);
        fake.Calls.Should().Be(0); result.State.Should().Be(ExperimentState.Failed);
        ExperimentArchive.Validate(result);
    }
    [Fact] public async Task Runner_CancelRetainsTerminalStateAndConfirmsCleanup()
    {
        using var cancel = new CancellationTokenSource();
        var fake = new FakeSession { Wait = async token => { cancel.Cancel(); await Task.Delay(1, token); } };
        var result = await new PerformanceExperimentRunner(fake).RunAsync(new(), ExperimentPolicyTests.Definition, token: cancel.Token);
        result.State.Should().Be(ExperimentState.Canceled); fake.Calls.Should().Be(1); fake.StopCalls.Should().Be(1);
        result.Samples[0].Status.Should().Be(ExperimentSampleStatus.Canceled); ExperimentArchive.Validate(result);
    }
    [Fact] public async Task Runner_RejectsConcurrentRun()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeSession { Wait = async _ => { entered.TrySetResult(); await gate.Task; } }; var runner = new PerformanceExperimentRunner(fake);
        var running = runner.RunAsync(new(), ExperimentPolicyTests.Definition); await entered.Task;
        await FluentActions.Awaiting(() => runner.RunAsync(new(), ExperimentPolicyTests.Definition)).Should().ThrowAsync<InvalidDataException>();
        gate.SetResult(); (await running).State.Should().Be(ExperimentState.Completed);
    }
    [Fact] public async Task Runner_TotalBudgetStopsAndRecordsTimeout()
    {
        var fake = new FakeSession { Wait = t => Task.Delay(Timeout.Infinite, t) };
        var result = await new PerformanceExperimentRunner(fake).RunAsync(new(), ExperimentPolicyTests.Definition with { TotalTimeoutSeconds = 1 });
        result.State.Should().Be(ExperimentState.Failed); result.Samples[0].Status.Should().Be(ExperimentSampleStatus.Timeout); fake.StopCalls.Should().Be(1);
    }
    [Fact] public async Task Runner_TotalBudgetReturnedAsCanceledStillEmitsReleaseError()
    {
        string path = Path.Combine(Path.GetTempPath(), "ExperimentLog-" + Guid.NewGuid().ToString("N") + ".log");
        Logger.Shutdown(); Logger.Initialize(customLogFilePath: path);
        try
        {
            var fake = new FakeSession { FailAt = 0, Failure = ExperimentSampleStatus.Canceled,
                Wait = async t => { try { await Task.Delay(Timeout.Infinite, t); } catch (OperationCanceledException) { } } };
            var result = await new PerformanceExperimentRunner(fake).RunAsync(new(), ExperimentPolicyTests.Definition with { TotalTimeoutSeconds = 1 });
            result.Samples[0].Status.Should().Be(ExperimentSampleStatus.Timeout);
            Logger.Shutdown(); File.ReadAllText(path).Should().Contain("[ERROR]").And.Contain("EXPERIMENT_TOTAL_TIMEOUT");
        }
        finally { Logger.Shutdown(); if (File.Exists(path)) File.Delete(path); }
    }
}
