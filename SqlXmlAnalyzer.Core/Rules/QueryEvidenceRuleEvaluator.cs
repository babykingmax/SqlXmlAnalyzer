using System.Globalization;
using System.Xml.Linq;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Configuration;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Core.Rules;

/// <summary>Shared parameter and wait diagnostics preserve the QueryPlan scope and the old rule owners.</summary>
internal static class QueryEvidenceRuleEvaluator
{
    internal static RuleEvaluation Parameters(RuleAnalysisContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var query = QueryPlanXml.Find(context.LegacyElement, context.Namespace);
        if (query == null || context.QueryPlanLocation?.QueryPlan == null) return Missing("QueryPlan 范围");
        var facts = new PlanQueryFactsService().Read(query, context.QueryPlanLocation, context.CancellationToken);
        var statement = StatementSqlAnalysis.Parse(query, context.Namespace);
        var unknown = statement == null ? null : StatementSqlAnalysis.GetOptimizeForUnknown(statement);
        if (unknown?.AllParameters == true) return UnknownHint(context);
        var candidates = facts.Parameters.Where(p => p.IdentityState == PlanMetricState.Available
            && unknown?.Parameters.Contains(p.Name ?? "") != true).ToArray();
        var differing = candidates.Where(p => p.Comparison == ParameterComparison.Different).ToArray();
        var uncertain = candidates.Where(p => p.Comparison == ParameterComparison.Unknown
            && p.CompiledValue.RawValue != null && p.RuntimeValue.RawValue != null
            && p.CompiledValue.RawValue != p.RuntimeValue.RawValue).ToArray();
        if (differing.Length == 0 && uncertain.Length == 0)
        {
            if (unknown?.Parameters.Count > 0) return UnknownHint(context);
            if (facts.Parameters.Any(p => p.IdentityState != PlanMetricState.Available))
                return Missing("唯一有效的参数名称（缺名或重名参数不能关联编译值与运行值）");
            return candidates.Any(p => p.Comparison == ParameterComparison.Unknown)
                ? Missing("参数编译值、运行值或可安全比较的数据类型") : RuleEvaluation.NoHit();
        }

        var evidence = new List<DiagnosticEvidence>();
        var limitations = new List<string>
        {
            "参数取值不同属于可观察事实；单次计划不能证明数据分布偏斜或参数已导致性能问题。",
            "统计信息账龄、修改量或采样率不能单独证明统计信息失效，需与对象、谓词和同次运行指标核对。"
        };
        foreach (var parameter in differing.Concat(uncertain))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            evidence.Add(new("ParameterName", parameter.Name, "ParameterList/ColumnReference/@Column", parameter.Location));
            evidence.Add(new("ParameterDataType", parameter.DataType, "ParameterList/ColumnReference/@ParameterDataType", parameter.Location));
            evidence.Add(new("CompiledValue", parameter.CompiledValue.RawValue, "ParameterList/ColumnReference/@ParameterCompiledValue", parameter.Location));
            evidence.Add(new("RuntimeValue", parameter.RuntimeValue.RawValue, "ParameterList/ColumnReference/@ParameterRuntimeValue", parameter.Location));
            evidence.Add(new("ParameterComparison", parameter.Comparison.ToString(), "type-aware canonical comparison", parameter.Location));
        }
        if (uncertain.Length > 0) limitations.Add("部分参数类型缺失或表示无法安全转换，原始字面值不同不能确认 SQL 值不同；这些参数不用于敏感性判断。");
        if (facts.Parameters.Any(p => p.IdentityState != PlanMetricState.Available))
            limitations.Add("同一 QueryPlan 中存在缺名或重名参数；这些参数保留原始事实，但不参与差异和敏感性判断。");
        if (candidates.Any(p => p.CompiledValue.State == ParameterValueState.Missing || p.RuntimeValue.State == ParameterValueState.Missing))
            limitations.Add("同一计划还存在编译值或运行值缺失的参数，这些参数的比较未执行。");

        bool deviation = false;
        var comparable = context.Analysis.Model.Operators.Where(o => o.Key.QueryPlan == context.QueryPlanLocation.QueryPlan)
            .Where(o => o.Facts is { } f && f.EstimatedRows.IsAvailable && f.RowsPerExecution.IsAvailable).ToArray();
        foreach (var op in comparable)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var operatorFacts = op.Facts!;
            double estimate = operatorFacts.EstimatedRows.Value!.Value;
            double actual = (double)operatorFacts.RowsPerExecution.Value!.Value;
            double ratio = Math.Max(estimate, actual) / Math.Max(1, Math.Min(estimate, actual));
            if (differing.Length == 0 || ratio < 10 || Math.Abs(estimate - actual) < 100) continue;
            deviation = true;
            evidence.Add(Metric("EstimatedRows", operatorFacts.EstimatedRows, op.Location));
            evidence.Add(Metric("RowsPerExecution", operatorFacts.RowsPerExecution, op.Location));
            evidence.Add(Metric("LogicalExecutions", operatorFacts.LogicalExecutions, op.Location));
            evidence.Add(new("DeviationRatio", ratio.ToString("G", CultureInfo.InvariantCulture),
                "max(EstimatedRows,RowsPerExecution)/max(1,min(EstimatedRows,RowsPerExecution))", op.Location, "ratio"));
        }
        if (comparable.Length == 0) limitations.Add("每次执行行数偏差比例: N/A（缺少可比指标）。");
        string title = deviation ? "参数敏感性线索" : differing.Length > 0 ? "参数取值不同" : "参数比较不确定";
        string values = string.Join("\n", differing.Concat(uncertain).Select(p => $"{p.Name} (编译值: {p.CompiledValue.RawValue}, 运行值: {p.RuntimeValue.RawValue})"));
        string summary = title + "：\n" + values + (deviation
            ? "\n同一 QueryPlan 存在可比较的明显基数偏差，仍需验证参数、谓词和算子之间的关系。"
            : "\n尚未确认参数敏感性导致性能退化。") + (comparable.Length == 0 ? "\n每次执行行数偏差比例: N/A（缺少可比指标）。" : "");
        var statementXml = query.Ancestors().FirstOrDefault(e => e.Name.Namespace == context.Namespace
            && PlanDocumentBuilder.IsStatement(e.Name.LocalName) && e.Parent?.Name == context.Namespace + "Statements");
        if (statementXml != null && (statementXml.Elements(context.Namespace + "Dispatcher").Any()
            || SystemGeneratedPlanHint.Contains((string?)statementXml.Attribute("StatementText"))))
            limitations.Add("该语句已包含调度器或系统 PLAN PER VALUE 线索；应结合计划变体关系评估，不能将多计划机制视为参数问题。");
        return RuleEvaluation.Hit(new DiagnosticProposal(deviation ? "PARAMETER_SENSITIVITY_CLUE"
            : differing.Length > 0 ? "PARAMETER_VALUE_DIFFERENCE" : "PARAMETER_COMPARISON_UNCERTAIN", title, summary,
            deviation ? IssueSeverity.Warning : IssueSeverity.Info)
        {
            Scope = RuleScope.QueryPlan, Confidence = differing.Length == 0 ? DiagnosticConfidence.Low : DiagnosticConfidence.High,
            Evidence = evidence, LegacyExplanation = summary,
            Hypotheses = deviation ? ["基数偏差可能与参数分布、统计信息、列相关性或表达式有关；现有证据不能确认因果。"] : [],
            Recommendations = ["保留当前计划，采集代表性参数下的实际计划及同口径指标，核对统计对象与谓词后比较。"],
            Applicability = ["只有安全确认参数不同，且同计划每次执行行数偏差至少 10 倍、绝对差值至少 100 行时产生 Warning 线索；比例分母至少为 1。"],
            Limitations = limitations
        });
    }

    private static RuleEvaluation UnknownHint(RuleAnalysisContext context)
    {
        const string summary = "语句包含 OPTIMIZE FOR UNKNOWN 或特定参数 UNKNOWN 提示。优化器使用统计分布估算受影响参数；提示存在不证明计划表现良好或不良。";
        return RuleEvaluation.Hit(new DiagnosticProposal("RULE_003_OPTIMIZE_FOR_UNKNOWN", "提示: OPTIMIZE FOR UNKNOWN", summary, IssueSeverity.Info)
        {
            Scope = RuleScope.QueryPlan, Confidence = DiagnosticConfidence.High,
            Evidence = [new("OptimizeForUnknown", "true", "StatementText parsed optimizer hint", context.QueryPlanLocation!)],
            LegacyResult = new AnalysisResult { RuleId = "RULE_003_OPTIMIZE_FOR_UNKNOWN", Message = summary },
            Recommendations = ["结合代表性参数与实际基数核验当前提示的影响。"]
        });
    }

    internal static RuleEvaluation Waits(RuleAnalysisContext context, bool resourceSemaphore, WaitDiagnosticThresholds thresholds)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var query = QueryPlanXml.Find(context.LegacyElement, context.Namespace);
        if (query == null || context.QueryPlanLocation?.QueryPlan == null) return Missing("QueryPlan 范围");
        var facts = new PlanQueryFactsService().Read(query, context.QueryPlanLocation, context.CancellationToken);
        if (facts.Waits.Count == 0) return Missing("当前 QueryPlan 的 WaitStats");
        var diagnostics = new List<DiagnosticProposal>();
        foreach (var wait in facts.Waits)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            // QUERY_COMPILE is optimizer compilation memory, not execution memory grants.
            bool memoryGrant = string.Equals(wait.WaitType, "RESOURCE_SEMAPHORE", StringComparison.OrdinalIgnoreCase);
            if (memoryGrant != resourceSemaphore) continue;
            bool warning = wait.TotalMilliseconds.IsAvailable && wait.WaitCount.IsAvailable
                && wait.TotalMilliseconds.Value >= thresholds.WarningTotalMilliseconds && wait.WaitCount.Value >= thresholds.WarningWaitCount;
            string category = Category(wait.WaitType);
            string summary = $"等待 {wait.WaitType ?? "N/A（缺少等待类型）"}：累计 {wait.TotalMilliseconds.Display()} ms，次数 {wait.WaitCount.Display()}；范围为当前 QueryPlan。";
            diagnostics.Add(new DiagnosticProposal(memoryGrant ? "QUERY_MEMORY_GRANT_WAIT" : "QUERY_WAIT_OBSERVED", memoryGrant ? "内存准入等待事实" : "查询等待事实", summary,
                warning ? IssueSeverity.Warning : IssueSeverity.Info)
            {
                Scope = RuleScope.QueryPlan, Confidence = wait.TotalMilliseconds.IsAvailable && !string.IsNullOrWhiteSpace(wait.WaitType)
                    ? DiagnosticConfidence.High : DiagnosticConfidence.Low,
                Evidence = [new("WaitType", wait.WaitType, "QueryPlan/WaitStats/Wait/@WaitType", wait.Location),
                    Metric("TotalMilliseconds", wait.TotalMilliseconds, wait.Location), Metric("WaitCount", wait.WaitCount, wait.Location),
                    new("WaitCategory", category, "wait classification v1.0", wait.Location),
                    new("ThresholdVersion", thresholds.Version, "WaitDiagnosticThresholds", context.QueryPlanLocation),
                    new("WarningTotalMilliseconds", thresholds.WarningTotalMilliseconds.ToString("G29", CultureInfo.InvariantCulture), "WaitDiagnosticThresholds", context.QueryPlanLocation, "ms"),
                    new("WarningWaitCount", thresholds.WarningWaitCount.ToString("G29", CultureInfo.InvariantCulture), "WaitDiagnosticThresholds", context.QueryPlanLocation, "count")],
                Recommendations = [Recommendation(category)],
                Applicability = ["Warning 需要累计等待与次数同时达到所示配置阈值；阈值为产品复核政策，不是 SQL Server 的严重故障界限。"],
                Limitations = ["等待可跨并行线程重叠，累计等待不表示墙钟耗时百分比；未计算等待/执行时间比例。",
                    "缺失或无效计数保留 N/A，不补零、不计算每次等待；仅凭等待名称不能确认磁盘、网络、索引或并发的根因。",
                    "当前证据仅属于本次 QueryPlan，不代表服务器全局或历史等待。"]
            });
        }
        return diagnostics.Count == 0 ? RuleEvaluation.NoHit() : RuleEvaluation.Hit(diagnostics.ToArray());
    }

    private static string Category(string? type) => type?.ToUpperInvariant() switch
    {
        "RESOURCE_SEMAPHORE" => "MemoryGrant",
        "RESOURCE_SEMAPHORE_QUERY_COMPILE" => "CompilationMemory",
        "ASYNC_NETWORK_IO" => "NetworkConsumption",
        "CXPACKET" or "CXCONSUMER" or "CXSYNC_PORT" or "CXSYNC_CONSUMER" => "Parallelism",
        "PAGEIOLATCH_SH" or "PAGEIOLATCH_EX" or "PAGEIOLATCH_UP" or "IO_COMPLETION" or "ASYNC_IO_COMPLETION" or "WRITELOG" => "IO",
        var value when value?.StartsWith("LCK_M_", StringComparison.Ordinal) == true => "Lock",
        _ => "Unknown"
    };

    private static string Recommendation(string category) => category switch
    {
        "MemoryGrant" => "核对同次 MemoryGrantInfo、并发内存授予与队列证据，再评估授予大小及并发；本计划不能证明服务器内存已耗尽。",
        "CompilationMemory" => "核对编译内存和并发编译证据；此等待与执行期内存授予等待不同。",
        "NetworkConsumption" => "核对客户端结果消费速度、结果集大小与网络指标，不能仅由等待名称归因于网络故障。",
        "Parallelism" => "结合各 worker 实际行数、CPU 与线程等待核验工作分布；并行协调等待本身不证明并行配置错误。",
        "IO" => "核对同次逻辑/物理读取、存储延迟与相关算子，再评估 I/O 瓶颈。",
        "Lock" => "核对同时间窗阻塞链、事务范围与隔离级别，再定位锁等待来源。",
        _ => "保留原始等待类型；查阅对应 SQL Server 版本的等待定义并补充同次执行证据。"
    };

    internal static AnalysisResult? Analyze(IPlanAnalyzerRule rule, XElement relOp, XNamespace ns)
    {
        var engine = new RuleEngine(configuration: RuleConfigurationDocument.Defaults);
        engine.RegisterRule(rule);
        PlanDiagnosticReport report;
        if (PlanIdentityAdapter.GetDocument(relOp.Document) == null && QueryPlanXml.Find(relOp, ns) is { } query)
        {
            // Fragment callers predate PlanDocument. A private envelope supplies a real
            // scope without modifying their XML or inventing a NodeId for the diagnostic.
            var statement = new XElement(ns + "StmtSimple", new XElement(query));
            var statementText = query.Ancestors().FirstOrDefault(e => e.Name.Namespace == ns
                && PlanDocumentBuilder.IsStatement(e.Name.LocalName))?.Attribute("StatementText");
            if (statementText != null) statement.Add(new XAttribute(statementText));
            var document = new XDocument(new XElement(ns + "ShowPlanXML", new XElement(ns + "BatchSequence",
                new XElement(ns + "Batch", new XElement(ns + "Statements", statement)))));
            report = engine.AnalyzePlanDetailed(document, ns);
        }
        else report = engine.AnalyzeNodeDetailed(relOp, ns);
        var result = report.ToLegacyResults().FirstOrDefault();
        if (result == null || report.HasFailures) return result;
        // Direct legacy callers retain a single result while structured callers retain each wait.
        result.Message = string.Join("\n", report.Diagnostics.Select(d => d.Summary));
        return result;
    }

    private static RuleEvaluation Missing(string fields) => RuleEvaluation.Skipped("RULE_MISSING_EVIDENCE", "缺少可用证据：" + fields);
    private static DiagnosticEvidence Metric<T>(string name, PlanMetric<T> value, PlanLocation location) where T : struct, IFormattable =>
        new(name, value.IsAvailable ? value.Value!.Value.ToString("G", CultureInfo.InvariantCulture) : null,
            value.Source, location, value.Unit, value.State, value.Kind, value.Aggregation);
}
