using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

[Collection("Runtime boundary process globals")]
public sealed class SemanticPlanGroupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AutoQA-plan-groups", Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _originalDeadline = RunDeadline.Current;
    private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
    private EvidenceBundle Bundle() => new(_root, new() { RunId = "synthetic-tool-test", Mode = "UiaSemantic", CaseId = "UIA-Plan", StartedUtc = _start });
    private static void Add(EvidenceBundle evidence, string id, string outcome = "PASS", string actual = "synthetic tool observation")
        => evidence.Add(id, outcome, outcome == "PASS" ? "NONE" : "UNCONFIRMED", "Synthetic test only", actual);

    [Theory]
    [InlineData("PrimarySelection", 2)][InlineData("SecondarySelection", 4)][InlineData("OperatorSelection", 2)]
    public void FixedBusinessLeavesRequireEveryObservation(string group, int count)
    {
        var evidence = Bundle(); var required = SemanticWorkflow.PlanGroupLeaves(group);
        Assert.Equal(count, required.Length);
        foreach (string id in required.SkipLast(1)) Add(evidence, id);
        Assert.Equal("NOT_RUN", SemanticWorkflow.PlanGroupOutcome(evidence.Result, group));
        Add(evidence, required.Last());
        Assert.Equal("PASS", SemanticWorkflow.PlanGroupOutcome(evidence.Result, group));
    }

    [Theory]
    [InlineData("duplicate")][InlineData("unregistered")][InlineData("wrong-case")]
    [InlineData("empty-actual")][InlineData("not-run-actual")][InlineData("blocked")]
    public void InvalidOrMissingCurrentObservationCannotPass(string fault)
    {
        var evidence = Bundle(); var ids = SemanticWorkflow.PlanGroupLeaves("SecondarySelection");
        foreach (string id in ids) Add(evidence, id);
        if (fault == "duplicate") Add(evidence, ids[0]);
        if (fault == "unregistered") Add(evidence, "SecondarySelection/Unexpected");
        if (fault == "wrong-case") evidence.Result.Steps[0] = evidence.Result.Steps[0] with { CaseId = "UIA-Deadlock" };
        if (fault == "empty-actual") evidence.Result.Steps[0] = evidence.Result.Steps[0] with { Actual = " " };
        if (fault == "not-run-actual") evidence.Result.Steps[0] = evidence.Result.Steps[0] with { Actual = "NOT_RUN" };
        if (fault == "blocked") evidence.Result.Steps[0] = evidence.Result.Steps[0] with { Outcome = "BLOCKED" };
        Assert.NotEqual("PASS", SemanticWorkflow.PlanGroupOutcome(evidence.Result, "SecondarySelection"));
    }

    [Fact]
    public void IndependentBatchAndStatementHaveSeparateDeadlinesButSameOverallLimit()
    {
        var evidence = Bundle(); var time = new TestTime(_start); RunDeadline.Current = _start.AddSeconds(90);
        string outcome = SemanticWorkflow.ObservePlanGroup(evidence, "PrimarySelection", "Both complete independent selections", () =>
        {
            foreach (string id in SemanticWorkflow.PlanGroupLeaves("PrimarySelection"))
            {
                Assert.Null(StepDeadline.Current); // The aggregate cannot hide a child behind another active deadline.
                using var leaf = StepDeadline.Begin(evidence, 15, id, time);
                var end = leaf.DeadlineUtc;
                time.Now = time.Now.AddSeconds(8);
                Assert.Equal(end, leaf.DeadlineUtc);
                leaf.Complete(); Add(evidence, id);
            }
        });
        Assert.Equal("PASS", outcome); Assert.Equal(_start.AddSeconds(16), time.Now);
        Assert.Equal(_start.AddSeconds(90), RunDeadline.Current);
        Assert.Equal("PASS", Assert.Single(evidence.Result.Steps, s => s.Step == "PrimarySelection").Outcome);
    }

    [Fact]
    public void CompleteChooseAndItsValueReadCannotRenewOrSucceedAfterFifteenSeconds()
    {
        var evidence = Bundle(); var time = new TestTime(_start); RunDeadline.Current = _start.AddSeconds(90);
        var ids = SemanticWorkflow.PlanGroupLeaves("SecondarySelection");
        Assert.Throws<ProbeIssue>(() => SemanticWorkflow.ObservePlanGroup(evidence, "SecondarySelection", "One complete evidence transaction", () =>
        {
            Add(evidence, ids[0]); Add(evidence, ids[1]);
            using var leaf = StepDeadline.Begin(evidence, 15, ids[2], time);
            var originalEnd = leaf.DeadlineUtc;
            time.Now = time.Now.AddSeconds(8); // Expand/map/select/readback are one transaction.
            Assert.Equal(originalEnd, leaf.DeadlineUtc);
            time.Now = time.Now.AddSeconds(8); // Collapse/value read still shares that end.
            try { leaf.Complete(); Add(evidence, ids[2]); }
            catch (ProbeIssue error) { Add(evidence, ids[2], error.Outcome, error.Message); throw; }
        }));
        Assert.Equal("BLOCKED", Assert.Single(evidence.Result.Steps, s => s.Step == "SecondarySelection").Outcome);
        Assert.Equal("NOT_RUN", Assert.Single(evidence.Result.Steps, s => s.Step == ids[3]).Outcome);
        Assert.Equal(_start.AddSeconds(90), RunDeadline.Current);
    }

    [Fact]
    public void MissingNodeOneCannotBeReplacedBySuccessfulNodeZeroOrAggregateLabel()
    {
        var evidence = Bundle(); var ids = SemanticWorkflow.PlanGroupLeaves("OperatorSelection");
        string outcome = SemanticWorkflow.ObservePlanGroup(evidence, "OperatorSelection", "Both original identities", () => Add(evidence, ids[0]));
        Assert.Equal("NOT_RUN", outcome);
        Assert.Equal("NOT_RUN", Assert.Single(evidence.Result.Steps, s => s.Step == ids[1]).Outcome);
        Assert.Equal("NOT_RUN", Assert.Single(evidence.Result.Steps, s => s.Step == "OperatorSelection").Outcome);
    }

    private sealed class TestTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    public void Dispose()
    {
        RunDeadline.Current = _originalDeadline;
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
