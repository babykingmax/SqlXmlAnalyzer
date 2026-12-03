using FluentAssertions;
using System.IO;
using SqlXmlAnalyzer.Application.Collection;

namespace SqlXmlAnalyzer.Tests.Collection;

public class QueryHistoryAggregationTests
{
    internal static EvidenceRow Row(long count = 2, decimal duration = 1000, long type = 0, long? replica = null, long plan = 1) => EvidenceRow.From(
        ("query_id", 10L), ("plan_id", plan), ("context_settings_id", 3L), ("query_hash", "0x1234"),
        ("runtime_stats_interval_id", 5L), ("execution_type", type), ("replica_group_id", replica),
        ("start_time", DateTimeOffset.Parse("2026-09-19T00:00:00Z")), ("end_time", DateTimeOffset.Parse("2026-09-19T01:00:00Z")),
        ("count_executions", count), ("avg_duration", duration), ("avg_cpu_time", 5m), ("avg_logical_io_reads", 4m));

    [Fact] public void Aggregate_ActiveIntervalWeightsRowsAndPreservesUnits()
    {
        var result = QueryHistoryAggregation.Aggregate([Row(2, 1000), Row(8, 6000)]).Single();
        result.Executions.Should().Be(10);
        result.MeanDurationMs.Should().Be(5);
        result.TotalCpuUs.Should().Be(50);
        result.TotalLogicalReadsPages.Should().Be(40);
    }
    [Fact] public void Aggregate_PlanExecutionAndReplicaAreSeparateDimensions() =>
        QueryHistoryAggregation.Aggregate([Row(), Row(type: 3), Row(type: 4), Row(replica: 2), Row(plan: 2)]).Should().HaveCount(5);
    [Fact] public void Aggregate_ZeroCountIsMissingMeanNotZeroLoad()
    {
        var row = QueryHistoryAggregation.Aggregate([Row(0)]).Single();
        row.MeanDurationUs.Should().BeNull(); row.TotalCpuUs.Should().BeNull();
    }
    [Fact] public void Aggregate_OverflowDoesNotWrap() =>
        FluentActions.Invoking(() => QueryHistoryAggregation.Aggregate([Row(long.MaxValue), Row(1)])).Should().Throw<OverflowException>();
    [Fact] public void Aggregate_MetricOverflowDoesNotSilentlyClamp() =>
        FluentActions.Invoking(() => QueryHistoryAggregation.Aggregate([Row(2, decimal.MaxValue)])).Should().Throw<OverflowException>();
    [Theory] [InlineData(-1, 10)] [InlineData(1, -10)]
    public void Aggregate_InvalidMetricsAreRejected(long count, int duration) =>
        FluentActions.Invoking(() => QueryHistoryAggregation.Aggregate([Row(count, duration)])).Should().Throw<InvalidDataException>();
}
