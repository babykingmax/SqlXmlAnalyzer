using System;
using System.Collections.Generic;
using System.Linq;

namespace SqlXmlAnalyzer.Core.ViewModels;

// A view projection over existing graph facts; it never pairs raw owners and waiters.
public sealed class DeadlockRelationRow
{
    internal DeadlockAnalysisOutput Analysis { get; }
    internal DeadlockEvidence Evidence { get; }
    public string Id { get; }
    public string Kind { get; }
    public DeadlockProcess? Waiter { get; }
    public DeadlockProcess? Owner { get; }
    public LockResource? Resource { get; }
    public string WaiterIdentity => Waiter == null ? "此关系未提供等待者" : DeadlockWorkspaceViewModel.ProcessIdentity(Waiter);
    public string OwnerIdentity => Owner == null ? "此关系未提供持有者" : DeadlockWorkspaceViewModel.ProcessIdentity(Owner);
    public string ResourceIdentity => Resource == null ? "未采集对应资源" :
        $"{DeadlockWorkspaceViewModel.Present(Resource.ObjectName)} · 原始 ID {DeadlockWorkspaceViewModel.Present(Resource.SourceId)} · 资源 ID {Resource.Id}";
    public string Modes { get; }
    public string Summary => $"{Kind} · {Id}\n等待：{WaiterIdentity}\n持有：{OwnerIdentity}\n{Modes}\n{ResourceIdentity}";
    public bool CanOpenWaiter => Waiter != null;
    public bool CanOpenOwner => Owner != null;
    public bool CanOpenResource => Resource != null;

    internal DeadlockRelationRow(DeadlockAnalysisOutput analysis, WaitForEdge edge)
    {
        Analysis = analysis; Id = edge.EdgeId; Kind = "等待依赖（EdgeId）";
        Waiter = analysis.Processes.SingleOrDefault(p => p.Id == edge.FromProcessId);
        Owner = analysis.Processes.SingleOrDefault(p => p.Id == edge.ToProcessId);
        Resource = edge.Resource;
        Modes = $"请求 {DeadlockWorkspaceViewModel.Present(edge.RequestedMode)} / 持有 {DeadlockWorkspaceViewModel.Present(edge.HeldMode)}";
        Evidence = new("等待依赖", Id, ResourceId: Resource.Id, EdgeId: Id, Source: Resource.Source);
    }

    internal DeadlockRelationRow(DeadlockAnalysisOutput analysis, DeadlockResourceLink link)
    {
        Analysis = analysis; Id = link.LinkId; Kind = link.IsWaiter ? "原始等待链接（LinkId）" : "原始持有链接（LinkId）";
        var process = analysis.Processes.SingleOrDefault(p => p.Id == link.ProcessId);
        if (link.IsWaiter) Waiter = process; else Owner = process;
        Resource = analysis.Resources.SingleOrDefault(r => r.Id == link.ResourceId);
        Modes = $"模式 {DeadlockWorkspaceViewModel.Present(link.Mode)} · 请求类型 {DeadlockWorkspaceViewModel.Present(link.RequestType)}";
        Evidence = new("原始链接", Id, ProcessId: link.ProcessId, ResourceId: link.ResourceId, EdgeId: Id, Source: link.Source);
    }
}

public sealed partial class DeadlockWorkspaceViewModel
{
    private IReadOnlyList<DeadlockRelationRow> _relations = Array.Empty<DeadlockRelationRow>();
    public IReadOnlyList<DeadlockRelationRow> RelatedRelations => SourceTarget == null ? [] : _relations.Where(row =>
        (SourceTarget.Resource != null && ReferenceEquals(row.Resource, SourceTarget.Resource)) ||
        (SourceTarget.Process != null && (ReferenceEquals(row.Waiter, SourceTarget.Process) || ReferenceEquals(row.Owner, SourceTarget.Process)))).ToArray();
    public string RelationStatus => Analysis == null ? "等待当前事件分析。" : SourceTarget == null ? "选择进程或资源以查看关系。" :
        RelatedRelations.Count == 0 ? "没有可定位的关系；请核对原始 XML 和数据完整性提示。" : "等待依赖来自已有等待图；原始链接不补配另一端。";
    public DeadlockRelationRow? SelectedRelation
    {
        get => _relations.FirstOrDefault(row => row.Id == SourceTarget?.EdgeId);
        set { if (value != null && !ReferenceEquals(value, SelectedRelation)) SelectRelation(value); }
    }

    internal void SelectRelation(DeadlockRelationRow row)
    {
        // Ignore stale UI callbacks without destroying the current event or its evidence.
        if (!ReferenceEquals(row.Analysis, Analysis) || !_relations.Contains(row)) return;
        Execute(() => SelectManualTarget(row.Evidence));
    }

    internal Action? CaptureLinkSelection(string linkId)
    {
        var row = _relations.FirstOrDefault(r => r.Id == linkId);
        return row == null ? null : () => SelectRelation(row);
    }

    internal void OpenRelationEndpoint(DeadlockRelationRow row, string endpoint)
    {
        if (!ReferenceEquals(row.Analysis, Analysis) || !_relations.Contains(row)) return;
        if (endpoint == "Waiter" && row.Waiter != null) SelectProcess(row.Waiter);
        else if (endpoint == "Owner" && row.Owner != null) SelectProcess(row.Owner);
        else if (endpoint == "Resource" && row.Resource != null) SelectResource(row.Resource);
    }

    private void RefreshRelations() => _relations = Analysis == null ? [] :
        Analysis.Graph.Edges.Select(edge => new DeadlockRelationRow(Analysis, edge))
            .Concat(Analysis.Graph.ResourceLinks.Select(link => new DeadlockRelationRow(Analysis, link))).ToArray();
}
