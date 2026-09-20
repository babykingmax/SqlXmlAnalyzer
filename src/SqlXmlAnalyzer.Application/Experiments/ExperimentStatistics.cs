using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace SqlXmlAnalyzer.Application.Experiments;

public sealed record MetricDistribution(int Count, double? Median, double? Iqr, double? Minimum, double? Maximum);
public sealed record ExperimentComparison(int ParameterIndex, string Comparability, ImmutableArray<string> Reasons,
    MetricDistribution ClientA, MetricDistribution ClientB, MetricDistribution CpuA, MetricDistribution CpuB,
    MetricDistribution ReadsA, MetricDistribution ReadsB);

public static class ExperimentStatistics
{
    // Linear interpolation at (n-1)*p, documented so quartiles can be reproduced exactly.
    public static MetricDistribution Distribution(IEnumerable<double?> values)
    {
        double[] sorted = values.Where(v => v.HasValue && double.IsFinite(v.Value)).Select(v => v!.Value).Order().ToArray();
        if (sorted.Length == 0) return new(0, null, null, null, null);
        double Quantile(double p) { double x = (sorted.Length - 1) * p; int lower = (int)x; return sorted[lower] + (sorted[Math.Min(lower + 1, sorted.Length - 1)] - sorted[lower]) * (x - lower); }
        return new(sorted.Length, Quantile(.5), Quantile(.75) - Quantile(.25), sorted[0], sorted[^1]);
    }
    public static ImmutableArray<ExperimentComparison> Compare(ExperimentReport report)
    {
        var results = ImmutableArray.CreateBuilder<ExperimentComparison>();
        for (int p = 0; p < report.Definition.Parameters.Length; p++)
        {
            var measurements = report.Samples.Where(s => s.Entry.ParameterIndex == p && s.Entry.Mode == ExperimentMode.Measurement).ToArray();
            bool Success(ExperimentSample sample) => sample.Status == ExperimentSampleStatus.Completed && sample.FullyConsumed && sample.CleanupConfirmed;
            var a = measurements.Where(s => s.Entry.Candidate == "A" && Success(s)).ToArray();
            var b = measurements.Where(s => s.Entry.Candidate == "B" && Success(s)).ToArray();
            var reasons = ImmutableArray.CreateBuilder<string>();
            if (a.Length != report.Definition.Repetitions || b.Length != report.Definition.Repetitions) reasons.Add("存在未完成或失败样本；不作改善结论。");
            if (Math.Min(a.Length, b.Length) < 7) reasons.Add("每候选有效样本不足 7 次。");
            var environments = measurements.Where(Success).SelectMany(s => new[] { s.Before, s.After }).ToArray();
            if (environments.Any(e => !ExperimentValidation.HasCompleteEnvironment(e)) || environments.Distinct().Count() != 1) reasons.Add("目标、SET、语言或目录状态不同/缺失。");
            if (string.IsNullOrWhiteSpace(report.Definition.DataStateDeclaration)) reasons.Add("缺少数据状态声明。");
            if (measurements.Where(Success).Any(s => s.Metrics?.CpuMs == null || s.Metrics.LogicalReads == null)) reasons.Add("部分服务器指标缺失，仅可查看完整客户端耗时。");
            var da = Distribution(a.Select(s => s.Metrics?.ClientElapsedMs)); var db = Distribution(b.Select(s => s.Metrics?.ClientElapsedMs));
            if (new[] { da, db }.Any(d => d.Median > 0 && d.Iqr / d.Median > .5)) reasons.Add("客户端耗时波动较大（IQR/中位数 > 50%）。");
            results.Add(new(p, reasons.Count == 0 ? "条件可比（数据状态由用户声明；非语义等价证明）" : "证据不足／存在干扰",
                reasons.ToImmutable(), da, db, Distribution(a.Select(s => (double?)s.Metrics?.CpuMs)), Distribution(b.Select(s => (double?)s.Metrics?.CpuMs)),
                Distribution(a.Select(s => (double?)s.Metrics?.LogicalReads)), Distribution(b.Select(s => (double?)s.Metrics?.LogicalReads))));
        }
        return results.ToImmutable();
    }
}

public static class ExperimentMessageParser
{
    private static readonly Regex Time = new(@"CPU\s*(?:time|时间)\s*=\s*(\d+)\s*(?:ms|毫秒)\s*[,，]\s*(?:elapsed\s*time|占用时间|已用时间)\s*=\s*(\d+)\s*(?:ms|毫秒)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Reads = new(@"\A\s*(?:Table\s+'[\s\S]{0,256}'\.|表\s*(?:'[\s\S]{0,256}'|“[\s\S]{0,256}”)。)\s*(?:Scan count|扫描计数)\s+\d+\s*[,，]\s*(?:logical reads|逻辑读取(?:次数)?|逻辑读)\s+(\d+)(?=\s*[,，.。]|\s*\z)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    public static ExperimentMetrics Parse(IEnumerable<string> messages, double? clientMs, bool truncated = false)
    {
        if (truncated) return new(clientMs, null, null, null, null, null);
        long? cpu = null, elapsed = null, compile = null, compileElapsed = null, reads = null;
        try
        {
            string? heading = null;
            foreach (string raw in messages)
            {
                // Each SqlError is one server message. Consume the entire table message before
                // splitting TIME lines: quoted identifiers can themselves contain quotes/newlines.
                if (raw.TrimStart().StartsWith("Table ", StringComparison.OrdinalIgnoreCase) || raw.TrimStart().StartsWith("表", StringComparison.Ordinal))
                {
                    var io = Reads.Match(raw);
                    if (!io.Success) return new(clientMs, null, null, null, null, null);
                    reads = checked((reads ?? 0) + long.Parse(io.Groups[1].Value));
                    continue;
                }
                foreach (string message in raw.Split('\n'))
                {
                    if (message.TrimStart().StartsWith("SQL Server parse and compile", StringComparison.OrdinalIgnoreCase) || message.TrimStart().StartsWith("SQL Server 分析和编译", StringComparison.Ordinal)) heading = "compile";
                    else if (message.TrimStart().StartsWith("SQL Server Execution Times", StringComparison.OrdinalIgnoreCase) || message.TrimStart().StartsWith("SQL Server 执行时间", StringComparison.Ordinal)) heading = "execution";
                    var time = Time.Match(message);
                    if (time.Success)
                    {
                        long c = long.Parse(time.Groups[1].Value), e = long.Parse(time.Groups[2].Value);
                        if (heading == "compile")
                        { compile = checked((compile ?? 0) + c); compileElapsed = checked((compileElapsed ?? 0) + e); }
                        // The last execution frame represents the RPC/statement boundary. Summing nested
                        // sp_executesql frames would double-count CPU; all original frames remain available.
                        else if (heading == "execution") { cpu = c; elapsed = e; }
                        heading = null;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is OverflowException or RegexMatchTimeoutException or FormatException)
        { return new(clientMs, null, null, null, null, null); }
        return new(clientMs, cpu, elapsed, compile, compileElapsed, reads);
    }
}
