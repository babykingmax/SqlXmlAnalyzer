using System;
using System.Collections.Generic;
using System.Linq;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Core.ViewModels;

public sealed record PlanVariantNavigationChoice(PlanStatementChoice Choice, string DisplayName);

public sealed partial class PlanWorkspaceViewModel
{
    private PlanDocument? _offlineFactsModel;
    private IReadOnlyList<PlanVariantFacts> _variantFacts = Array.Empty<PlanVariantFacts>();
    private bool _selectingVariantNavigation;
    public IReadOnlyList<PlanWorkspaceFact> ParameterFacts { get; private set; } = Array.Empty<PlanWorkspaceFact>();
    public IReadOnlyList<PlanWorkspaceFact> WaitFacts { get; private set; } = Array.Empty<PlanWorkspaceFact>();
    public IReadOnlyList<PlanWorkspaceFact> VariantFacts { get; private set; } = Array.Empty<PlanWorkspaceFact>();
    public IReadOnlyList<PlanVariantNavigationChoice> VariantNavigationChoices { get; private set; } = Array.Empty<PlanVariantNavigationChoice>();
    public string ParameterFactsSummary { get; private set; } = "未选择查询计划；未采集参数事实。";
    public string WaitFactsSummary { get; private set; } = "未选择查询计划；未采集等待事实。";
    public string VariantRelationshipSummary { get; private set; } = "未选择语句。";
    public bool HasVariantNavigation => VariantNavigationChoices.Count > 0;
    public PlanVariantNavigationChoice? SelectedVariantNavigation
    {
        get => VariantNavigationChoices.FirstOrDefault(v => v.Choice.Statement.Key == SelectedStatement?.Statement.Key
            && v.Choice.QueryPlan?.Key == SelectedStatement?.QueryPlan?.Key);
        set
        {
            // Selection notifications can synchronously write the previous ComboBox value back.
            var model = Model;
            if (_selectingVariantNavigation || value == null || model == null
                || !VariantNavigationChoices.Contains(value) || value.Choice == _selectedStatement) return;
            Execute(() =>
            {
                _selectingVariantNavigation = true;
                try
                {
                    var batch = model.Batches.Single(b => b.Key == value.Choice.Statement.Key.Batch);
                    if (SelectedBatch?.Key != batch.Key)
                        SelectBatch(batch, value.Choice);
                    else
                        SelectStatement(value.Choice);
                }
                finally { _selectingVariantNavigation = false; }
            });
        }
    }

    private void RefreshOfflineFacts()
    {
        ParameterFacts = Array.Empty<PlanWorkspaceFact>();
        WaitFacts = Array.Empty<PlanWorkspaceFact>();
        VariantFacts = Array.Empty<PlanWorkspaceFact>();
        ParameterFactsSummary = "未选择查询计划；未采集参数事实。";
        WaitFactsSummary = "未选择查询计划；未采集等待事实。";
        VariantRelationshipSummary = "未选择语句。";
        if (!ReferenceEquals(_offlineFactsModel, Model))
        {
            _variantFacts = Model == null ? Array.Empty<PlanVariantFacts>() : new PlanVariantFactsService().Read(Model);
            VariantNavigationChoices = Model == null ? Array.Empty<PlanVariantNavigationChoice>() : _variantFacts.SelectMany(f =>
            {
                var statement = Model.Statements.Single(s => s.Key == f.Location.Statement);
                var plans = statement.QueryPlans.Count == 0 ? new PlanQueryPlan?[] { null } : statement.QueryPlans.Cast<PlanQueryPlan?>();
                string role = f.Role switch { PlanVariantRole.Dispatcher => "父分发计划", PlanVariantRole.Variant => "子变体", _ => "身份待确认" };
                return plans.Select(p => new PlanVariantNavigationChoice(new(statement, p),
                    $"B{statement.Key.Batch.BatchOrdinal}/S{statement.Key.StatementOrdinal} · {f.FeatureDisplay} · {role}"
                    + (f.QueryVariantId is { } id ? $" {id}" : "")
                    + (statement.QueryPlans.Count > 1 ? $" / Q{p!.Key.QueryPlanOrdinal}" : "")));
            }).ToArray();
            _offlineFactsModel = Model;
        }
        if (Selection?.Choice.QueryPlan is { } plan && Model != null)
        {
            var query = new PlanQueryFactsService().Read(Model, plan);
            ParameterFactsSummary = query.Parameters.Count == 0 ? "当前 QueryPlan 未采集参数；不能推断参数值或敏感性。"
                : $"当前 QueryPlan 采集 {query.Parameters.Count} 个参数；值不同本身不证明计划质量问题。";
            ParameterFacts = query.Parameters.SelectMany(p => new[]
            {
                new PlanWorkspaceFact(p.Name ?? "参数名未采集", p.DataType ?? "数据类型未采集"),
                new PlanWorkspaceFact("参数身份", p.IdentityState switch { PlanMetricState.Available => "唯一名称", PlanMetricState.Ambiguous => "同一查询内重名；不可比较", _ => "名称未采集；不可比较" }),
                new PlanWorkspaceFact("编译值", ParameterDisplay(p.CompiledValue)),
                new PlanWorkspaceFact("运行值", ParameterDisplay(p.RuntimeValue)),
                new PlanWorkspaceFact("比较", p.Comparison switch { ParameterComparison.Equal => "值相同", ParameterComparison.Different => "值不同（需性能证据验证）", _ => "不可比较（证据缺失或无效）" })
            }).ToArray();
            WaitFactsSummary = query.Waits.Count == 0 ? "当前 QueryPlan 未采集等待；缺失不等于零等待。"
                : "当前 QueryPlan 的采集等待；工作线程等待可能重叠，不表示耗时百分比或服务器整体等待。";
            WaitFacts = query.Waits.Select(w => new PlanWorkspaceFact(w.WaitType ?? "等待类型未采集",
                $"总等待 {MetricDisplay(w.TotalMilliseconds)} ms · 次数 {MetricDisplay(w.WaitCount)}")).ToArray();
        }
        if (Selection != null)
        {
            var current = _variantFacts.Where(f => f.Location.Statement == Selection.Choice.Statement.Key).ToArray();
            VariantRelationshipSummary = current.Length == 0 ? "当前语句未采集 PSP / OPPO 分发或变体证据。"
                : string.Join(Environment.NewLine, PlanVariantRelationshipIndex.Build(current).Relationships.Select(r => r.Summary));
            VariantFacts = current.SelectMany(f => new[]
            {
                new PlanWorkspaceFact("机制", f.FeatureDisplay), new PlanWorkspaceFact("条件", f.Requirements),
                new PlanWorkspaceFact("变体标识", f.QueryVariantId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "未采集／待确认"),
                new PlanWorkspaceFact("解释", "父分发计划与子变体不是相同性能比较层级；多个变体本身不代表退化。")
            }.Concat(f.Predicates.Select(p => new PlanWorkspaceFact(p.Kind,
                (p.Expression ?? "谓词表达式未采集") + (p.Kind == "predicate_range"
                    ? $" · 边界 [{p.LowBoundary ?? "未采集"}, {p.HighBoundary ?? "未采集"}]" : ""))))).ToArray();
        }
        foreach (var name in new[] { nameof(ParameterFacts), nameof(WaitFacts), nameof(VariantFacts), nameof(ParameterFactsSummary),
            nameof(WaitFactsSummary), nameof(VariantRelationshipSummary), nameof(VariantNavigationChoices), nameof(HasVariantNavigation), nameof(SelectedVariantNavigation) })
            OnPropertyChanged(name);
    }

    private static string ParameterDisplay(ParameterValue value) => value.State switch
    {
        ParameterValueState.Missing => "未采集",
        ParameterValueState.Null => "NULL（已采集）",
        ParameterValueState.Invalid => "无效／不支持比较" + (value.RawValue == null ? "" : " · 原始值 " + value.RawValue),
        _ => value.RawValue ?? "未采集"
    };
    private static string MetricDisplay(PlanMetric<decimal> metric) => metric.IsAvailable ? metric.Display()
        : metric.State == PlanMetricState.Missing ? "未采集" : "无效／不完整";
}
