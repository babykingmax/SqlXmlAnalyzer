using System.Collections.Immutable;
using System.Windows;
using System.Xml.Linq;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Services;

namespace SqlXmlAnalyzer;

public partial class PlanGraphControl
{
    private static readonly PlanGraphSliceService SliceService = new();
    private readonly PlanGraphNavigationState _navigation = new();
    private Dictionary<PlanOperatorKey, PlanNodeViewModel> _nodesByKey = new();
    private ImmutableHashSet<PlanOperatorKey> _temporaryExpanded = ImmutableHashSet<PlanOperatorKey>.Empty;
    private PlanGraphViewport? _pendingRestoreViewport;
    private bool _openBranchAtOriginalSize;
    private double _branchEntryZoom = 1;
    private bool _isOverview;
    private PlanLayoutMode _snapshotLayout;
    private IReadOnlyList<BranchNavigationItem> _boundaryItems = Array.Empty<BranchNavigationItem>();

    public PlanGraphSnapshot? OverviewSnapshot { get; private set; }
    public PlanGraphSlice? CurrentSlice { get; private set; }
    public bool IsOverview => _isOverview;
    public bool IsBranch => !_isOverview;
    public bool CanNavigateBack => _navigation.CanGoBack;
    public IReadOnlyList<PlanOperatorKey> BranchAncestors { get; private set; } = ImmutableArray<PlanOperatorKey>.Empty;
    public string BreadcrumbDescription { get; private set; } = "未采集算子";
    public string BranchDescription => CurrentSlice == null ? "未加载分支"
        : $"Node {CurrentSlice.Root.NodeId} · {CurrentSlice.Keys.Length} 个算子 · 另有 {CurrentSlice.HiddenDescendantCount} 个后代";

    private void InitializeGraphNavigation(bool asynchronous = false)
    {
        _nodesByKey = _masterNodes.Where(node => node.Identity != null).ToDictionary(node => node.Identity!);
        foreach (var node in _masterNodes) node.CompactNode = CompactNodes;
        var queryPlan = _masterNodes.FirstOrDefault(node => node.Identity != null)?.Identity?.QueryPlan;
        OverviewSnapshot = CaptureOverviewSnapshot(queryPlan);
        Overview.Snapshot = OverviewSnapshot;
        _snapshotLayout = LayoutMode;
        _temporaryExpanded = ImmutableHashSet<PlanOperatorKey>.Empty;
        _isOverview = false;
        Nodes.Clear();
        Connections.Clear();
        if (OverviewSnapshot.Roots.IsEmpty)
        {
            SelectedNode = null;
            _navigation.Reset(null);
            NotifyNavigation();
            return;
        }
        var root = OverviewSnapshot.Roots[0];
        var entry = new PlanGraphNavigationEntry(PlanGraphReadingMode.Branch, root, root,
            new(1, 0, 0), _temporaryExpanded, ShowWholePlan: OverviewSnapshot.Nodes.Length <= PlanGraphSliceService.MaximumVisibleNodes);
        _navigation.Reset(entry);
        SelectedNode = _nodesByKey[root];
        QueueOriginalSizeBranch();
        if (asynchronous) PendingPage = ShowSliceAsync(root, _graphToken);
        else CommitSliceSynchronously(root);
        NotifyNavigation();
    }

    private PlanGraphSnapshot CaptureOverviewSnapshot(PlanQueryPlanKey? queryPlan)
    {
        var scope = _masterNodes.Where(node => node.Identity?.QueryPlan == queryPlan && node.Identity != null).ToArray();
        var included = scope.Select(node => node.Identity!).ToHashSet();
        var parents = _masterConnections.Where(edge => edge.Source?.Identity is { } child && included.Contains(child)
                && edge.Target?.Identity is { } parent && included.Contains(parent))
            .ToDictionary(edge => edge.Source!.Identity!, edge => edge.Target!.Identity!);
        var elements = scope.Where(node => node.RawElement != null).Select(node => node.RawElement!).ToArray();
        var positions = _currentNs == null ? new Dictionary<XElement, PlanGraphLayoutPosition>()
            : new PlanGraphLayoutService().CalculateLayout(elements, _currentNs, null,
                LayoutMode == PlanLayoutMode.Horizontal ? PlanGraphLayoutDirection.Horizontal : PlanGraphLayoutDirection.Vertical, CardMetrics)
                .ToDictionary(position => position.Element);
        // Copy values into the complete snapshot before branch layout changes live card positions.
        return new PlanGraphSnapshot(scope.Select(node =>
        {
            var position = node.RawElement != null && positions.TryGetValue(node.RawElement, out var found) ? found : null;
            return new PlanGraphSnapshotNode(node.Identity!, parents.GetValueOrDefault(node.Identity!), node.PhysicalOp,
                node.ObjectDisplay, position?.X ?? node.Location.X, position?.Y ?? node.Location.Y, node.DiagnosticCount);
        }), CardMetrics);
    }

    private PlanGraphSlice CreateReadingSlice(PlanOperatorKey root) => SliceService.Create(
        OverviewSnapshot!, root, CollapsedKeys(), _temporaryExpanded, _navigation.Current?.ShowWholePlan == true);

    private PlanGraphCardMetrics SliceMetrics(PlanGraphSlice slice) => slice.Boundaries.Any(boundary => boundary.Reason != PlanGraphBoundaryReason.Parent)
        ? CardMetrics with { Height = CardMetrics.Height + PlanGraphNodeMetrics.BoundaryHeight } : CardMetrics;

    private HashSet<PlanOperatorKey> CollapsedKeys() => _masterNodes.Where(node => node.IsCollapsed && node.Identity != null)
        .Select(node => node.Identity!).ToHashSet();

    private ConnectionViewModel[] SliceConnections(PlanGraphSlice slice)
    {
        var included = slice.Keys.ToHashSet();
        return _masterConnections.Where(edge => edge.Source?.Identity is { } child && included.Contains(child)
            && edge.Target?.Identity is { } parent && included.Contains(parent)
            && OverviewSnapshot!.ByKey[child].Parent == parent).ToArray();
    }

    private void ApplySliceState(PlanGraphSlice slice, IReadOnlyList<PlanNodeViewModel> visible,
        IReadOnlyList<ConnectionViewModel> edges, IReadOnlyList<PlanGraphLayoutPosition> positions)
    {
        var included = visible.ToHashSet();
        foreach (var node in _masterNodes) node.IsVisible = included.Contains(node);
        var edgeSet = edges.ToHashSet();
        foreach (var edge in _masterConnections) { edge.IsVisible = edgeSet.Contains(edge); edge.LayoutMode = LayoutMode; }
        var byElement = visible.Where(node => node.RawElement != null).ToDictionary(node => node.RawElement!);
        foreach (var position in positions) byElement[position.Element].Location = new Point(position.X, position.Y);
        ApplyReadingRange(slice);
    }

    private void ApplyReadingRange(PlanGraphSlice slice)
    {
        CurrentSlice = slice;
        var hidden = slice.Boundaries.Where(boundary => boundary.Reason != PlanGraphBoundaryReason.Parent)
            .GroupBy(boundary => boundary.VisibleKey).ToDictionary(group => group.Key, group => group.Sum(boundary => boundary.HiddenNodeCount));
        foreach (var node in _masterNodes)
            node.HiddenInputNodes = node.Identity == null ? 0 : hidden.GetValueOrDefault(node.Identity);
        Overview.ReadingKeys = slice.Keys.ToHashSet();
        Overview.CollapsedKeys = CollapsedKeys();
        RefreshPageContext();
    }

    private void CommitSliceSynchronously(PlanOperatorKey root)
    {
        var slice = CreateReadingSlice(root);
        var visible = slice.Keys.Select(key => _nodesByKey[key]).ToArray();
        var edges = SliceConnections(slice);
        var positions = new PlanGraphLayoutService().CalculateLayout(visible.Where(node => node.RawElement != null)
                .Select(node => node.RawElement!).ToArray(), _currentNs!, null,
            LayoutMode == PlanLayoutMode.Horizontal ? PlanGraphLayoutDirection.Horizontal : PlanGraphLayoutDirection.Vertical, SliceMetrics(slice));
        var selected = SelectedNode;
        Nodes.Clear();
        Connections.Clear();
        ApplySliceState(slice, visible, edges, positions);
        foreach (var node in visible) Nodes.Add(node);
        foreach (var edge in edges) Connections.Add(edge);
        SelectedNode = selected;
        CompletePageViewport(selected ?? visible.FirstOrDefault());
    }

    private void NavigateToOperator(PlanOperatorKey key)
    {
        if (!_nodesByKey.TryGetValue(key, out var node)) throw new System.IO.InvalidDataException("证据节点不在当前图范围内。");
        if (IsBranch && Nodes.Contains(node) && node.IsVisible)
        {
            SelectedNode = node;
            CenterNode(node);
            return;
        }
        _ = ObserveNavigationAsync(NavigateBranchAsync(key, key));
    }

    private Task NavigateBranchAsync(PlanOperatorKey root, PlanOperatorKey? selection, double entryZoom = 1)
    {
        var current = CaptureNavigationEntry();
        if (OverviewSnapshot == null || !OverviewSnapshot.ByKey.ContainsKey(root))
        {
            CurrentSlice = null;
            OverviewSnapshot = CaptureOverviewSnapshot(root.QueryPlan);
            Overview.Snapshot = OverviewSnapshot;
        }
        _temporaryExpanded = SliceService.AncestorsToReveal(OverviewSnapshot, root, CollapsedKeys());
        var next = new PlanGraphNavigationEntry(PlanGraphReadingMode.Branch, root, selection,
            new(entryZoom, 0, 0), _temporaryExpanded);
        if (_navigation.Current != null) _navigation.Navigate(current, next);
        else _navigation.Reset(next);
        _isOverview = false;
        SelectedNode = selection != null ? _nodesByKey.GetValueOrDefault(selection) : null;
        QueueOriginalSizeBranch(entryZoom);
        PendingPage = ShowSliceAsync(root, _graphToken);
        NotifyNavigation();
        return ObserveNavigationAsync(PendingPage);
    }

    public Task ReadSelectedBranchAsync()
    {
        var root = SelectedNode?.Identity ?? CurrentSlice?.Root ?? OverviewSnapshot?.Roots.FirstOrDefault();
        return root == null ? Task.CompletedTask : NavigateBranchAsync(root, root);
    }

    public async Task ReadAncestorAsync(PlanOperatorKey ancestor)
    {
        if (!BranchAncestors.Contains(ancestor))
            throw new InvalidOperationException("该算子不属于当前分支的上游路径。");
        await NavigateBranchAsync(ancestor, ancestor);
    }

    internal static ImmutableArray<PlanOperatorKey> BuildAncestorPath(PlanGraphSnapshot? snapshot, PlanOperatorKey? root)
    {
        if (snapshot == null || root == null || !snapshot.ByKey.TryGetValue(root, out var node))
            return ImmutableArray<PlanOperatorKey>.Empty;
        var ancestors = new List<PlanOperatorKey>();
        // Snapshot validation already guarantees a forest. Keep deep chains off
        // the call stack and retain full identity when SQL Server repeats NodeId.
        while (node.Parent is { } parent && snapshot.ByKey.TryGetValue(parent, out node!)) ancestors.Add(parent);
        ancestors.Reverse();
        return ancestors.ToImmutableArray();
    }

    public void ShowOverview()
    {
        if (OverviewSnapshot == null || IsOverview) return;
        var current = CaptureNavigationEntry();
        _navigation.Navigate(current, current with { Mode = PlanGraphReadingMode.Overview, Viewport = Overview.Viewport });
        InvalidatePage();
        _pageIsCommitting = false;
        PendingPage = Task.CompletedTask;
        PreserveUserViewport();
        _isOverview = true;
        Overview.Selection = SelectedNode?.Identity;
        Overview.CollapsedKeys = CollapsedKeys();
        NotifyNavigation();
        Overview.Focus();
    }

    public Task GoBackAsync()
    {
        var previous = _navigation.GoBack();
        if (previous == null) return Task.CompletedTask;
        InvalidatePage();
        _pageIsCommitting = false;
        PendingPage = Task.CompletedTask;
        if (previous.Root != null && OverviewSnapshot?.ByKey.ContainsKey(previous.Root) != true)
        {
            CurrentSlice = null;
            OverviewSnapshot = CaptureOverviewSnapshot(previous.Root.QueryPlan);
            Overview.Snapshot = OverviewSnapshot;
        }
        _isOverview = previous.Mode == PlanGraphReadingMode.Overview;
        _temporaryExpanded = previous.TemporaryExpanded;
        SelectedNode = previous.Selection == null ? null : _nodesByKey.GetValueOrDefault(previous.Selection);
        PreserveUserViewport();
        if (IsOverview)
        {
            // Overview history also owns a reading range. Restore its metadata without
            // materializing cards or starting a page that could overwrite this viewport.
            if (previous.Root != null && OverviewSnapshot != null)
                ApplyReadingRange(CreateReadingSlice(previous.Root));
            Overview.SetViewport(previous.Viewport);
        }
        else if (previous.Root != null)
        {
            _pendingRestoreViewport = previous.Viewport;
            PendingPage = ShowSliceAsync(previous.Root, _graphToken);
        }
        NotifyNavigation();
        return ObserveNavigationAsync(PendingPage);
    }

    private PlanGraphNavigationEntry CaptureNavigationEntry()
    {
        var center = PlanGraphViewportUiActionService.ViewportCenter(Editor.ViewportLocation,
            new Size(Editor.ActualWidth, Editor.ActualHeight), Editor.ViewportZoom);
        var viewport = IsOverview ? Overview.Viewport : _pendingRestoreViewport
            ?? new PlanGraphViewport(Editor.ViewportZoom, center.X, center.Y);
        return new(IsOverview ? PlanGraphReadingMode.Overview : PlanGraphReadingMode.Branch,
            _navigation.Current?.Root ?? CurrentSlice?.Root, SelectedNode?.Identity, viewport, _temporaryExpanded,
            _navigation.Current?.ShowWholePlan == true);
    }

    private void QueueOriginalSizeBranch(double zoom = 1)
    {
        PreserveUserViewport();
        _keepViewportOnPageCommit = false;
        _branchEntryZoom = zoom;
        _openBranchAtOriginalSize = true;
    }

    private void OnGraphSelectionChanged(PlanNodeViewModel? node)
    {
        if (Overview != null) Overview.Selection = node?.Identity;
        if (_navigation.Current is { } current) _navigation.Update(current with { Selection = node?.Identity });
    }

    private void RefreshGraphSlice(bool resetTemporaryExpanded = true)
    {
        if (OverviewSnapshot == null || _navigation.Current?.Root is not { } root) return;
        // Explicit fold commands start a fresh local fold view. Evidence reveal never changed saved folds.
        if (resetTemporaryExpanded) _temporaryExpanded = ImmutableHashSet<PlanOperatorKey>.Empty;
        _pendingRestoreViewport = CaptureNavigationEntry().Viewport;
        PendingPage = ShowSliceAsync(root, _graphToken);
        _ = ObserveNavigationAsync(PendingPage);
    }

    private void RelayoutGraphSnapshot()
    {
        if (OverviewSnapshot == null) return;
        if (_snapshotLayout != LayoutMode || OverviewSnapshot.CardMetrics != CardMetrics)
        {
            OverviewSnapshot = CaptureOverviewSnapshot(OverviewSnapshot.Nodes.FirstOrDefault()?.Key.QueryPlan);
            Overview.Snapshot = OverviewSnapshot;
            _snapshotLayout = LayoutMode;
        }
        RefreshGraphSlice(resetTemporaryExpanded: false);
    }

    private void NotifyNavigation()
    {
        _boundaryOwner = null;
        OnPropertyChanged(nameof(IsOverview)); OnPropertyChanged(nameof(IsBranch));
        OnPropertyChanged(nameof(CanNavigateBack)); OnPropertyChanged(nameof(CanPreviousPage));
        OnPropertyChanged(nameof(OverviewSnapshot)); OnPropertyChanged(nameof(BranchDescription));
        OnPropertyChanged(nameof(ZoomDescription));
        RefreshPageContext();
    }

    private void ShowOverview_Click(object sender, RoutedEventArgs e) => ShowOverview();
    private async void ReadBranch_Click(object sender, RoutedEventArgs e) => await ReadSelectedBranchAsync();
    private async void BackGraph_Click(object sender, RoutedEventArgs e) => await GoBackAsync();
    private void Overview_OperatorSelected(object? sender, PlanOperatorKey key) => SelectedNode = _nodesByKey.GetValueOrDefault(key);
    private void Overview_OperatorOpened(object? sender, PlanOperatorKey key)
    {
        SelectedNode = _nodesByKey.GetValueOrDefault(key);
        OpenSelectedNode();
    }

    private sealed record BranchNavigationItem(PlanOperatorKey DestinationKey, string Label, bool IsAncestor = false, PlanOperatorKey? VisibleKey = null);
}
