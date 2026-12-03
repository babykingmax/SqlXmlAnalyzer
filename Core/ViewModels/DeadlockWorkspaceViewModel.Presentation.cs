using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace SqlXmlAnalyzer.Core.ViewModels;

public sealed partial class DeadlockWorkspaceViewModel
{
    private bool _initialSelectionPending;
    private string _sourceName = "尚未打开文件";
    public string SourceSummary => _sourceName + (SelectedEvent == null ? "" : " · " + SelectedEvent.DisplayName);

    public IReadOnlyList<DeadlockProcess> KnownVictims => Analysis == null ? [] :
        Analysis.Processes.Where(process => Analysis.Graph.VictimProcessIds.Contains(process.Id)).ToArray();
    public bool HasKnownVictims => KnownVictims.Count > 0;
    public string VictimSummary => Analysis == null ? "尚未完成事件分析。" :
        Analysis.Graph.VictimProcessIds.Count == 0 ? "未采集受害者证据；不推测受害者。" :
        $"受害者 {Analysis.Graph.VictimProcessIds.Count}；可定位 {KnownVictims.Count}。"
        + (KnownVictims.Count < Analysis.Graph.VictimProcessIds.Count ? " 部分受害者缺少对应进程。" : "");
    public string SelectionIdentity => SelectedRelation is { } relation ? relation.Kind + " · " + relation.Id :
        SourceTarget?.Process is { } process ? ProcessIdentity(process) :
        SourceTarget?.Resource is { } resource ? $"资源 ID {resource.Id} · 原始 ID {Present(resource.SourceId)} · {Present(resource.ObjectName)}" :
        SelectedPattern is { } pattern ? "诊断：" + pattern.TypeName : "尚未选择进程、资源或诊断。";
    internal static string Present(string? value) => string.IsNullOrWhiteSpace(value) ? "未采集" : value;
    internal static string ProcessIdentity(DeadlockProcess process) =>
        $"SPID {Present(process.Spid)} · ECID {Present(process.Ecid)} · 进程 ID {process.Id}";

    // Invoked only after the current graph is committed. A late render must not select
    // a victim from an older event, or replace a choice made while rendering.
    internal void FinishInitialSelection(XDocument document, DeadlockAnalysisOutput analysis)
    {
        if (_sourceChanged || !ReferenceEquals(SelectedEvent?.Document, document) || !ReferenceEquals(Analysis, analysis)) return;
        if (_initialSelectionPending)
        {
            _initialSelectionPending = false;
            if (SourceTarget == null && SelectedPattern == null && KnownVictims.FirstOrDefault() is { } victim)
                SelectProcess(victim);
        }
        OnPropertyChanged(nameof(SourceTarget));
    }

    protected override void OnPropertyChanged(string? propertyName = null)
    {
        if (propertyName == nameof(Analysis)) RefreshRelations();
        base.OnPropertyChanged(propertyName);
        if (propertyName is nameof(Context) or nameof(SelectedEvent)) base.OnPropertyChanged(nameof(SourceSummary));
        if (propertyName == nameof(Analysis))
        {
            base.OnPropertyChanged(nameof(KnownVictims));
            base.OnPropertyChanged(nameof(HasKnownVictims));
            base.OnPropertyChanged(nameof(VictimSummary));
        }
        if (propertyName is nameof(SourceTarget) or nameof(Analysis))
        {
            base.OnPropertyChanged(nameof(RelatedRelations));
            base.OnPropertyChanged(nameof(SelectedRelation));
            base.OnPropertyChanged(nameof(RelationStatus));
        }
        if (propertyName is nameof(SourceTarget) or nameof(SelectedPattern) or nameof(Analysis))
        {
            base.OnPropertyChanged(nameof(SelectionIdentity));
            NotifyEvidencePresentation();
        }
    }
}
