using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Xml.Linq;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Services;

namespace SqlXmlAnalyzer;

public partial class PlanGraphControl
{
    private CancellationTokenSource? _pageCancellation;
    private long _pageRevision;
    private long _graphRevision;
    private CancellationToken _graphToken;
    public IReadOnlyList<PlanNodeViewModel> AllNodes => _masterNodes;
    public string PageDescription { get; private set; } = "未采集算子";
    // Compatibility for callers of the former page API. UI navigation is now relational.
    public bool CanPreviousPage => CanNavigateBack;
    public bool CanNextPage => CurrentSlice?.Boundaries.Any(boundary => boundary.Reason != PlanGraphBoundaryReason.Parent) == true;
    public Task PendingPage { get; private set; } = Task.CompletedTask;

    internal PlanGraphLoadUiActionOptions CaptureLoadOptions(IReadOnlyList<XElement> operators,
        Core.Rules.PlanDiagnosticReport? diagnostics, IReadOnlyList<Core.Models.MissingIndexSuggestion> indexes, CancellationToken token) => new()
    {
        Operators = operators, Diagnostics = diagnostics, MissingIndexes = indexes, CancellationToken = token,
        InitialLayout = LayoutMode, InitialColor = ColorMode, InitialView = (DiagramViewMode)CmbViewMode.SelectedIndex,
        InitialLinkMetric = LinkMetric, ResidualIoThreshold = ResidualIOThreshold, ResidualIoMinRowsRead = ResidualIOMinRowsRead
    };

    internal async Task ApplyPreparedAsync(XDocument document, XNamespace ns, PlanGraphLoadUiActionResult result, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        InvalidateGraph();
        long revision = _graphRevision;
        _graphToken = token;
        _currentDoc = document;
        _currentNs = ns;
        _masterNodes = result.MasterNodes.ToList();
        _masterConnections = result.MasterConnections.ToList();
        ApplyAutomaticViewMode();
        ModeUiActionService.ApplyViewMode(CmbViewMode.SelectedIndex, _masterNodes);
        ReapplyColorMode();
        ReapplyLinkMetric();
        InitializeGraphNavigation(asynchronous: true);
        OnPropertyChanged(nameof(AllNodes));
        EmptyHint.Text = "当前选择未采集可显示的算子；空图不构成健康结论。";
        ShowEmptyHint(!result.HasGraph);
        await WaitForPendingPageAsync(token);
        token.ThrowIfCancellationRequested();
        if (revision != _graphRevision) throw new OperationCanceledException("计划图已被替换。", token);
        _graphToken = CancellationToken.None;
    }

    internal async Task WaitForPendingPageAsync(CancellationToken token)
    {
        long revision = _graphRevision;
        while (true)
        {
            var pending = PendingPage;
            try { await pending; }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && revision == _graphRevision
                && !ReferenceEquals(pending, PendingPage)) { continue; }
            token.ThrowIfCancellationRequested();
            if (revision != _graphRevision) throw new OperationCanceledException("计划图已被替换。", token);
            if (ReferenceEquals(pending, PendingPage)) return;
        }
    }

    private void InvalidateGraph()
    {
        _graphRevision++;
        _viewportIntentRevision++;
        _fitPending = false;
        _pendingViewportNode = null;
        _pendingRestoreViewport = null;
        _pageIsCommitting = false;
        _keepViewportOnPageCommit = false;
        _searchIndex = -1;
        SearchResultText.Text = "";
        _graphToken = CancellationToken.None;
        _navigation.Reset(null);
        OverviewSnapshot = null;
        CurrentSlice = null;
        if (Overview != null) Overview.Snapshot = null;
        InvalidatePage();
        PendingPage = Task.CompletedTask;
    }

    private void InvalidatePage()
    {
        _pageRevision++;
        _pageCancellation?.Cancel();
        _pageCancellation?.Dispose();
        _pageCancellation = null;
    }

    private async Task ShowSliceAsync(PlanOperatorKey root, CancellationToken token)
    {
        InvalidatePage();
        long revision = _pageRevision;
        long graphRevision = _graphRevision;
        _pageIsCommitting = true;
        _pageCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pageToken = _pageCancellation.Token;
        try
        {
            var slice = CreateReadingSlice(root);
            var visible = slice.Keys.Select(key => _nodesByKey[key]).ToArray();
            var edges = SliceConnections(slice);
            var selected = SelectedNode;
            var included = visible.ToHashSet();
            var includedEdges = edges.ToHashSet();
            var order = visible.Select((node, index) => (node, index)).ToDictionary(pair => pair.node, pair => pair.index);
            foreach (var edge in Connections.Where(edge => !includedEdges.Contains(edge)).ToArray()) Connections.Remove(edge);
            foreach (var node in Nodes.Where(node => !included.Contains(node)).ToArray()) Nodes.Remove(node);
            // Add only the explicit target immediately. Never publish thousands of cards.
            // Surviving containers (especially a focused fold button) keep their identity.
            if (selected != null && included.Contains(selected) && !Nodes.Contains(selected)) InsertSliceNode(selected, order);
            if (selected != null) SelectedNode = selected;
            var elements = visible.Where(node => node.RawElement != null).Select(node => node.RawElement!).ToArray();
            var ns = _currentNs!;
            var direction = LayoutMode == PlanLayoutMode.Horizontal ? PlanGraphLayoutDirection.Horizontal : PlanGraphLayoutDirection.Vertical;
            var metrics = SliceMetrics(slice);
            var positions = await Task.Run(() => new PlanGraphLayoutService().CalculateLayout(elements, ns, null, direction, metrics), pageToken);
            pageToken.ThrowIfCancellationRequested();
            if (revision != _pageRevision || graphRevision != _graphRevision) throw new OperationCanceledException(pageToken);
            ApplySliceState(slice, visible, edges, positions);
            await UiBatchScheduler.ApplyAsync(visible.Where(node => !Nodes.Contains(node)).ToArray(), node => InsertSliceNode(node, order),
                pageToken, () => revision == _pageRevision && graphRevision == _graphRevision);
            await UiBatchScheduler.ApplyAsync(edges.Where(edge => !Connections.Contains(edge)).ToArray(), Connections.Add, pageToken,
                () => revision == _pageRevision && graphRevision == _graphRevision);
            if (revision != _pageRevision || graphRevision != _graphRevision) throw new OperationCanceledException(pageToken);
            CompletePageViewport(SelectedNode ?? visible.FirstOrDefault());
        }
        catch (OperationCanceledException)
        {
            // Only the owning canceled request may clear its partial cards.
            // A superseded request must never clear a newer branch/source.
            if (revision == _pageRevision && graphRevision == _graphRevision && token.IsCancellationRequested)
            {
                Nodes.Clear();
                Connections.Clear();
                SelectedNode = null;
            }
            throw;
        }
        finally
        {
            if (revision == _pageRevision) _pageIsCommitting = false;
        }
    }

    private void InsertSliceNode(PlanNodeViewModel node, IReadOnlyDictionary<PlanNodeViewModel, int> order)
    {
        int index = 0;
        while (index < Nodes.Count && order[Nodes[index]] < order[node]) index++;
        Nodes.Insert(index, node);
    }

    /// <summary>Legacy ordinal entry point, now opens that operator's connected branch.</summary>
    public Task NavigatePageAsync(int index)
    {
        if (_masterNodes.Count == 0) return Task.CompletedTask;
        var target = _masterNodes[Math.Clamp(index, 0, _masterNodes.Count - 1)];
        return target.Identity == null ? Task.CompletedTask : NavigateBranchAsync(target.Identity, target.Identity);
    }

    private async Task ObserveNavigationAsync(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception exception) { WorkspaceAccessibility.Report(exception, "GraphBranch", this); }
    }
}
