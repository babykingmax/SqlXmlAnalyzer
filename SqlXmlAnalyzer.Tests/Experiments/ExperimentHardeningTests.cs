using System.Collections.Immutable;
using System.IO;
using FluentAssertions;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.Application.Experiments;

namespace SqlXmlAnalyzer.Tests.Experiments;

public sealed class ExperimentHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ExperimentHardening-" + Guid.NewGuid().ToString("N"));

    // Synthetic, deliberately padded XML. It is not production performance evidence.
    private static string Plan(int characters)
    {
        const string start = "<ShowPlanXML xmlns='http://schemas.microsoft.com/sqlserver/2004/07/showplan'><!--";
        const string end = "--></ShowPlanXML>";
        return start + new string('x', characters - start.Length - end.Length) + end;
    }

    [Theory]
    [InlineData(500000, false)]
    [InlineData(524288, false)] // 16 plans exactly equal the cumulative character limit.
    [InlineData(600098, true)]
    public async Task Runner_KeepsEveryRetainedPlanWholeAndReturnsAnExportableReport(int length, bool limited)
    {
        Directory.CreateDirectory(_root);
        var fake = new PlanSession(Plan(length));
        var definition = ExperimentPolicyTests.Definition with
        {
            CaptureActualPlans = true,
            Parameters = Enumerable.Range(0, 8).Select(i => new ExperimentParameterSet("p" + i, [])).ToImmutableArray()
        };
        var result = await new PerformanceExperimentRunner(fake).RunAsync(new(), definition);
        result.State.Should().Be(limited ? ExperimentState.Partial : ExperimentState.Completed);
        int retainedPlans = limited ? 13 : 16; // floor(8388608 / 600098), independently computed.
        result.Samples.Count(s => s.ActualPlan != null).Should().Be(retainedPlans);
        result.Samples.Where(s => s.ActualPlan != null).Should().OnlyContain(s => s.ActualPlan == fake.Xml);
        fake.StopCalls.Should().Be(1); fake.Disposed.Should().BeTrue();
        if (limited)
        {
            var failure = result.Samples.Single(s => s.Status == ExperimentSampleStatus.BudgetExceeded);
            failure.Entry.Sequence.Should().Be(128 + 13);
            failure.ErrorCode.Should().Be("EXPERIMENT_ARCHIVE_BUDGET");
            failure.ActualPlan.Should().BeNull(); failure.MessagesTruncated.Should().BeTrue();
            result.Samples.Skip(failure.Entry.Sequence + 1).Should().OnlyContain(s => s.Status == ExperimentSampleStatus.NotRun);
            fake.Calls.Should().Be(142); result.Notices.Should().ContainSingle();
        }
        ExperimentArchive.Validate(result);
        string archive = Path.Combine(_root, "result.sqlexperiment");
        await ExperimentArchive.SaveAsync(archive, result);
        (await ExperimentArchive.LoadAsync(archive)).Should().BeEquivalentTo(result);
        string preview = ExperimentArchive.CreateSharePreview(result);
        await ExperimentArchive.SaveReviewedSummaryAsync(Path.Combine(_root, "summary.json"), result, preview);
        preview.Should().NotContain(fake.Xml).And.NotContain("test-server");
    }

    [Fact]
    public async Task Runner_MessagesCountTowardTheSameBudgetAndCleanupFailureStillLatches()
    {
        var fake = new PlanSession(Plan(524288)) { Messages = [new string('m', 65536)], Cleanup = false };
        var definition = ExperimentPolicyTests.Definition with
        {
            CaptureActualPlans = true,
            Parameters = Enumerable.Range(0, 8).Select(i => new ExperimentParameterSet("p" + i, [])).ToImmutableArray()
        };
        var runner = new PerformanceExperimentRunner(fake);
        var result = await runner.RunAsync(new(), definition);
        // 128 * 65536 message characters use the budget before the first actual plan.
        fake.Calls.Should().Be(129);
        result.Samples[128].Status.Should().Be(ExperimentSampleStatus.CleanupUncertain);
        result.Samples[128].ActualPlan.Should().BeNull();
        result.Notices.Should().Contain(n => n.StartsWith("EXPERIMENT_ARCHIVE_BUDGET"));
        ExperimentArchive.Validate(result);
        await FluentActions.Awaiting(() => runner.RunAsync(new(), definition)).Should().ThrowAsync<InvalidDataException>();
    }

    [Theory]
    [InlineData(ExperimentSampleStatus.Failed)]
    [InlineData(ExperimentSampleStatus.Timeout)]
    [InlineData(ExperimentSampleStatus.Canceled)]
    public async Task Runner_BudgetDoesNotOverwriteAnExistingSampleFailure(ExperimentSampleStatus status)
    {
        var fake = new PlanSession(Plan(600098)) { FailAt = 141, Failure = status };
        var definition = ExperimentPolicyTests.Definition with
        {
            CaptureActualPlans = true,
            Parameters = Enumerable.Range(0, 8).Select(i => new ExperimentParameterSet("p" + i, [])).ToImmutableArray()
        };
        var result = await new PerformanceExperimentRunner(fake).RunAsync(new(), definition);
        result.Samples[141].Status.Should().Be(status);
        result.Samples[141].ErrorCode.Should().Be("ORIGINAL_SAMPLE_FAILURE");
        result.Samples[141].ActualPlan.Should().BeNull();
        result.Notices.Should().Contain(n => n.StartsWith("EXPERIMENT_ARCHIVE_BUDGET"));
        fake.Calls.Should().Be(142); fake.StopCalls.Should().Be(1);
        ExperimentArchive.Validate(result);
    }

    private sealed class PlanSession(string xml) : IExperimentSessionFactory, IExperimentSession
    {
        public string Xml { get; } = xml;
        public int Calls, StopCalls;
        public bool Disposed, Cleanup = true;
        public int FailAt = -1;
        public ExperimentSampleStatus Failure = ExperimentSampleStatus.Failed;
        public ImmutableArray<string> Messages = [];
        private ExperimentDefinition _definition = null!;
        public Task<ExperimentTarget> ProbeAsync(EvidenceConnection connection, string user, CancellationToken token) => Task.FromResult(ExperimentPolicyTests.Definition.Target);
        public Task<IExperimentSession> OpenAsync(EvidenceConnection connection, ExperimentDefinition definition, CancellationToken token)
        { _definition = definition; return Task.FromResult<IExperimentSession>(this); }
        public Task<ExperimentEnvironment> ObserveAsync(CancellationToken token) => Task.FromResult(new ExperimentEnvironment(
            _definition.Target, 5496, "us_english", "mdy", 7, new string('A', 64), _definition.DataStateDeclaration));
        public Task<ExperimentSample> ExecuteAsync(ExperimentScheduleEntry entry, CancellationToken token)
        {
            Calls++;
            string? plan = entry.Mode == ExperimentMode.ActualPlan ? Xml : null;
            if (plan != null) ExperimentArchive.ValidatePlan(plan);
            bool success = entry.Sequence != FailAt;
            return Task.FromResult(new ExperimentSample(entry, success ? ExperimentSampleStatus.Completed : Failure, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                1, 32, success, true, new(10, 1, 1, 0, 0, 2), Messages: Messages, ActualPlan: plan, ErrorCode: success ? null : "ORIGINAL_SAMPLE_FAILURE"));
        }
        public Task<bool> StopAndConfirmAsync() { StopCalls++; return Task.FromResult(Cleanup); }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
