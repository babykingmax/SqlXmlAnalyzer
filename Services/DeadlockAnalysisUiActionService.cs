using System;
using System.Collections.Generic;
using System.Windows.Controls;
using SqlXmlAnalyzer.Core.Parsers;
using SqlXmlAnalyzer.ViewModels;
using System.Threading;
using System.Threading.Tasks;

namespace SqlXmlAnalyzer.Services
{
    internal sealed record DeadlockAnalysisUiResult(
        DeadlockTimelineParser.ParsedDeadlock Timeline,
        DeadlockPlaybackViewModel PlaybackViewModel,
        string StatusText);

    internal sealed class DeadlockAnalysisUiActionService
    {
        private readonly Core.ViewModels.MainViewModel _viewModel;
        private readonly ListBox _processesList;
        private readonly ListBox _resourcesList;
        private readonly ListBox _patternsList;
        private readonly Canvas _graphCanvas;
        private readonly Control _playbackControl;
        private readonly TabControl _mainTabControl;
        private readonly Action<DeadlockGraph> _drawGraph;
        private readonly Func<DeadlockGraph, CancellationToken, Task>? _drawGraphAsync;
        private readonly EventHandler _playbackStepChangedHandler;
        private readonly Dictionary<Core.Services.DeadlockPlaybackEdgeKey, Border> _stepBadges;

        public DeadlockAnalysisUiActionService(
            Core.ViewModels.MainViewModel viewModel,
            ListBox processesList,
            ListBox resourcesList,
            ListBox patternsList,
            Canvas graphCanvas,
            Control playbackControl,
            TabControl mainTabControl,
            Action<DeadlockGraph> drawGraph,
            EventHandler playbackStepChangedHandler,
            Dictionary<Core.Services.DeadlockPlaybackEdgeKey, Border> stepBadges,
            Func<DeadlockGraph, CancellationToken, Task>? drawGraphAsync = null)
        {
            _drawGraphAsync = drawGraphAsync;
            _viewModel = viewModel
                ?? throw new ArgumentNullException(nameof(viewModel));
            _processesList = processesList
                ?? throw new ArgumentNullException(nameof(processesList));
            _resourcesList = resourcesList
                ?? throw new ArgumentNullException(nameof(resourcesList));
            _patternsList = patternsList
                ?? throw new ArgumentNullException(nameof(patternsList));
            _graphCanvas = graphCanvas
                ?? throw new ArgumentNullException(nameof(graphCanvas));
            _playbackControl = playbackControl
                ?? throw new ArgumentNullException(nameof(playbackControl));
            _mainTabControl = mainTabControl
                ?? throw new ArgumentNullException(nameof(mainTabControl));
            _drawGraph = drawGraph
                ?? throw new ArgumentNullException(nameof(drawGraph));
            _playbackStepChangedHandler = playbackStepChangedHandler
                ?? throw new ArgumentNullException(nameof(playbackStepChangedHandler));
            _stepBadges = stepBadges
                ?? throw new ArgumentNullException(nameof(stepBadges));
        }

        public async Task<DeadlockAnalysisUiResult> ApplyAsync(Core.Services.DeadlockDocumentResult documentResult, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var result = Apply(documentResult, _drawGraphAsync == null);
            if (_drawGraphAsync != null) await _drawGraphAsync(documentResult.Analysis.Graph, token);
            token.ThrowIfCancellationRequested();
            _viewModel.DeadlockWorkspace.FinishInitialSelection(documentResult.Document, documentResult.Analysis);
            return result;
        }

        public DeadlockAnalysisUiResult Apply(Core.Services.DeadlockDocumentResult documentResult, bool drawGraph = true)
        {
            ArgumentNullException.ThrowIfNull(documentResult);

            Core.DeadlockAnalysisOutput analysis = documentResult.Analysis;
            if (!_viewModel.DeadlockWorkspace.Complete(documentResult.Document, analysis))
                throw new System.IO.InvalidDataException("死锁分析结果已失效，请重新选择事件。");
            _viewModel.CurrentDeadlockDoc = documentResult.Document;
            _viewModel.CurrentDeadlockAnalysis = analysis;
            _viewModel.ActivateWorkspace(Core.ViewModels.WorkspaceMode.Deadlock);
            _processesList.ItemsSource = analysis.Processes;
            _resourcesList.ItemsSource = analysis.Resources;
            _patternsList.ItemsSource = analysis.Patterns;
            _viewModel.DeadlockPatternText = _viewModel.DeadlockWorkspace.Status + Environment.NewLine + _viewModel.DeadlockWorkspace.Nature;

            var playbackViewModel = new DeadlockPlaybackViewModel(analysis.Timeline);
            playbackViewModel.StepChanged += _playbackStepChangedHandler;
            _playbackControl.DataContext = playbackViewModel;

            foreach (Border badge in _stepBadges.Values)
            {
                _graphCanvas.Children.Remove(badge);
            }

            _stepBadges.Clear();
            if (drawGraph)
            {
                _drawGraph(analysis.Graph);
                _viewModel.DeadlockWorkspace.FinishInitialSelection(documentResult.Document, analysis);
            }
            _mainTabControl.SelectedIndex = 0;

            foreach (string warning in analysis.Warnings)
            {
                Logger.Warning(warning);
            }

            string statusText = analysis.Warnings.Count == 0
                ? "死锁分析完成"
                : $"死锁分析完成（{analysis.Warnings.Count} 条警告）";

            return new DeadlockAnalysisUiResult(
                analysis.Timeline,
                playbackViewModel,
                statusText);
        }
    }
}
