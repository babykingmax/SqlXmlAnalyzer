using System;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace SqlXmlAnalyzer.Core.Rules
{
    public class StatsUsageRule : IPlanAnalyzerRule
    {
        public string RuleId => "RULE_028_STATS_USAGE";
        public string Name => "Optimizer Statistics Usage Detection";
        public string Description => "Analyzes optimizer statistics usage status and warns of stale or low-sampling statistics.";

        public AnalysisResult? Analyze(XElement relOp, XNamespace ns)
        {
            var queryPlan = Services.QueryPlanXml.Find(relOp, ns);
            if (queryPlan == null) return null;

            var statsList = SqlXmlAnalyzer.Core.Parsers.StatisticsUsageParser.ParseQueryPlan(queryPlan, ns);
            var riskyStats = statsList
                .Where(stat => stat.IsStale || stat.ModificationCount > 1000 || stat.IsLowSampling)
                .ToList();

            if (riskyStats.Count > 0)
            {
                var sbStats = new StringBuilder();
                sbStats.AppendLine("📊 优化器统计信息使用状态 (OptimizerStatsUsage):");
                foreach (var stat in riskyStats)
                {
                    string warningDetails = "";
                    if (stat.IsStale)
                    {
                        warningDetails += $" 更新账龄: {stat.AgeInDays}天（仅账龄线索）";
                    }
                    if (stat.ModificationCount > 1000)
                    {
                        warningDetails += $" 修改次数: {stat.ModificationCount:N0}（需结合行数和分布）";
                    }
                    if (stat.IsLowSampling)
                    {
                        warningDetails += $" 采样率: {stat.SamplingPercent:F1}%（低采样不必然失准）";
                    }

                    string statusIcon = string.IsNullOrEmpty(warningDetails) ? "✅" : "⚠️";
                    sbStats.AppendLine($"   • {statusIcon} {stat.Database}.{stat.Schema}.{stat.Table} (统计项: {stat.Statistics}){warningDetails}");

                    if (!string.IsNullOrEmpty(warningDetails))
                    {
                        try
                        {
                            sbStats.AppendLine($"     确认同对象统计失准后才评估更新；供审核的命令: {Services.StatisticsCommandBuilder.BuildUpdateStatistics(stat)}");
                        }
                        catch (ArgumentException)
                        {
                            sbStats.AppendLine("     统计信息对象标识缺失或无效，未生成 SQL；请先核对数据库、架构、表与统计信息名称。");
                        }
                    }
                }

                // Trim trailing newlines
                sbStats.AppendLine("这些状态不能单独证明性能退化；先核对统计对象、谓词和实际/估算行数，避免仅按账龄或修改量更新统计信息。");
                string messageStr = sbStats.ToString().TrimEnd('\r', '\n');

                return new AnalysisResult
                {
                    RuleId = this.RuleId,
                    Severity = "Info",
                    Title = "统计信息使用状态",
                    Message = messageStr,
                    NodeId = ""
                };
            }

            return null;
        }
    }
}
