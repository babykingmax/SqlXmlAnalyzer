using System.ComponentModel;
using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Threading;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Views;

public partial class PlanWorkspaceView
{
    private bool _leftOpen;
    private bool _rightOpen = true;
    private double _leftWidth = 280;
    private double _rightWidth = 320;
    private double _auxiliaryHeight = 220;
    private PlanWorkspacePane _activePane = PlanWorkspacePane.Graph;
    private bool _applyingLayout;
    private bool _applyingPreferences;
    private bool _preferencesLoaded;
    private bool _preferencesDirty;
    private PlanGridColumnPreference[] _defaultColumns = [];
    private IEnumerable? _operatorItemsSource;
    private ICollectionView? _operatorCollectionView;
    private SortDescription[] _operatorSort = [new("OwnCost", ListSortDirection.Descending)];
    private bool _applyingOperatorSort;
    private bool? _shortWorkspace;
    private PlanWorkspaceLayout? _currentLayout;
    private readonly DispatcherTimer _preferencesTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    public PlanWorkspacePreferencesStore PreferencesStore { get; set; } = PlanWorkspacePreferencesStore.Default;

    private void InitializePresentation()
    {
        _defaultColumns = CaptureColumns();
        SizeChanged += (_, _) => UpdateLayoutMode();
        Loaded += (_, _) =>
        {
            if (!_preferencesLoaded) ApplyPreferences(PreferencesStore.Load());
            UpdateLayoutMode();
        };
        Unloaded += (_, _) => { _preferencesTimer.Stop(); SavePreferences(); };
        _preferencesTimer.Tick += (_, _) => { _preferencesTimer.Stop(); SavePreferences(); };
        PlanNodifyGraph.PreferencesChanged += (_, _) => QueueSavePreferences();
        RecostGrid.ColumnReordered += (_, _) => QueueSavePreferences();
        foreach (DataGridColumn column in RecostGrid.Columns)
            DependencyPropertyDescriptor.FromProperty(DataGridColumn.WidthProperty, typeof(DataGridColumn))
                ?.AddValueChanged(column, (_, _) => QueueSavePreferences());
        // A new statement replaces AllNodes without reloading the already selected tab.
        // Transfer the actual view sort (including multi-column or cleared user sorts).
        DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty, typeof(DataGrid))
            ?.AddValueChanged(RecostGrid, (_, _) => OperatorItemsSourceChanged());
        OperatorItemsSourceChanged();
    }

    private void OperatorItemsSourceChanged()
    {
        if (_applyingOperatorSort || ReferenceEquals(_operatorItemsSource, RecostGrid.ItemsSource)) return;
        _applyingOperatorSort = true;
        try
        {
            if (_operatorCollectionView != null)
                ((INotifyCollectionChanged)_operatorCollectionView.SortDescriptions).CollectionChanged -= OperatorSortChanged;
            _operatorItemsSource = RecostGrid.ItemsSource;
            _operatorCollectionView = _operatorItemsSource == null ? null : CollectionViewSource.GetDefaultView(_operatorItemsSource);
            if (_operatorCollectionView is not { CanSort: true } current) return;
            ((INotifyCollectionChanged)current.SortDescriptions).CollectionChanged += OperatorSortChanged;
            using (current.DeferRefresh())
            {
                current.SortDescriptions.Clear();
                foreach (var sort in _operatorSort) current.SortDescriptions.Add(sort);
            }
            foreach (var column in RecostGrid.Columns) column.SortDirection = null;
            foreach (var sort in _operatorSort)
            {
                var column = RecostGrid.Columns.FirstOrDefault(column => column.SortMemberPath == sort.PropertyName);
                if (column != null) column.SortDirection = sort.Direction;
            }
        }
        finally { _applyingOperatorSort = false; }
    }

    private void OperatorSortChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_applyingOperatorSort || _operatorCollectionView == null) return;
        if (e.Action != NotifyCollectionChangedAction.Reset)
        {
            _operatorSort = _operatorCollectionView.SortDescriptions.ToArray();
            return;
        }
        // DataGrid clears the OLD collection's sorting while coercing a new ItemsSource,
        // before the dependency-property change notification. Do not treat that as user intent.
        var source = _operatorItemsSource;
        var collection = _operatorCollectionView;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        {
            if (ReferenceEquals(source, RecostGrid.ItemsSource) && ReferenceEquals(collection, _operatorCollectionView))
                _operatorSort = collection.SortDescriptions.ToArray();
        }));
    }

    public PlanWorkspacePreferences CapturePreferences() => new()
    {
        LeftWidth = _leftWidth,
        RightWidth = _rightWidth,
        LeftOpen = _leftOpen,
        RightOpen = _rightOpen,
        AuxiliaryOpen = AuxiliaryPanel.IsExpanded,
        AuxiliaryHeight = _auxiliaryHeight,
        ActiveView = OperatorsTab.IsSelected ? "operators" : "graph",
        CompactPane = _activePane switch { PlanWorkspacePane.Issues => "issues", PlanWorkspacePane.Details => "details", _ => "graph" },
        Columns = CaptureColumns(),
        Graph = PlanNodifyGraph.CapturePreferences()
    };

    public void ApplyPreferences(PlanWorkspacePreferences preferences)
    {
        preferences = PlanWorkspacePreferencesStore.Normalize(preferences);
        _applyingPreferences = true;
        try
        {
            _leftWidth = preferences.LeftWidth;
            _rightWidth = preferences.RightWidth;
            _leftOpen = preferences.LeftOpen;
            _rightOpen = preferences.RightOpen;
            _auxiliaryHeight = preferences.AuxiliaryHeight;
            _activePane = preferences.CompactPane switch
            {
                "issues" => PlanWorkspacePane.Issues,
                "details" => PlanWorkspacePane.Details,
                _ => PlanWorkspacePane.Graph
            };
            AuxiliaryPanel.IsExpanded = preferences.AuxiliaryOpen;
            (preferences.ActiveView == "operators" ? OperatorsTab : GraphTab).IsSelected = true;
            ApplyColumns(preferences.Columns.Count > 0 ? preferences.Columns : _defaultColumns);
            PlanNodifyGraph.RestorePreferences(preferences.Graph);
            _preferencesLoaded = true;
            _preferencesDirty = false;
            UpdateLayoutMode();
        }
        finally { _applyingPreferences = false; }
    }

    private PlanGridColumnPreference[] CaptureColumns() => RecostGrid.Columns.Select((column, ordinal) =>
        new PlanGridColumnPreference(column.Header?.ToString() ?? "", Math.Max(48,
            double.IsFinite(column.ActualWidth) && column.ActualWidth > 0 ? column.ActualWidth :
            column.Width.IsAbsolute ? column.Width.Value : 120), column.DisplayIndex < 0 ? ordinal : column.DisplayIndex,
            column.Visibility == Visibility.Visible)).ToArray();

    private void ApplyColumns(IReadOnlyList<PlanGridColumnPreference> preferences)
    {
        foreach (var preference in preferences.OrderBy(item => item.DisplayIndex))
        {
            var column = RecostGrid.Columns.FirstOrDefault(item => Equals(item.Header?.ToString(), preference.Key));
            if (column == null) continue;
            column.Width = new DataGridLength(preference.Width);
            column.DisplayIndex = Math.Clamp(preference.DisplayIndex, 0, RecostGrid.Columns.Count - 1);
            column.Visibility = preference.Visible ? Visibility.Visible : Visibility.Collapsed;
        }
        if (!RecostGrid.Columns.Any(column => column.Visibility == Visibility.Visible))
            RecostGrid.Columns[0].Visibility = Visibility.Visible;
    }

    private void QueueSavePreferences()
    {
        if (!_preferencesLoaded || _applyingPreferences || _applyingLayout) return;
        _preferencesDirty = true;
        _preferencesTimer.Stop();
        _preferencesTimer.Start();
    }

    public void SavePreferences()
    {
        if (!_preferencesDirty || !_preferencesLoaded || _applyingPreferences) return;
        if (PreferencesStore.Save(CapturePreferences())) _preferencesDirty = false;
    }

    private void UpdateLayoutMode()
    {
        if (_applyingLayout || PlanContentGrid == null || PlanGraphTabControl == null || AuxiliaryContent == null) return;
        _applyingLayout = true;
        try
        {
            UpdateHeightMode();
            double graphInset = PlanNodifyGraph.Content is Border graphBorder
                ? graphBorder.BorderThickness.Left + graphBorder.BorderThickness.Right : 0;
            var layout = PlanWorkspaceLayoutService.Calculate(ActualWidth,
                _leftOpen, _rightOpen, _activePane, _leftWidth, _rightWidth,
                WorkspaceRoot.Margin.Left + WorkspaceRoot.Margin.Right, graphInset);
            _currentLayout = layout;
            LeftPanel.IsExpanded = layout.ShowIssues;
            RightPanel.IsExpanded = layout.ShowDetails;
            LeftPanel.Visibility = layout.ShowIssues ? Visibility.Visible : Visibility.Collapsed;
            RightPanel.Visibility = layout.ShowDetails ? Visibility.Visible : Visibility.Collapsed;
            PlanGraphTabControl.Visibility = Visibility.Visible;
            PlanContentGrid.ColumnDefinitions[0].Width = new GridLength(layout.LeftDockWidth);
            PlanContentGrid.ColumnDefinitions[1].Width = new GridLength(layout.LeftSplitterWidth);
            PlanContentGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            PlanContentGrid.ColumnDefinitions[3].Width = new GridLength(layout.RightSplitterWidth);
            PlanContentGrid.ColumnDefinitions[4].Width = new GridLength(layout.RightDockWidth);
            PlaceSidebar(LeftPanel, layout.IssuesOverlay, layout.LeftWidth, left: true);
            PlaceSidebar(RightPanel, layout.DetailsOverlay, layout.RightWidth, left: false);
            IssuesPaneButton.IsChecked = layout.ShowIssues;
            DetailsPaneButton.IsChecked = layout.ShowDetails;
            LeftSplitter.Visibility = layout.LeftSplitterWidth > 0 ? Visibility.Visible : Visibility.Collapsed;
            RightSplitter.Visibility = layout.RightSplitterWidth > 0 ? Visibility.Visible : Visibility.Collapsed;
            AuxiliaryPanel.Visibility = _shortWorkspace == true && !AuxiliaryPanel.IsExpanded ? Visibility.Collapsed : Visibility.Visible;
            AuxiliaryContent.Height = PlanWorkspaceLayoutService.AuxiliaryHeight(_auxiliaryHeight, ActualHeight);
        }
        finally { _applyingLayout = false; }
    }

    private static void PlaceSidebar(FrameworkElement sidebar, bool overlay, double width, bool left)
    {
        Grid.SetColumn(sidebar, overlay ? 0 : left ? 0 : 4);
        Grid.SetColumnSpan(sidebar, overlay ? 5 : 1);
        Panel.SetZIndex(sidebar, overlay ? 10 : 0);
        sidebar.HorizontalAlignment = overlay ? left ? HorizontalAlignment.Left : HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        sidebar.Width = overlay ? width : double.NaN;
    }

    private void UpdateHeightMode()
    {
        // The expanded header plus graph chrome exceeds 35% around 440–520 DIP.
        // Use the compact workspace before that range, based on the production editor measurement.
        bool shortWorkspace = ActualHeight > 0 && ActualHeight < 560;
        if (_shortWorkspace == shortWorkspace) return;
        _shortWorkspace = shortWorkspace;
        WorkspaceRoot.Margin = new Thickness(shortWorkspace ? 2 : 4);
        WorkspaceHeader.Padding = shortWorkspace ? new Thickness(2, 0, 2, 2) : new Thickness(4, 2, 4, 6);
        HeaderPrimaryRow.Height = new GridLength(shortWorkspace ? 28 : 32);
        HeaderSecondaryRow.Height = new GridLength(shortWorkspace ? 0 : 32);
        Grid.SetColumnSpan(HeaderContext, shortWorkspace ? 1 : 2);
        Grid.SetRow(HeaderActions, shortWorkspace ? 0 : 1);
        HeaderAnalysisSummary.Visibility = shortWorkspace ? Visibility.Collapsed : Visibility.Visible;
        HeaderFileSummary.Visibility = shortWorkspace ? Visibility.Collapsed : Visibility.Visible;
        HeaderFileColumn.Width = shortWorkspace ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        HeaderFileColumn.MinWidth = shortWorkspace ? 0 : 60;
        HeaderBatchLabel.Visibility = HeaderStatementLabel.Visibility = shortWorkspace ? Visibility.Collapsed : Visibility.Visible;
        PlanContentGrid.Margin = shortWorkspace ? new Thickness(0, 2, 0, 2) : new Thickness(0, 6, 0, 4);
        BatchSelector.MinHeight = StatementSelector.MinHeight = 0;
        BatchSelector.Height = StatementSelector.Height = shortWorkspace ? 22 : double.NaN;
        GraphPaneButton.Content = shortWorkspace ? "图" : "计划图";
        HotspotsPaneButton.Content = shortWorkspace ? "热点" : "热点算子";
        foreach (ButtonBase button in HeaderActions.Children.OfType<ButtonBase>())
        {
            button.MinHeight = 0;
            button.Height = shortWorkspace ? 22 : 28;
            button.Padding = shortWorkspace ? new Thickness(6, 0, 6, 0) : new Thickness(9, 2, 9, 2);
            button.FontWeight = FontWeights.Normal;
        }
        // One permanent content host avoids unload/load and viewport resets on height changes.
    }

    private void ShowDetails()
    {
        _rightOpen = true;
        _activePane = PlanWorkspacePane.Details;
        StructuredDetailsTab.IsSelected = true;
        UpdateLayoutMode();
        QueueSavePreferences();
    }

    private void ShowGraph_Click(object sender, RoutedEventArgs e)
    {
        ShowGraph();
        Services.WorkspaceAccessibility.Focus(PlanNodifyGraph);
    }
    private void ShowHotspots_Click(object sender, RoutedEventArgs e)
    {
        _activePane = PlanWorkspacePane.Graph;
        OperatorsTab.IsSelected = true;
        UpdateLayoutMode();
        Services.WorkspaceAccessibility.Focus(RecostGrid);
        QueueSavePreferences();
    }
    private void IssuesPane_CheckedChanged(object sender, RoutedEventArgs e)
    {
        // Both UIA Toggle and normal activation change IsChecked. Layout projection must not
        // turn responsive hiding into a new user preference or recursively toggle the pane.
        if (!IsInitialized || _applyingLayout || _applyingPreferences || LeftPanel == null ||
            !ReferenceEquals(sender, IssuesPaneButton) || !ReferenceEquals(e.OriginalSource, IssuesPaneButton)) return;
        bool open = IssuesPaneButton.IsChecked == true;
        var targetPane = open ? PlanWorkspacePane.Issues : PlanWorkspacePane.Graph;
        if (_leftOpen == open && _activePane == targetPane) return;
        Logger.Event(LogLevel.Debug, "PLAN_ISSUES_PANE_REQUEST", $"Open={open}; ActivePane={_activePane}");
        _leftOpen = open;
        _activePane = targetPane;
        UpdateLayoutMode();
        QueueSavePreferences();
        Logger.Event(LogLevel.Debug, "PLAN_ISSUES_PANE_APPLIED",
            $"Open={open}; Visibility={LeftPanel.Visibility}; Expanded={LeftPanel.IsExpanded}; ActivePane={_activePane}");
    }
    private void ToggleDetails_Click(object sender, RoutedEventArgs e)
    {
        bool visible = RightPanel.Visibility == Visibility.Visible;
        _rightOpen = !visible;
        _activePane = visible ? PlanWorkspacePane.Graph : PlanWorkspacePane.Details;
        UpdateLayoutMode();
        QueueSavePreferences();
    }
    private void LayoutMenu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
        var materials = new MenuItem { Header = "SQL、统计与证据" };
        foreach (var (label, section) in new[] { ("当前 SQL", "sql"), ("原始 XML", "xml"),
            ("参数与统计", "statistics"), ("改写提案", "rewrite"), ("来源与分析详情", "evidence") })
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) => OpenAuxiliary(section);
            materials.Items.Add(item);
        }
        menu.Items.Add(materials);
        menu.Items.Add(new Separator());
        var reset = new MenuItem { Header = "恢复默认布局与显示列" };
        reset.Click += (_, _) => ResetWorkspaceLayout();
        menu.Items.Add(reset);
        menu.IsOpen = true;
    }

    public void ResetWorkspaceLayout()
    {
        // Panel/column reset is distinct from the graph's metric and arrangement controls.
        ApplyPreferences(new() { Graph = PlanNodifyGraph.CapturePreferences() });
        QueueSavePreferences();
    }
    private void OperatorColumns_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = PlacementMode.Bottom };
        foreach (var column in RecostGrid.Columns.OrderBy(column => column.DisplayIndex))
        {
            var item = new MenuItem { Header = column.Header, IsCheckable = true, IsChecked = column.Visibility == Visibility.Visible, StaysOpenOnClick = true };
            item.Click += (_, _) =>
            {
                if (!item.IsChecked && RecostGrid.Columns.Count(candidate => candidate.Visibility == Visibility.Visible) == 1)
                {
                    item.IsChecked = true;
                    return;
                }
                column.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
                QueueSavePreferences();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }
    private void PlanGraphTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, PlanGraphTabControl)) return;
        if (GraphPaneButton != null && GraphTab != null) GraphPaneButton.IsEnabled = !GraphTab.IsSelected;
        if (HotspotsPaneButton != null && OperatorsTab != null) HotspotsPaneButton.IsEnabled = !OperatorsTab.IsSelected;
        QueueSavePreferences();
    }
    private void AuxiliaryPanel_Changed(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource)) return;
        UpdateLayoutMode();
        QueueSavePreferences();
    }
    private void AuxiliaryResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        _auxiliaryHeight = PlanWorkspaceLayoutService.AuxiliaryHeight(AuxiliaryContent.ActualHeight - e.VerticalChange, ActualHeight);
        UpdateLayoutMode();
        QueueSavePreferences();
    }
    private void PaneSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (ReferenceEquals(sender, LeftSplitter)) _leftWidth = Math.Clamp(PlanContentGrid.ColumnDefinitions[0].ActualWidth, 220, 480);
        else _rightWidth = Math.Clamp(PlanContentGrid.ColumnDefinitions[4].ActualWidth, 260, 520);
        UpdateLayoutMode();
        QueueSavePreferences();
    }

    private void LeftPanel_Expanded(object sender, RoutedEventArgs e) => SidePanelChanged(sender, e, true, true);
    private void LeftPanel_Collapsed(object sender, RoutedEventArgs e) => SidePanelChanged(sender, e, true, false);
    private void RightPanel_Expanded(object sender, RoutedEventArgs e) => SidePanelChanged(sender, e, false, true);
    private void RightPanel_Collapsed(object sender, RoutedEventArgs e) => SidePanelChanged(sender, e, false, false);
    private void SidePanelChanged(object sender, RoutedEventArgs e, bool left, bool expanded)
    {
        if (!_preferencesLoaded || _applyingLayout || !ReferenceEquals(sender, e.OriginalSource) || PlanContentGrid == null) return;
        if (left)
        {
            _leftOpen = expanded;
            if (expanded) _activePane = PlanWorkspacePane.Issues;
            if (expanded) LeftPanelExpanded?.Invoke(sender, e); else LeftPanelCollapsed?.Invoke(sender, e);
        }
        else
        {
            _rightOpen = expanded;
            if (expanded) _activePane = PlanWorkspacePane.Details;
            if (expanded) RightPanelExpanded?.Invoke(sender, e); else RightPanelCollapsed?.Invoke(sender, e);
        }
        // Legacy subscribers may restore old column sizes. The responsive policy owns final widths.
        UpdateLayoutMode();
        QueueSavePreferences();
    }
}
