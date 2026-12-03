using System.Collections.Immutable;
using FluentAssertions;
using SqlXmlAnalyzer.Application.Experiments;

namespace SqlXmlAnalyzer.Tests.Experiments;

public class ExperimentStatisticsTests
{
    [Fact] public void Statistics_UsesMedianInterpolatedQuartilesAndRangeWithoutMissingAsZero()
    {
        var result = ExperimentStatistics.Distribution([1, 2, 3, 4, 5, 6, 7, null, double.NaN]);
        result.Should().Be(new MetricDistribution(7, 4, 3, 1, 7));
        ExperimentStatistics.Distribution([null]).Should().Be(new MetricDistribution(0, null, null, null, null));
    }
    [Theory]
    [InlineData("SQL Server parse and compile time:", "CPU time = 2 ms, elapsed time = 3 ms.", "SQL Server Execution Times:", "CPU time = 4 ms, elapsed time = 5 ms.", "Table 'secret'. Scan count 1, logical reads 7, physical reads 0, lob logical reads 2.")]
    [InlineData("SQL Server 分析和编译时间：", "CPU 时间 = 2 毫秒，占用时间 = 3 毫秒。", "SQL Server 执行时间：", "CPU 时间 = 4 毫秒，占用时间 = 5 毫秒。", "表 'secret'。扫描计数 1，逻辑读取 7，物理读取 0，lob 逻辑读取 2。")]
    public void Messages_ParseSeparatedHeadingsAndBodyInBothLanguages(string compileHeading, string compile, string runHeading, string run, string io)
    {
        ExperimentMessageParser.Parse([compileHeading, compile, io, runHeading, run], 6).Should().Be(new ExperimentMetrics(6, 4, 5, 2, 3, 7));
    }
    [Fact] public void Messages_ParsesSql2025ChineseCountSuffixAndKeepsLobSeparate()
    {
        var result = ExperimentMessageParser.Parse(["表“Items”。扫描计数 1，逻辑读取次数 57，物理读取次数 0，LOb 逻辑读取次数 9，LOB 逻辑读取次数 1。", "SQL Server 执行时间:\nCPU 时间 = 0 毫秒，占用时间 = 0 毫秒。"], 1);
        result.LogicalReads.Should().Be(57); result.CpuMs.Should().Be(0);
    }
    [Fact] public void Messages_DoNotSumNestedRpcExecutionTimes()
    {
        var parsed = ExperimentMessageParser.Parse(["SQL Server Execution Times: CPU time = 4 ms, elapsed time = 5 ms.", "SQL Server Execution Times: CPU time = 6 ms, elapsed time = 8 ms."], 9);
        parsed.CpuMs.Should().Be(6); parsed.ServerElapsedMs.Should().Be(8);
    }
    [Theory]
    [InlineData("CPU time = 1 ms, elapsed time = 2 ms.")]
    [InlineData("unrecognized locale")]
    [InlineData("SQL Server Execution Times: CPU time = 999999999999999999999999 ms, elapsed time = 2 ms.")]
    public void Messages_UnrecognizedOrOverflowRemainsUnknown(string message)
    { var parsed = ExperimentMessageParser.Parse([message], 10); parsed.CpuMs.Should().BeNull(); parsed.LogicalReads.Should().BeNull(); parsed.ClientElapsedMs.Should().Be(10); }
    [Fact] public void Messages_TruncatedDoesNotPublishPartialServerTotals()
    { ExperimentMessageParser.Parse(["Table 'a'. Scan count 1, logical reads 3"], 10, true).LogicalReads.Should().BeNull(); }
    [Fact] public async Task Compare_DifferentCandidateHashesDoNotMakeControlledSamplesIncomparable()
    {
        var report = await ExperimentRunnerTests.Complete(); report.AHash.Should().NotBe(report.BHash);
        ExperimentStatistics.Compare(report).Single().Reasons.Should().BeEmpty();
        ExperimentStatistics.Compare(report).Single().ClientA.Count.Should().Be(7);
    }
    [Fact] public async Task Compare_ExcludesFailedAndDiagnosticSamplesAndFlagsChangedEnvironment()
    {
        var report = await ExperimentRunnerTests.Complete(); var samples = report.Samples.ToArray();
        samples[2] = samples[2] with { Status = ExperimentSampleStatus.Timeout, Metrics = new(99999, 99999, 99999, null, null, 99999) };
        samples[3] = samples[3] with { After = samples[3].After! with { Language = "different" } };
        var comparison = ExperimentStatistics.Compare(report with { Samples = samples.ToImmutableArray() }).Single();
        comparison.Reasons.Should().Contain(r => r.Contains("未完成")).And.Contain(r => r.Contains("SET"));
        comparison.ClientA.Count.Should().Be(6); comparison.ClientA.Maximum.Should().BeLessThan(100);
    }
}
