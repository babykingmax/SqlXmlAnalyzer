using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Services;

namespace SqlXmlAnalyzer;

public partial class PlanGraphControl
{
    private bool _presentationReady;
    private bool _applyingPreferences;
    private bool _hasExplicitViewMode;
    private bool _showConnectionLabels = true;
    private IReadOnlyList<PlanNodeViewModel> _searchMatches = Array.Empty<PlanNodeViewModel>();
    private int _searchIndex = -1;
    private DependencyPropertyDescriptor? _zoomDescriptor;
    private EventHandler? _zoomChanged;
    private bool _observesZoom;
    private bool _fitPending;
    private bool _pageIsCommitting;
    private bool _keepViewportOnPageCommit;
    private bool _viewportUpdateScheduled;
    private long _viewportIntentRevision;
    private PlanNodeViewModel? _pendingViewportNode;
    public event EventHandler? PreferencesChanged;
    private bool _compactNodes;
    public bool CompactNodes
    {
        get => _compactNodes;
        set
        {
            if (_compactNodes == value) return;
            _compactNodes = value;
            foreach (var node in _masterNodes) node.CompactNode = value;
            OnPropertyChanged(nameof(CompactNodes));
            if (_presentationReady) RelayoutGraphSnapshot();
            NotifyPreferencesChanged();
        }
    }
    private PlanGraphCardMetrics CardMetrics => CompactNodes ? PlanGraphNodeMetrics.Compact : PlanGraphNodeMetrics.Standard;
    public bool ShowConnectionLabels
    {
        get => _showConnectionLabels;
        set
        {
            if (_showConnectionLabels == value) return;
            _showConnectionLabels = value;
            OnPropertyChanged(nameof(ShowConnectionLabels)); OnPropertyChanged(nameof(ConnectionLabelsVisible));
            NotifyPreferencesChanged();
        }
    }
    public bool ConnectionLabelsVisible => ShowConnectionLabels && Editor?.ViewportZoom >= 0.65;
    public bool NodeMetricsVisible => Editor?.ViewportZoom >= 0.55;
    public bool IsCompactGraph => ActualHeight > 0 && ActualHeight < 340;
    public double GraphToolbarHeight => IsCompactGraph ? 28 : 40;
    public double GraphFooterHeight => IsCompactGraph ? 22 : 34;
    public double GraphCommandHeight => IsCompactGraph ? 20 : 28;
    public string ZoomDescription
    {
        get
        {
            double zoom = IsOverview ? Overview.Viewport.Zoom : Editor?.ViewportZoom ?? 1;
            return zoom < 0.01 ? $"{zoom * 100:0.####}%" : $"{zoom:P0}";
        }
    }
    public string GraphLegend => CmbViewMode?.SelectedIndex == (int)DiagramViewMode.Rows
        ? "行数按每次执行比较；倍数 = 实际 ÷ 估算。问题徽标独立显示。"
        : "蓝色深浅表示估算成本；问题徽标独立显示。";
    public string HiddenNodesDescription => $"{CollapsedKeys().Count} 处折叠 · 当前分支另有 {CurrentSlice?.HiddenDescendantCount ?? 0} 个后代";

    private void InitializePresentation()
    {
        _presentationReady = true;
        _zoomDescriptor = DependencyPropertyDescriptor.FromProperty(Nodify.NodifyEditor.ViewportZoomProperty, typeof(Nodify.NodifyEditor));
        _zoomChanged = (_, _) =>
        {
            OnPropertyChanged(nameof(ConnectionLabelsVisible)); OnPropertyChanged(nameof(ZoomDescription));
            OnPropertyChanged(nameof(NodeMetricsVisible));
        };
        ObserveZoom();
        Loaded += (_, _) => { ObserveZoom(); SchedulePendingViewport(); };
        Editor.SizeChanged += (_, _) => SchedulePendingViewport();
        SizeChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsCompactGraph)); OnPropertyChanged(nameof(GraphToolbarHeight));
            OnPropertyChanged(nameof(GraphFooterHeight)); OnPropertyChanged(nameof(GraphCommandHeight));
        };
        Editor.UserViewportChanged += (_, _) => PreserveUserViewport();
        Overview.ViewportChanged += (_, _) => OnPropertyChanged(nameof(ZoomDescription));
        Overview.OperatorSelected += Overview_OperatorSelected;
        Overview.OperatorOpened += Overview_OperatorOpened;
        Unloaded += (_, _) =>
        {
            if (_observesZoom && _zoomChanged != null) _zoomDescriptor?.RemoveValueChanged(Editor, _zoomChanged);
            _observesZoom = false;
        };
    }
    private void ObserveZoom()
    {
        if (_observesZoom || _zoomDescriptor == null || _zoomChanged == null) return;
        _zoomDescriptor.AddValueChanged(Editor, _zoomChanged);
        _observesZoom = true;
    }
    private void NotifyPreferencesChanged()
    {
        if (_presentationReady && !_applyingPreferences) PreferencesChanged?.Invoke(this, EventArgs.Empty);
    }
    public PlanGraphPreferences CapturePreferences() => new()
    {
        ViewMode = (DiagramViewMode)Math.Max(0, CmbViewMode.SelectedIndex), HasExplicitViewMode = _hasExplicitViewMode,
        LayoutMode = LayoutMode, ColorMode = ColorMode, LinkMetric = LinkMetric, ShowConnectionLabels = ShowConnectionLabels,
        CompactNodes = CompactNodes
    };
    public void RestorePreferences(PlanGraphPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        _applyingPreferences = true;
        try
        {
            _hasExplicitViewMode = preferences.HasExplicitViewMode;
            CmbViewMode.SelectedIndex = Enum.IsDefined(preferences.ViewMode) ? (int)preferences.ViewMode : 0;
            CmbLayoutMode.SelectedIndex = Enum.IsDefined(preferences.LayoutMode) ? (int)preferences.LayoutMode : 0;
            CmbColorMode.SelectedIndex = Enum.IsDefined(preferences.ColorMode) ? (int)preferences.ColorMode : 0;
            CmbLinkMetric.SelectedIndex = Enum.IsDefined(preferences.LinkMetric) ? (int)preferences.LinkMetric : 0;
            ShowConnectionLabels = preferences.ShowConnectionLabels;
            CompactNodes = preferences.CompactNodes;
        }
        finally { _applyingPreferences = false; }
    }
    private void ApplyAutomaticViewMode()
    {
        if (_hasExplicitViewMode || _masterNodes.Count == 0) return;
        _applyingPreferences = true;
        try { CmbViewMode.SelectedIndex = _masterNodes.Any(n => n.HasComparableRows) ? (int)DiagramViewMode.Rows : (int)DiagramViewMode.CostPercent; }
        finally { _applyingPreferences = false; }
        ModeUiActionService.ApplyViewMode(CmbViewMode.SelectedIndex, _masterNodes);
    }
    public void FitCurrentGraph()
    {
        if (IsOverview) { PreserveUserViewport(); Overview.FitToContent(); return; }
        _pendingRestoreViewport = null;
        _openBranchAtOriginalSize = false;
        _viewportIntentRevision++;
        _fitPending = true;
        _pendingViewportNode = null;
        _keepViewportOnPageCommit = false;
        ApplyPendingViewport();
    }

    private void SchedulePendingViewport()
    {
        if (_viewportUpdateScheduled || (!_fitPending && _pendingViewportNode == null && _pendingRestoreViewport == null && !_openBranchAtOriginalSize)) return;
        _viewportUpdateScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _viewportUpdateScheduled = false;
            ApplyPendingViewport();
        }));
    }

    private void ApplyPendingViewport()
    {
        // The UI can receive a fit click before its first arrange, or while a
        // page is still being committed in dispatcher batches. Retain that
        // intention until the complete page and its viewport are measurable.
        if (_pageIsCommitting || IsOverview) return;
        Editor.UpdateLayout();
        if (Editor.ActualWidth <= 0 || Editor.ActualHeight <= 0) return;
        if (_openBranchAtOriginalSize)
        {
            var node = SelectedNode != null && Nodes.Contains(SelectedNode) ? SelectedNode : Nodes.FirstOrDefault();
            if (node == null) return;
            var bounds = NodeBounds(node);
            var complete = CurrentGraphBounds();
            if (!complete.IsEmpty && complete.Width * _branchEntryZoom + 32 <= Editor.ActualWidth
                && complete.Height * _branchEntryZoom + 32 <= Editor.ActualHeight)
                bounds = complete;
            ApplyViewport(_branchEntryZoom, new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2));
            _openBranchAtOriginalSize = false;
            _pendingViewportNode = null;
        }
        else if (_pendingRestoreViewport is { } saved)
        {
            ApplyViewport(saved.Zoom, new Point(saved.CenterX, saved.CenterY), saved.Zoom < 0.02);
            _pendingRestoreViewport = null;
            _pendingViewportNode = null;
        }
        else if (_fitPending)
        {
            var bounds = CurrentGraphBounds();
            if (bounds.IsEmpty) return;
            double zoom = PlanGraphViewportUiActionService.CalculateFitZoom(bounds, new Size(Editor.ActualWidth, Editor.ActualHeight));
            ApplyViewport(zoom, new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), fitCurrentGraph: true);
            _fitPending = false;
        }
        else if (_pendingViewportNode is { } node && Nodes.Contains(node) && node.IsVisible)
        {
            var bounds = NodeBounds(node);
            double zoom = Editor.ViewportZoom;
            double width = Editor.ActualWidth / zoom;
            double height = Editor.ActualHeight / zoom;
            double padding = 16 / zoom;
            var location = Editor.ViewportLocation;
            double x = location.X, y = location.Y;
            if (bounds.Width + padding * 2 > width) x = bounds.X + bounds.Width / 2 - width / 2;
            else if (bounds.Left < x + padding) x = bounds.Left - padding;
            else if (bounds.Right > x + width - padding) x = bounds.Right - width + padding;
            if (bounds.Height + padding * 2 > height) y = bounds.Y + bounds.Height / 2 - height / 2;
            else if (bounds.Top < y + padding) y = bounds.Top - padding;
            else if (bounds.Bottom > y + height - padding) y = bounds.Bottom - height + padding;
            if (x != location.X || y != location.Y) ApplyViewport(zoom, new Point(x + width / 2, y + height / 2));
            _pendingViewportNode = null;
        }
    }

    private Rect CurrentGraphBounds()
    {
        var bounds = Rect.Empty;
        foreach (var node in Nodes.Where(n => n.IsVisible)) bounds.Union(NodeBounds(node));
        return bounds;
    }

    private Rect NodeBounds(PlanNodeViewModel node)
    {
        var container = Editor.ItemContainerGenerator.ContainerFromItem(node) as FrameworkElement;
        double width = container?.ActualWidth > 0 ? container.ActualWidth : node.CardWidth;
        double height = container?.ActualHeight > 0 ? container.ActualHeight : node.DisplayHeight;
        return new Rect(node.Location, new Size(width, height));
    }

    private void ApplyViewport(double zoom, Point center, bool fitCurrentGraph = false)
    {
        // Nodify updates ScaleTransform when ViewportZoom changes, but its
        // translation is only refreshed by ViewportLocation. Set both from
        // the same graph-space center instead of zooming around the origin.
        Editor.SetViewport(zoom, center, fitCurrentGraph);
    }

    private void CenterNode(PlanNodeViewModel node)
    {
        if (IsOverview && node.Identity != null) { NavigateToOperator(node.Identity); return; }
        _viewportIntentRevision++;
        _fitPending = false;
        _pendingRestoreViewport = null;
        _openBranchAtOriginalSize = false;
        _pendingViewportNode = node;
        _keepViewportOnPageCommit = false;
        ApplyPendingViewport();
    }

    private void CompletePageViewport(PlanNodeViewModel? anchor)
    {
        _pageIsCommitting = false;
        if (!_fitPending && _pendingViewportNode == null && !_keepViewportOnPageCommit)
            _pendingViewportNode = anchor;
        ApplyPendingViewport();
    }

    public void ResetZoom() => ChangeZoom(1);
    public void ZoomIn() => ChangeZoom((IsOverview ? Overview.Viewport.Zoom : Editor.ViewportZoom) * 1.2);
    public void ZoomOut() => ChangeZoom((IsOverview ? Overview.Viewport.Zoom : Editor.ViewportZoom) / 1.2);

    private void ChangeZoom(double zoom)
    {
        PreserveUserViewport();
        if (IsOverview) { Overview.SetViewport(Overview.Viewport with { Zoom = zoom }); return; }
        Editor.UpdateLayout();
        var center = PlanGraphViewportUiActionService.ViewportCenter(Editor.ViewportLocation,
            new Size(Editor.ActualWidth, Editor.ActualHeight), Editor.ViewportZoom);
        ApplyViewport(zoom, center);
    }

    private void PreserveUserViewport()
    {
        _viewportIntentRevision++;
        _fitPending = false;
        _pendingViewportNode = null;
        _pendingRestoreViewport = null;
        _openBranchAtOriginalSize = false;
        _keepViewportOnPageCommit = true;
    }
    public void LocateSelectedNode()
    {
        if (SelectedNode is not { } node) return;
        if (IsOverview)
        {
            if (node.Identity != null && OverviewSnapshot?.ByKey.TryGetValue(node.Identity, out var structure) == true)
                Overview.SetViewport(Overview.Viewport with { CenterX = structure.X + OverviewSnapshot.CardMetrics.Width / 2,
                    CenterY = structure.Y + OverviewSnapshot.CardMetrics.Height / 2 });
            return;
        }
        if (!Nodes.Contains(node) && node.Identity != null)
            _ = ObserveNavigationAsync(NavigateBranchAsync(node.Identity, node.Identity, Editor.ViewportZoom));
        FocusNode(node);
    }
    public IReadOnlyList<PlanNodeViewModel> SearchNodes(string query) => PlanGraphPresentationService.Search(_masterNodes, query);
    private void FindNode_Click(object sender, RoutedEventArgs e) => FindNextNode();
    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { FindNextNode(); e.Handled = true; }
    }
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) { _searchIndex = -1; }
    private void FindNextNode()
    {
        _searchMatches = SearchNodes(GraphSearch.Text);
        if (_searchMatches.Count == 0) { SearchResultText.Text = "无匹配算子"; _searchIndex = -1; return; }
        _searchIndex = (_searchIndex + 1) % _searchMatches.Count;
        FocusNode(_searchMatches[_searchIndex]);
        SearchResultText.Text = $"{_searchIndex + 1} / {_searchMatches.Count}";
    }
    private void FitGraph_Click(object sender, RoutedEventArgs e) => FitCurrentGraph();
    private void ResetZoom_Click(object sender, RoutedEventArgs e) => ResetZoom();
    private void LocateSelected_Click(object sender, RoutedEventArgs e) => LocateSelectedNode();
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => ZoomIn();
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => ZoomOut();
    private void DisplaySettings_Click(object sender, RoutedEventArgs e) => DisplaySettingsPopup.IsOpen = !DisplaySettingsPopup.IsOpen;
    private void CrossPageSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CrossPageSelector.SelectedItem is not BranchNavigationItem item) return;
        CrossPageSelector.SelectedIndex = -1;
        BoundaryPopup.IsOpen = false;
        _ = ObserveNavigationAsync(item.IsAncestor ? ReadAncestorAsync(item.DestinationKey)
            : NavigateBranchAsync(item.DestinationKey, item.DestinationKey));
    }
    private void RefreshPageContext()
    {
        var root = CurrentSlice?.Root ?? _navigation.Current?.Root;
        BranchAncestors = BuildAncestorPath(OverviewSnapshot, root);
        var ancestors = BranchAncestors.Select((key, index) =>
        {
            var ancestor = OverviewSnapshot!.ByKey[key];
            return new BranchNavigationItem(key, $"上游路径 · 第 {index + 1} 层 · #{key.NodeId} {ancestor.Operator} · {ancestor.Object}", true);
        });
        var boundaries = CurrentSlice?.Boundaries.Select(boundary =>
        {
            var destination = OverviewSnapshot!.ByKey[boundary.DestinationKey];
            string direction = boundary.Reason == PlanGraphBoundaryReason.Parent ? "父算子" : $"输入 {boundary.InputOrdinal}";
            string count = boundary.Reason == PlanGraphBoundaryReason.Parent ? "" : $" · 另有 {boundary.HiddenNodeCount} 个算子";
            string fold = boundary.Reason == PlanGraphBoundaryReason.Collapsed ? " · 已折叠" : "";
            return new BranchNavigationItem(boundary.DestinationKey, $"直接关系 · #{boundary.VisibleKey.NodeId} {direction} → #{destination.Key.NodeId} {destination.Operator} · {destination.Object}{count}{fold}", VisibleKey: boundary.VisibleKey);
        }) ?? Enumerable.Empty<BranchNavigationItem>();
        _boundaryItems = ancestors.Concat(boundaries).ToArray();
        ApplyBoundaryFilter();
        PageDescription = IsOverview ? $"完整概览 · {OverviewSnapshot?.Nodes.Length ?? 0} 个算子 · 选择后阅读分支"
            : CurrentSlice == null ? "未采集算子" : $"分支 #{CurrentSlice.Root.NodeId} · {CurrentSlice.Keys.Length} / {OverviewSnapshot?.Nodes.Length ?? 0} 个算子";
        string path = root == null ? "" : string.Join(" › ", BranchAncestors.TakeLast(2).Append(root).Select(key => $"#{key.NodeId}"));
        BreadcrumbDescription = IsOverview || root == null ? PageDescription
            : $"{(BranchAncestors.Count > 2 ? "… › " : "")}{path} · {CurrentSlice?.Keys.Length ?? 0} / {OverviewSnapshot?.Nodes.Length ?? 0} 个算子"
                + (CurrentSlice?.HiddenDescendantCount > 0 ? $" · 另有 {CurrentSlice.HiddenDescendantCount} 个节点" : "");
        OnPropertyChanged(nameof(PageDescription)); OnPropertyChanged(nameof(CanPreviousPage)); OnPropertyChanged(nameof(CanNextPage));
        OnPropertyChanged(nameof(HiddenNodesDescription));
        OnPropertyChanged(nameof(BranchDescription)); OnPropertyChanged(nameof(CurrentSlice));
        OnPropertyChanged(nameof(BranchAncestors)); OnPropertyChanged(nameof(BreadcrumbDescription));
    }

    private Core.Models.PlanOperatorKey? _boundaryOwner;
    private void BoundaryMenu_Click(object sender, RoutedEventArgs e)
    {
        _boundaryOwner = null;
        ApplyBoundaryFilter();
        BoundaryPopup.PlacementTarget = BoundaryMenuButton;
        BoundaryPopup.IsOpen = !BoundaryPopup.IsOpen;
    }
    private async void NodeBoundary_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { DataContext: PlanNodeViewModel { Identity: { } key } } button || CurrentSlice == null) return;
        var inputs = CurrentSlice.Boundaries.Where(boundary => boundary.VisibleKey == key && boundary.Reason != PlanGraphBoundaryReason.Parent).ToArray();
        if (inputs.Length == 1) await ObserveNavigationAsync(NavigateBranchAsync(inputs[0].DestinationKey, inputs[0].DestinationKey));
        else if (inputs.Length > 1)
        {
            _boundaryOwner = key;
            BoundarySearch.Clear();
            ApplyBoundaryFilter();
            BoundaryPopup.PlacementTarget = button;
            BoundaryPopup.IsOpen = true;
        }
    }
    private void BoundarySearch_TextChanged(object sender, TextChangedEventArgs e) => ApplyBoundaryFilter();
    private void ApplyBoundaryFilter()
    {
        if (CrossPageSelector == null) return;
        string term = BoundarySearch?.Text.Trim() ?? "";
        CrossPageSelector.ItemsSource = _boundaryItems.Where(item => (_boundaryOwner == null || item.VisibleKey == _boundaryOwner)
            && (string.IsNullOrEmpty(term) || item.Label.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
    }
}
