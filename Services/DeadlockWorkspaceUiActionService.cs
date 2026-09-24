using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.ViewModels;

namespace SqlXmlAnalyzer.Services;

internal sealed class DeadlockWorkspaceUiActionService
{
    private readonly MainViewModel _model;
    private readonly Views.DeadlockWorkspaceView _view;
    private readonly DeadlockGraphUiState _graph;
    private readonly Core.Services.DeadlockSelectionDetailService _details = new();
    private bool _updating;
    public DeadlockWorkspaceUiActionService(MainViewModel model, Views.DeadlockWorkspaceView view, DeadlockGraphUiState graph)
    {
        _model = model; _view = view; _graph = graph;
        model.DeadlockWorkspace.PropertyChanged += Changed;
        view.LocateSelectionRequested += (_, _) => LocateSelection();
        view.LaqEvidenceRequested += (_, _) => ImportLaqEvidence();
    }

    private void ImportLaqEvidence()
    {
        if (_model.DeadlockWorkspace.Analysis == null)
        {
            Logger.Warning("LAQ 配置导入被拒绝：当前没有已分析的死锁事件。");
            MessageBox.Show("请先打开并分析一个死锁事件。", "LAQ 配置证据");
            return;
        }
        string? path = new Core.Services.WpfFileDialogService().ShowOpenFile(new(
            "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*", "导入 LAQ 数据库配置快照", ".json"));
        if (path == null) return;
        try
        {
            Logger.Debug("LAQ 配置证据导入开始。");
            var evidence = LaqDatabaseEvidenceReader.ReadFile(path);
            var updated = _model.DeadlockWorkspace.ApplyLaqDatabaseEvidence(evidence);
            _model.CurrentDeadlockAnalysis = updated;
            _view.PatternsListBox.ItemsSource = updated.Patterns;
            _model.DeadlockPatternText = _model.DeadlockWorkspace.Status;
            Logger.Debug($"LAQ 配置证据导入完成；数据库数={evidence.Count}，进程数={updated.LaqAssessments.Count}。");
        }
        catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException
            or System.IO.IOException or UnauthorizedAccessException)
        {
            string reason = error switch
            {
                UnauthorizedAccessException => "PERMISSION_DENIED",
                System.Text.Json.JsonException => "INVALID_JSON",
                InvalidDataException => "INVALID_EVIDENCE",
                _ => "FILE_READ_FAILED"
            };
            Logger.Event(LogLevel.Error, "LAQ_EVIDENCE_IMPORT_FAILED",
                $"LAQ 配置证据导入失败；原因={reason}；异常类型={error.GetType().Name}。");
            MessageBox.Show(error.Message, "LAQ 配置证据");
        }
    }

    private void LocateSelection()
    {
        var target = _model.DeadlockWorkspace.SourceTarget;
        string? key = target?.Process is { } process ? "proc_id_" + process.Id :
            target?.Resource is { } resource ? "res_single_" + _model.DeadlockWorkspace.Analysis!.Resources.IndexOf(resource) : null;
        if (key == null || !_graph.NodeElements.TryGetValue(key, out var node) || !_graph.NodePositions.TryGetValue(key, out var position)) return;
        double scale = _view.ScaleTransform.ScaleX;
        _view.TranslateTransform.X = _view.CanvasBorder.ActualWidth / 2 - (position.X + node.Width / 2) * scale;
        _view.TranslateTransform.Y = _view.CanvasBorder.ActualHeight / 2 - (position.Y + node.Height / 2) * scale;
    }
    private void Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (_updating) return;
        _updating = true;
        _model.DeadlockWorkspace.IsSynchronizingView = true;
        try
        {
            if (e.PropertyName == nameof(DeadlockWorkspaceViewModel.Analysis) && _model.DeadlockWorkspace.Analysis == null)
            {
                ClearVisuals();
            }
            if (e.PropertyName != nameof(DeadlockWorkspaceViewModel.SourceTarget)) return;
            foreach (var node in _graph.NodeElements.Values) node.Effect = null;
            foreach (var edge in _graph.ArrowCache.Values) edge.Line.Effect = null;
            var target = _model.DeadlockWorkspace.SourceTarget;
            _view.ProcessesList.SelectedItem = target?.Process;
            _view.ResourcesList.SelectedItem = target?.Resource;
            if (target == null) return;
            if (_model.DeadlockWorkspace.SelectedEvidence != null && _model.DeadlockWorkspace.SelectedPattern is { } pattern)
                _model.DeadlockPatternText = _details.BuildPatternDetail(pattern);
            else if (_model.DeadlockWorkspace.SelectedRelation is { } relation) _model.DeadlockPatternText = relation.Summary;
            else if (target.Process != null) _model.DeadlockPatternText = _details.BuildProcessDetail(target.Process);
            else if (target.Resource != null) _model.DeadlockPatternText = _details.BuildResourceDetail(target.Resource);
            if (target.Process != null)
            {
                Highlight("proc_id_" + target.Process.Id); _view.ProcessesList.ScrollIntoView(target.Process);
            }
            foreach (string processId in target.ProcessIds) Highlight("proc_id_" + processId);
            if (target.Resource != null)
            {
                int index = _model.DeadlockWorkspace.Analysis!.Resources.IndexOf(target.Resource);
                Highlight("res_single_" + index); _view.ResourcesList.ScrollIntoView(target.Resource);
            }
            foreach (var edge in _graph.EdgesForDrawing.Where(edge => target.LinkIds.Contains(edge.EvidenceId)))
                if (_graph.ArrowCache.TryGetValue(edge.Key, out var drawing)) drawing.Line.Effect = HighlightEffect();
        }
        catch (Exception exception) { ClearVisuals(); _model.DeadlockWorkspace.ReportFailure(exception); }
        finally { _model.DeadlockWorkspace.IsSynchronizingView = false; _updating = false; }
    }
    private void ClearVisuals()
    {
        _model.CurrentDeadlockDoc = null; _model.CurrentDeadlockAnalysis = null; _model.DeadlockPatternText = "";
        if (_view.Playback.DataContext is ViewModels.DeadlockPlaybackViewModel playback) playback.IsPlaying = false;
        _view.Playback.DataContext = null;
        _view.ProcessesList.ItemsSource = null; _view.ResourcesList.ItemsSource = null; _view.PatternsListBox.ItemsSource = null;
        _view.GraphCanvas.Children.Clear(); _graph.NodeElements.Clear(); _graph.NodePositions.Clear();
        _graph.EdgesForDrawing.Clear(); _graph.ArrowCache.Clear(); _graph.StepBadges.Clear(); _graph.ResourceGroupDetails.Clear();
    }
    private void Highlight(string key)
    {
        if (_graph.NodeElements.TryGetValue(key, out var node)) node.Effect = HighlightEffect();
    }
    private static DropShadowEffect HighlightEffect() => new() { Color = Colors.DeepSkyBlue, BlurRadius = 18, ShadowDepth = 0, Opacity = 1 };
}
