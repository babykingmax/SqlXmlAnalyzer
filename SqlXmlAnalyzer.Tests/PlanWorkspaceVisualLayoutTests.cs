using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Data;
using System.ComponentModel;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Views;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanWorkspaceVisualLayoutTests
{
    [Theory]
    [InlineData(1500)]
    [InlineData(1250)]
    [InlineData(900)]
    public void IssuesToggleProvider_OpensClosesAndReopensActualDiagnosticContent(double width) => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        Arrange(view, width);
        var panel = (Expander)view.FindName("LeftPanel");
        var grid = (DataGrid)view.FindName("DiagnosticIssuesGrid");
        var provider = IssuesToggle(view);
        provider.ToggleState.Should().Be(ToggleState.Off);
        foreach (bool open in new[] { true, false, true })
        {
            provider.Toggle();
            Arrange(view, width);
            provider.ToggleState.Should().Be(open ? ToggleState.On : ToggleState.Off);
            panel.Visibility.Should().Be(open ? Visibility.Visible : Visibility.Collapsed);
            panel.IsExpanded.Should().Be(open);
            view.CapturePreferences().LeftOpen.Should().Be(open);
            if (open)
            {
                ((TabItem)view.FindName("FindingsTab")).IsSelected.Should().BeTrue();
                grid.Visibility.Should().Be(Visibility.Visible);
                grid.ActualHeight.Should().BeGreaterThan(0, "the diagnostic content must participate in layout");
            }
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void IssuesToggle_RepeatedNotificationAndFollowingClick_DoNotRetoggleOrSaveAgain() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        Arrange(view, 900);
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid() + ".json");
        view.PreferencesStore = new(file);
        try
        {
            IssuesToggle(view).Toggle();
            view.SavePreferences();
            var savedAt = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            System.IO.File.SetLastWriteTimeUtc(file, savedAt);
            var button = (ToggleButton)view.FindName("IssuesPaneButton");
            button.RaiseEvent(new RoutedEventArgs(ToggleButton.CheckedEvent, button));
            // Model the Click following OnToggle. This is a unit contract, not native input evidence.
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
            view.SavePreferences();
            ((Expander)view.FindName("LeftPanel")).Visibility.Should().Be(Visibility.Visible);
            IssuesToggle(view).ToggleState.Should().Be(ToggleState.On);
            System.IO.File.GetLastWriteTimeUtc(file).Should().Be(savedAt);
        }
        finally { System.IO.File.Delete(file); }
        return Task.CompletedTask;
    });

    [Fact]
    public void IssuesToggle_PreferenceRestoreAndResponsiveSynchronization_DoNotOverwriteIntentOrSave() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView(applyDefaults: false);
        string file = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid() + ".json");
        view.PreferencesStore = new(file);
        try
        {
            view.ApplyPreferences(new() { LeftOpen = true, CompactPane = "graph" });
            Arrange(view, 1500);
            IssuesToggle(view).ToggleState.Should().Be(ToggleState.On);
            Arrange(view, 900);
            IssuesToggle(view).ToggleState.Should().Be(ToggleState.Off);
            view.CapturePreferences().LeftOpen.Should().BeTrue("responsive hiding must preserve the user's preference");
            Arrange(view, 1500);
            IssuesToggle(view).ToggleState.Should().Be(ToggleState.On);
            view.SavePreferences();
            System.IO.File.Exists(file).Should().BeFalse("restoring and projecting layout is not a user change");
        }
        finally { System.IO.File.Delete(file); }
        return Task.CompletedTask;
    });

    [Fact]
    public void IssuesToggle_DisabledProviderRejectsActionWithoutOpeningPanel() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        Arrange(view, 900);
        ((ToggleButton)view.FindName("IssuesPaneButton")).IsEnabled = false;
        Action toggle = () => IssuesToggle(view).Toggle();
        toggle.Should().Throw<ElementNotEnabledException>();
        view.CapturePreferences().LeftOpen.Should().BeFalse();
        ((Expander)view.FindName("LeftPanel")).Visibility.Should().Be(Visibility.Collapsed);
        return Task.CompletedTask;
    });

    [Fact]
    public void IssuesToggle_SaveFailureRetainsOpenPanelAndPendingPreferencesForRetry() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        Arrange(view, 900);
        string blocker = System.IO.Path.GetTempFileName();
        string recovered = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            view.PreferencesStore = new(System.IO.Path.Combine(blocker, "prefs.json"));
            IssuesToggle(view).Toggle();
            view.SavePreferences();
            ((Expander)view.FindName("LeftPanel")).Visibility.Should().Be(Visibility.Visible);
            view.PreferencesStore = new(recovered);
            view.SavePreferences();
            view.PreferencesStore.Load().LeftOpen.Should().BeTrue("failed persistence must remain pending");
        }
        finally { System.IO.File.Delete(blocker); System.IO.File.Delete(recovered); }
        return Task.CompletedTask;
    });

    private static IToggleProvider IssuesToggle(PlanWorkspaceView view) => (IToggleProvider)
        UIElementAutomationPeer.CreatePeerForElement((ToggleButton)view.FindName("IssuesPaneButton"))!
            .GetPattern(PatternInterface.Toggle);

    [Theory]
    [InlineData(261.6)]
    [InlineData(285.6)]
    [InlineData(360)]
    [InlineData(441.6)]
    [InlineData(477.6)]
    [InlineData(480)]
    [InlineData(515.6)]
    [InlineData(700)]
    public void WorkspaceHeight_KeepsAtLeastSixtyFivePercentForTheGraphAndBothViewsReachable(double height) => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        Arrange(view, 900, height);
        ((Nodify.NodifyEditor)view.NodifyGraph.FindName("Editor")).ActualHeight.Should().BeGreaterThanOrEqualTo(height * 0.65);
        ((Expander)view.FindName("AuxiliaryPanel")).ActualHeight.Should().BeApproximately(height < 560 ? 0 : 24, 0.1);
        var hotspots = (Button)view.FindName("HotspotsPaneButton");
        hotspots.Visibility.Should().Be(Visibility.Visible);
        if (height < 560)
        {
            hotspots.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Arrange(view, 900, height);
            view.GraphTabControl.SelectedIndex.Should().Be(1);
            view.RecostDataGrid.ActualHeight.Should().BeGreaterThan(0);
            ((Button)view.FindName("GraphPaneButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Arrange(view, 900, height);
            view.GraphTabControl.SelectedIndex.Should().Be(0);
            ((Nodify.NodifyEditor)view.NodifyGraph.FindName("Editor")).ActualHeight.Should().BeGreaterThanOrEqualTo(height * 0.65);
        }
        return Task.CompletedTask;
    });

    [Fact]
    public void SelectedDetailsTab_KeepsBodyTextColorSeparateFromItsAccentHeader() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        view.Resources["TextBrush"] = System.Windows.Media.Brushes.Black;
        view.Resources["AccentBrush"] = System.Windows.Media.Brushes.Blue;
        Arrange(view, 1500);
        var tab = (TabItem)view.FindName("StructuredDetailsTab");
        tab.IsSelected.Should().BeTrue();
        tab.Foreground.Should().BeSameAs(System.Windows.Media.Brushes.Black);
        return Task.CompletedTask;
    });

    [Fact]
    public void WorkspaceSelectors_KeepTextAndSelectedViewWithAnImplicitSwitchTheme() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        view.Resources["AccentBrush"] = System.Windows.Media.Brushes.Blue;
        view.Resources["AccentForegroundBrush"] = System.Windows.Media.Brushes.White;
        view.Resources["SurfaceBrush"] = System.Windows.Media.Brushes.White;
        view.Resources["SelectionBrush"] = System.Windows.Media.Brushes.LightBlue;
        var switchTheme = new Style(typeof(ToggleButton));
        switchTheme.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(ToggleButton))
        {
            VisualTree = new FrameworkElementFactory(typeof(System.Windows.Shapes.Ellipse))
        }));
        view.Resources[typeof(ToggleButton)] = switchTheme;
        Arrange(view, 1500);
        foreach (string name in new[] { "IssuesPaneButton", "DetailsPaneButton" })
        {
            var toggle = (ToggleButton)view.FindName(name);
            var content = (ContentPresenter)toggle.Template.FindName("PaneToggleContent", toggle);
            content.Content.Should().BeSameAs(toggle.Content, "sidebar switches must retain their text content under the production theme");
            content.ActualWidth.Should().BeGreaterThan(20);
        }
        var graph = (Button)view.FindName("GraphPaneButton");
        var hotspots = (Button)view.FindName("HotspotsPaneButton");
        Border Surface(Button button) => (Border)button.Template.FindName("ViewButtonSurface", button);
        Surface(graph).Background.Should().BeSameAs(System.Windows.Media.Brushes.Blue);
        Surface(hotspots).Background.Should().BeSameAs(System.Windows.Media.Brushes.White);
        view.GraphTabControl.SelectedIndex = 1;
        Arrange(view, 1500);
        Surface(graph).Background.Should().BeSameAs(System.Windows.Media.Brushes.White);
        Surface(hotspots).Background.Should().BeSameAs(System.Windows.Media.Brushes.Blue);
        return Task.CompletedTask;
    });

    [Fact]
    public void IssueCards_ShowConfidenceAndKeepScopeWithinTheSidebar() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var input = WorkspaceSelectionTests.Input();
        var workspace = new SqlXmlAnalyzer.Core.ViewModels.PlanWorkspaceViewModel();
        workspace.Open(input.Document!, WorkspaceSelectionTests.Report(input.Document!), [], input);
        var view = CreateView();
        view.ApplyPreferences(new() { LeftOpen = true });
        view.DataContext = new { PlanWorkspace = workspace };
        Arrange(view, 1500);
        var issues = (DataGrid)view.FindName("DiagnosticIssuesGrid");
        var labels = SqlXmlAnalyzer.Services.WorkspaceAccessibility.Descendants(issues).OfType<TextBlock>()
            .Where(text => text.Name == "ConfidenceLabel").ToArray();
        labels.Should().NotBeEmpty();
        labels.Should().OnlyContain(text => text.Visibility == Visibility.Visible && text.Text == "置信度 高" && text.ActualWidth <= issues.ActualWidth);
        var scroller = SqlXmlAnalyzer.Services.WorkspaceAccessibility.Descendants(issues).OfType<ScrollViewer>().First();
        scroller.ScrollableWidth.Should().Be(0, "scope wraps rather than widening a 280 DIP sidebar");
        foreach (var (confidence, expectedText) in new (string? Confidence, string? ExpectedText)[]
        {
            ("Medium", "置信度 中"), ("Low", "置信度 低"), ("Unspecified", null),
            ("N/A", null), ("", null), (null, null), ("Unknown", null), ("High", "置信度 高")
        })
        {
            issues.ItemsSource = new[] { new { Title = "置信度展示", ObjectLabel = "dbo.Example", EvidenceSummary = "实际 0 行", Severity = "Warning", ScopeLabel = "算子 #1", Confidence = confidence } };
            Arrange(view, 1500);
            var label = SqlXmlAnalyzer.Services.WorkspaceAccessibility.Descendants(issues).OfType<TextBlock>()
                .Single(text => text.Name == "ConfidenceLabel");
            label.Visibility.Should().Be(expectedText == null ? Visibility.Collapsed : Visibility.Visible,
                "only a known confidence is useful evidence to display");
            if (expectedText != null) label.Text.Should().Be(expectedText);
        }
        view.DataContext = null;
        return Task.CompletedTask;
    });

    [Fact]
    public void Workspace_ResizesWithoutAnOuterHorizontalScrollerAndKeepsAuxiliaryContentCollapsed() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        Arrange(view, 1500);
        view.GraphTabControl.Items.Count.Should().Be(2);
        ((TabItem)view.GraphTabControl.Items[0]).Header.Should().Be("计划图");
        view.ContentGrid.ColumnDefinitions[0].ActualWidth.Should().BeApproximately(0, 0.1);
        view.ContentGrid.ColumnDefinitions[4].ActualWidth.Should().BeApproximately(320, 0.1);
        ((Expander)view.FindName("AuxiliaryPanel")).IsExpanded.Should().BeFalse();
        view.GraphTabControl.ActualHeight.Should().BeGreaterThan(700 * 0.65);
        view.FindName("WorkspaceScroll").Should().BeNull();

        Arrange(view, 1250);
        ((Expander)view.FindName("LeftPanel")).Visibility.Should().Be(Visibility.Collapsed);
        ((Expander)view.FindName("RightPanel")).Visibility.Should().Be(Visibility.Visible);

        Arrange(view, 900);
        view.GraphTabControl.Visibility.Should().Be(Visibility.Visible);
        ((Expander)view.FindName("LeftPanel")).Visibility.Should().Be(Visibility.Collapsed);
        IssuesToggle(view).Toggle();
        Arrange(view, 900);
        view.GraphTabControl.Visibility.Should().Be(Visibility.Visible);
        ((Expander)view.FindName("LeftPanel")).Visibility.Should().Be(Visibility.Visible);
        view.ContentGrid.ColumnDefinitions[0].ActualWidth.Should().Be(0);
        ((Expander)view.FindName("LeftPanel")).ActualWidth.Should().BeApproximately(280, 0.1);
        view.ShowGraph();
        view.GraphTabControl.Visibility.Should().Be(Visibility.Visible);
        return Task.CompletedTask;
    });

    [Fact]
    public void DrawerSwitching_KeepsGraphHostViewportAndSelection() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var view = CreateView();
        Arrange(view, 900, 700);
        var graph = view.NodifyGraph;
        var hostTemplate = view.GraphTabControl.Template;
        var editor = (Nodify.NodifyEditor)graph.FindName("Editor");
        editor.ViewportZoom = 0.8;
        editor.ViewportLocation = new Point(140, 90);
        var selected = new PlanNodeViewModel { NodeId = "retained", PhysicalOp = "Index Scan" };
        graph.SelectedNode = selected;
        double graphWidth = graph.ActualWidth;

        void Toggle(string name)
        {
            if (name == "IssuesPaneButton") IssuesToggle(view).Toggle();
            else ((ToggleButton)view.FindName(name)).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }
        Toggle("IssuesPaneButton");
        Arrange(view, 900, 700);
        ((Expander)view.FindName("LeftPanel")).Visibility.Should().Be(Visibility.Visible);
        Toggle("DetailsPaneButton");
        Arrange(view, 900, 700);
        ((Expander)view.FindName("LeftPanel")).Visibility.Should().Be(Visibility.Collapsed);
        ((Expander)view.FindName("RightPanel")).Visibility.Should().Be(Visibility.Visible);
        Toggle("DetailsPaneButton");
        Arrange(view, 900, 360);
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ContextIdle);

        graph.Visibility.Should().Be(Visibility.Visible);
        view.GraphTabControl.Template.Should().BeSameAs(hostTemplate);
        graph.ActualWidth.Should().BeApproximately(graphWidth + 4, 0.1, "short mode reduces only the outer margin");
        editor.ViewportZoom.Should().Be(0.8);
        editor.ViewportLocation.Should().Be(new Point(140, 90));
        graph.SelectedNode.Should().BeSameAs(selected);
        ((Expander)view.FindName("LeftPanel")).Visibility.Should().Be(Visibility.Collapsed);
        ((Expander)view.FindName("RightPanel")).Visibility.Should().Be(Visibility.Collapsed);
    });

    [Fact]
    public void TemporarySidebarSizing_RestoresPreferredWidthsAndLeavesOneHeaderRowInShortWindows() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        view.ApplyPreferences(new() { LeftOpen = true, LeftWidth = 480, RightWidth = 520 });
        Arrange(view, 1100, 360);
        view.GraphTabControl.ActualWidth.Should().BeGreaterThanOrEqualTo(640);
        ((Nodify.NodifyEditor)view.NodifyGraph.FindName("Editor")).ActualWidth.Should().BeGreaterThanOrEqualTo(640);
        ((Expander)view.FindName("LeftPanel")).ActualWidth.Should().BeApproximately(480, 0.1);
        view.CapturePreferences().RightWidth.Should().Be(520);
        ((RowDefinition)view.FindName("HeaderSecondaryRow")).ActualHeight.Should().Be(0);
        var auxiliary = (Expander)view.FindName("AuxiliaryPanel");
        auxiliary.Visibility.Should().Be(Visibility.Collapsed);
        view.OpenAuxiliary("statistics");
        Arrange(view, 1100, 360);
        auxiliary.Visibility.Should().Be(Visibility.Visible);
        auxiliary.IsExpanded.Should().BeTrue();
        auxiliary.IsExpanded = false;
        Arrange(view, 1100, 360);
        auxiliary.Visibility.Should().Be(Visibility.Collapsed);
        var context = (Grid)view.FindName("HeaderContext");
        var actions = (StackPanel)view.FindName("HeaderActions");
        context.ActualWidth.Should().BeGreaterThan(100);
        actions.ActualWidth.Should().BeLessThan(550);
        Arrange(view, 1920, 700);
        view.ContentGrid.ColumnDefinitions[0].ActualWidth.Should().BeApproximately(480, 0.1);
        view.ContentGrid.ColumnDefinitions[4].ActualWidth.Should().BeApproximately(520, 0.1);
        return Task.CompletedTask;
    });

    [Fact]
    public void ResetWorkspaceLayout_PreservesTheGraphMetricDirectionAndViewport() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        view.ApplyPreferences(new()
        {
            LeftOpen = true, LeftWidth = 480, RightWidth = 510, AuxiliaryOpen = true,
            Graph = new() { ViewMode = DiagramViewMode.Rows, HasExplicitViewMode = true, LayoutMode = PlanLayoutMode.Vertical }
        });
        Arrange(view, 1920, 700);
        var editor = (Nodify.NodifyEditor)view.NodifyGraph.FindName("Editor");
        editor.ViewportZoom = 0.8;
        editor.ViewportLocation = new Point(42, 96);
        var graphPreferences = view.NodifyGraph.CapturePreferences();

        view.ResetWorkspaceLayout();
        Arrange(view, 1920, 700);

        view.CapturePreferences().LeftOpen.Should().BeFalse();
        view.CapturePreferences().AuxiliaryOpen.Should().BeFalse();
        view.CapturePreferences().RightWidth.Should().Be(320);
        view.NodifyGraph.CapturePreferences().Should().BeEquivalentTo(graphPreferences);
        editor.ViewportZoom.Should().Be(0.8);
        editor.ViewportLocation.Should().Be(new Point(42, 96));
        return Task.CompletedTask;
    });

    [Fact]
    public void Preferences_RestoreColumnsAndAuxiliarySectionsWithoutAddingCentralTabs() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        view.ApplyPreferences(new()
        {
            ActiveView = "operators",
            LeftWidth = 350,
            RightWidth = 390,
            Columns = [new("对象", 245, 1, true), new("逻辑操作", 175, 2, true)]
        });
        Arrange(view, 1600);
        view.GraphTabControl.SelectedIndex.Should().Be(1);
        view.RecostDataGrid.Columns.Single(column => Equals(column.Header, "对象")).Width.Value.Should().Be(245);
        view.RecostDataGrid.Columns.Single(column => Equals(column.Header, "逻辑操作")).Visibility.Should().Be(Visibility.Visible);
        view.OpenAuxiliary("rewrite");
        ((TabItem)view.FindName("SqlRefactorTab")).IsSelected.Should().BeTrue();
        ((Expander)view.FindName("AuxiliaryPanel")).IsExpanded.Should().BeTrue();
        view.GraphTabControl.Items.Count.Should().Be(2);
        var preferences = view.CapturePreferences();
        preferences.LeftWidth.Should().Be(350);
        preferences.RightWidth.Should().Be(390);
        preferences.AuxiliaryOpen.Should().BeTrue();
        preferences.ActiveView.Should().Be("operators");
        return Task.CompletedTask;
    });

    [Fact]
    public void FirstLoadAndReset_KeepIdentityAndOperatorColumnsOnTheLeft() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView(applyDefaults: false);
        view.CapturePreferences().Columns.Select(column => column.DisplayIndex)
            .Should().Equal(Enumerable.Range(0, view.RecostDataGrid.Columns.Count));
        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Arrange(view, 1500);
        string[] expected = ["Node ID", "物理操作", "对象", "估算成本", "实际行 / 次", "估算行 / 次", "估算偏差", "问题"];
        VisibleColumns(view).Should().Equal(expected);
        view.RecostDataGrid.Columns.Single(column => Equals(column.Header, "问题")).DisplayIndex = 0;
        view.ApplyPreferences(new());
        Arrange(view, 1500);
        VisibleColumns(view).Should().Equal(expected);
        return Task.CompletedTask;
    });

    [Fact]
    public void SavedColumnOrder_RestoresReorderedAndOptionalColumnsWithoutReversingThem() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        Arrange(view, 1500);
        view.RecostDataGrid.Columns.Single(column => Equals(column.Header, "对象")).DisplayIndex = 1;
        view.RecostDataGrid.Columns.Single(column => Equals(column.Header, "问题")).DisplayIndex = 3;
        var optional = view.RecostDataGrid.Columns.Single(column => Equals(column.Header, "读取放大"));
        optional.Visibility = Visibility.Visible;
        optional.Width = new DataGridLength(145);
        var saved = view.CapturePreferences();
        view.PreferencesStore.Save(saved).Should().BeTrue();
        var restored = CreateView(applyDefaults: false);
        restored.PreferencesStore = view.PreferencesStore;
        restored.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        Arrange(restored, 1500);
        VisibleColumns(restored).Should().Equal(VisibleColumns(view));
        restored.CapturePreferences().Columns.OrderBy(column => column.DisplayIndex).Select(column => column.Key)
            .Should().Equal(saved.Columns.OrderBy(column => column.DisplayIndex).Select(column => column.Key));
        restored.RecostDataGrid.Columns.Single(column => Equals(column.Header, "读取放大")).Width.Value.Should().Be(145);
        return Task.CompletedTask;
    });

    [Fact]
    public void EvidenceDetails_AreScrollableAndExposeMissingValueStateAndSource() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        string details = string.Join(Environment.NewLine, Enumerable.Range(1, 80).Select(index => $"证据说明第 {index} 行"));
        object Model(string? value) => new
        {
            PlanWorkspace = new EvidenceWorkspaceFixture
            {
                SourceDetails = details,
                SelectedEvidence = new EvidenceItemFixture { Value = value, State = "Missing", Source = "RunTimeCountersPerThread.ActualRows" }
            }
        };
        view.DataContext = Model(null);
        view.OpenAuxiliary("evidence");
        Arrange(view, 1500);
        var source = (TextBox)view.FindName("EvidenceSourceDetails");
        source.IsReadOnly.Should().BeTrue();
        source.VerticalScrollBarVisibility.Should().Be(ScrollBarVisibility.Auto);
        source.Text.Should().Contain("证据说明第 80 行");
        AutomationProperties.GetName(source).Should().Be("完整证据与来源说明");
        source.ScrollToEnd();
        source.UpdateLayout();
        source.VerticalOffset.Should().BeGreaterThan(0, "the end of long source details remains reachable");
        ((TextBox)view.FindName("EvidenceSql")).ActualHeight.Should().BeGreaterThan(20);
        ((TextBox)view.FindName("EvidenceXml")).ActualHeight.Should().BeGreaterThan(20);
        ((TextBox)view.FindName("SelectedEvidenceValue")).Text.Should().Be("未采集");
        ((TextBlock)view.FindName("SelectedEvidenceState")).Text.Should().Be("Missing");
        ((TextBlock)view.FindName("SelectedEvidenceSource")).Text.Should().Be("RunTimeCountersPerThread.ActualRows");
        view.DataContext = Model("0");
        Arrange(view, 1500);
        ((TextBox)view.FindName("SelectedEvidenceValue")).Text.Should().Be("0", "a measured zero is not missing evidence");
        return Task.CompletedTask;
    });

    [Fact]
    public void OperatorDetails_AfterADiagnosticHideEmptyExplanationAndEvidenceSections() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var input = WorkspaceSelectionTests.Input();
        var workspace = new SqlXmlAnalyzer.Core.ViewModels.PlanWorkspaceViewModel();
        workspace.Open(input.Document!, WorkspaceSelectionTests.Report(input.Document!), [], input);
        var view = CreateView();
        view.DataContext = new { PlanWorkspace = workspace };
        workspace.SelectedIssue = workspace.Findings[0];
        workspace.SelectedEvidence = workspace.Evidence[0];
        Arrange(view, 1500);
        ((StackPanel)view.FindName("DiagnosticEvidenceSection")).Visibility.Should().Be(Visibility.Visible);
        ((StackPanel)view.FindName("SelectedEvidenceSection")).Visibility.Should().Be(Visibility.Visible);

        workspace.NavigateOperator(workspace.Selection!.Operators[0]);
        Arrange(view, 1500);
        workspace.DetailFacts.Should().NotBeEmpty();
        var factValues = SqlXmlAnalyzer.Services.WorkspaceAccessibility.Descendants((ScrollViewer)view.FindName("StructuredDetailsScroll"))
            .OfType<TextBox>().Where(text => text.DataContext is SqlXmlAnalyzer.Core.ViewModels.PlanWorkspaceFact).ToArray();
        factValues.Should().HaveCount(workspace.DetailFacts.Count);
        foreach (var brush in new[] { System.Windows.Media.Brushes.Black, System.Windows.Media.Brushes.WhiteSmoke, System.Windows.Media.Brushes.Black })
        {
            view.Resources["TextBrush"] = brush;
            Arrange(view, 1500);
            factValues.Should().OnlyContain(text => ReferenceEquals(text.Foreground, brush),
                "read-only fact values must follow live light/dark theme changes even without an implicit TextBox style");
        }
        foreach (string name in new[] { "DetailReasonsSection", "DetailRecommendationsSection", "DiagnosticEvidenceSection", "SelectedEvidenceSection" })
            ((StackPanel)view.FindName(name)).Visibility.Should().Be(Visibility.Collapsed, "operator facts are not an unselected diagnostic");
        view.DataContext = null;
        return Task.CompletedTask;
    });

    [Fact]
    public void Hotspots_WhenStatementReplacesItems_PreserveTheActiveNumericOrUserSort() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var view = CreateView();
        view.GraphTabControl.SelectedIndex = 1;
        var grid = view.RecostDataGrid;
        grid.ItemsSource = new[]
        {
            new SqlXmlAnalyzer.PlanNodeViewModel { NodeId = "first-low", PhysicalOp = "Zulu", OwnCost = 2 },
            new SqlXmlAnalyzer.PlanNodeViewModel { NodeId = "first-high", PhysicalOp = "Alpha", OwnCost = 30 }
        };
        grid.Items.Cast<SqlXmlAnalyzer.PlanNodeViewModel>().Select(node => node.NodeId).Should().Equal("first-high", "first-low");
        grid.ItemsSource = new[]
        {
            new SqlXmlAnalyzer.PlanNodeViewModel { NodeId = "second-low", PhysicalOp = "Zulu", OwnCost = 1 },
            new SqlXmlAnalyzer.PlanNodeViewModel { NodeId = "second-high", PhysicalOp = "Alpha", OwnCost = 10 }
        };
        grid.Items.Cast<SqlXmlAnalyzer.PlanNodeViewModel>().Select(node => node.NodeId).Should().Equal("second-high", "second-low");

        var collection = CollectionViewSource.GetDefaultView(grid.ItemsSource);
        collection.SortDescriptions.Clear();
        collection.SortDescriptions.Add(new SortDescription("PhysicalOp", ListSortDirection.Ascending));
        grid.ItemsSource = new[]
        {
            new SqlXmlAnalyzer.PlanNodeViewModel { NodeId = "third-high", PhysicalOp = "Zulu", OwnCost = 50 },
            new SqlXmlAnalyzer.PlanNodeViewModel { NodeId = "third-low", PhysicalOp = "Alpha", OwnCost = 2 }
        };
        grid.Items.Cast<SqlXmlAnalyzer.PlanNodeViewModel>().Select(node => node.NodeId).Should().Equal("third-low", "third-high");
        CollectionViewSource.GetDefaultView(grid.ItemsSource).SortDescriptions.Clear();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        grid.ItemsSource = new[]
        {
            new SqlXmlAnalyzer.PlanNodeViewModel { NodeId = "unsorted-first", PhysicalOp = "Zulu", OwnCost = 1 },
            new SqlXmlAnalyzer.PlanNodeViewModel { NodeId = "unsorted-second", PhysicalOp = "Alpha", OwnCost = 50 }
        };
        grid.Items.Cast<SqlXmlAnalyzer.PlanNodeViewModel>().Select(node => node.NodeId).Should().Equal("unsorted-first", "unsorted-second");
        view.GraphTabControl.SelectedIndex.Should().Be(1);
        return Task.CompletedTask;
    });

    private static string[] VisibleColumns(PlanWorkspaceView view) => view.RecostDataGrid.Columns
        .Where(column => column.Visibility == Visibility.Visible).OrderBy(column => column.DisplayIndex)
        .Select(column => column.Header.ToString()!).ToArray();

    private static PlanWorkspaceView CreateView(bool applyDefaults = true)
    {
        if (System.Windows.Application.Current == null)
        {
            var application = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            foreach (string key in new[] { "MaterialDesignFlatButton", "MaterialDesignRaisedButton", "MaterialDesignOutlinedButton", "SecondaryButtonStyle" })
            {
                var style = new Style(typeof(Button));
                style.Seal();
                application.Resources[key] = style;
            }
        }
        var view = new PlanWorkspaceView
        {
            PreferencesStore = new PlanWorkspacePreferencesStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "SqlXmlAnalyzer-layout-tests", Guid.NewGuid().ToString("N") + ".json"))
        };
        if (applyDefaults) view.ApplyPreferences(new());
        return view;
    }

    public sealed class EvidenceWorkspaceFixture
    {
        private EvidenceItemFixture? _selectedEvidence;
        public string SourceDetails { get; init; } = "";
        // Match the real VM: transient null selections during an ItemsSource refresh are ignored.
        public EvidenceItemFixture? SelectedEvidence { get => _selectedEvidence; set { if (value != null) _selectedEvidence = value; } }
        public IReadOnlyList<EvidenceItemFixture> Evidence => SelectedEvidence == null ? [] : [SelectedEvidence];
        public bool HasDiagnosticEvidence => Evidence.Count > 0;
        public bool HasSelectedEvidence => SelectedEvidence != null;
        public EvidenceSourceFixture SourceTarget { get; } = new();
    }

    public sealed class EvidenceItemFixture
    {
        public string Name => "输出行数";
        public string? Value { get; init; }
        public string State { get; init; } = "Missing";
        public string Source { get; init; } = "";
    }

    public sealed class EvidenceSourceFixture
    {
        public string Sql => "SELECT 1;";
        public string Xml => "<RelOp NodeId='1'/>";
    }

    private static void Arrange(FrameworkElement element, double width, double height = 700)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }
}
