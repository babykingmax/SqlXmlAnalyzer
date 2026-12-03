using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace SqlXmlAnalyzer.Views
{
    public partial class DeadlockWorkspaceView : UserControl
    {
        public DeadlockWorkspaceView()
        {
            InitializeComponent();
            SizeChanged += (_, _) =>
            {
                bool compact = Core.Services.WorkspaceInteractionService.Layout(ActualWidth, ActualHeight).Compact;
                if (_compact == compact) { ConstrainEvidenceHeight(); return; }
                RememberPanelWidths();
                _compact = compact;
                _leftOpen = !compact;
                _rightOpen = !compact;
                ApplyPanelLayout();
                ConstrainEvidenceHeight();
            };
            WorkspaceLayout.SizeChanged += (_, _) => ConstrainEvidenceHeight();
        }
        private bool? _compact;
        private bool _leftOpen = true, _rightOpen = true, _evidenceOpen = true;
        private double _leftWidth = 280, _rightWidth = 340, _evidenceHeight = 200;
        private IInputElement? _evidenceReturnFocus;

        public void MoveWorkspaceFocus(bool reverse)
        {
            FrameworkElement[] groups = [DeadlockProcessesList, DeadlockResourcesList, RelationsList, DeadlockPatternsListBox, EvidenceTabs];
            int current = System.Array.FindIndex(groups, element => element.IsKeyboardFocusWithin);
            if (EvidenceTabs.IsKeyboardFocusWithin) current = 4;
            int next = Core.Services.WorkspaceInteractionService.MoveSelection(groups.Length, current, reverse ? -1 : 1);
            if (next == 4) { OpenEvidence(); return; }
            if (next < 2) { _leftOpen = true; if (_compact == true) _rightOpen = false; }
            else
            {
                _rightOpen = true; if (_compact == true) _leftOpen = false;
                SelectionDetailsTabs.SelectedItem = next == 2 ? CurrentSelectionTab : DiagnosisTab;
            }
            ApplyPanelLayout();
            Services.WorkspaceAccessibility.Focus(groups[next]);
        }

        private void RememberPanelWidths()
        {
            if (_compact == true) return;
            if (DeadlockLeftColumn.ActualWidth > 0) _leftWidth = DeadlockLeftColumn.ActualWidth;
            if (DeadlockRightColumn.ActualWidth > 0) _rightWidth = DeadlockRightColumn.ActualWidth;
        }

        private void ApplyPanelLayout()
        {
            bool compact = _compact == true;
            DeadlockLeftColumn.Width = new GridLength(!compact && _leftOpen ? _leftWidth : 0);
            DeadlockRightColumn.Width = new GridLength(!compact && _rightOpen ? _rightWidth : 0);
            LeftSplitterColumn.Width = new GridLength(!compact && _leftOpen ? 5 : 0);
            RightSplitterColumn.Width = new GridLength(!compact && _rightOpen ? 5 : 0);
            LeftSplitter.Visibility = !compact && _leftOpen ? Visibility.Visible : Visibility.Collapsed;
            RightSplitter.Visibility = !compact && _rightOpen ? Visibility.Visible : Visibility.Collapsed;
            ObjectPanel.Visibility = _leftOpen ? Visibility.Visible : Visibility.Collapsed;
            DetailPanel.Visibility = _rightOpen ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumn(ObjectPanel, compact ? 2 : 0);
            Grid.SetColumn(DetailPanel, compact ? 2 : 4);
            ObjectPanel.Width = compact ? System.Math.Max(100, System.Math.Min(360, ActualWidth - 16)) : double.NaN;
            DetailPanel.Width = compact ? System.Math.Max(100, System.Math.Min(400, ActualWidth - 16)) : double.NaN;
            ObjectPanel.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
            DetailPanel.HorizontalAlignment = compact ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            ToggleLeftBtn.Content = _leftOpen ? "收起进程" : "进程／资源";
            ToggleRightBtn.Content = _rightOpen ? "收起详情" : "对象／诊断";
        }

        private void ConstrainEvidenceHeight()
        {
            if (WorkspaceLayout.ActualHeight <= 0) return;
            EvidenceRow.MaxHeight = System.Math.Max(80, ActualHeight < 500
                ? WorkspaceLayout.ActualHeight - 160
                : WorkspaceLayout.ActualHeight * 0.6);
            EvidenceRow.MinHeight = _evidenceOpen ? 80 : 0;
            if (_evidenceOpen && EvidenceRow.Height.Value > EvidenceRow.MaxHeight)
                EvidenceRow.Height = new GridLength(EvidenceRow.MaxHeight);
        }

        private void ToggleEvidence_Click(object sender, RoutedEventArgs e)
        {
            if (!_evidenceOpen) { OpenEvidence(); return; }
            _evidenceHeight = EvidenceRow.ActualHeight;
            _evidenceOpen = false;
            EvidenceRow.MinHeight = 0;
            EvidenceTabs.Visibility = EvidenceSplitter.Visibility = Visibility.Collapsed;
            EvidenceRow.Height = EvidenceSplitterRow.Height = new GridLength(0);
            EvidenceToggle.Content = "打开证据";
            if (_evidenceReturnFocus is UIElement { IsVisible: true } element) element.Focus();
            else EvidenceToggle.Focus();
        }

        private void SqlWrapChanged(object sender, RoutedEventArgs e)
        {
            if (SqlEvidenceReader != null) SqlEvidenceReader.TextWrapping = SqlWrapToggle.IsChecked == true ? TextWrapping.Wrap : TextWrapping.NoWrap;
        }

        public ColumnDefinition LeftColumn => DeadlockLeftColumn;
        public ColumnDefinition RightColumn => DeadlockRightColumn;
        public ListView ProcessesList => DeadlockProcessesList;
        public ListView ResourcesList => DeadlockResourcesList;
        public ListBox PatternsListBox => DeadlockPatternsListBox;
        public ComboBox XelSelector => XelDeadlockSelector;
        public Button ToggleLeftButton => ToggleLeftBtn;
        public Button ToggleRightButton => ToggleRightBtn;
        public ToggleButton PlaybackModeToggleButton => PlaybackModeToggle;
        public Border CanvasBorder => DeadlockCanvasBorder;
        public Canvas GraphCanvas => DeadlockGraphCanvas;
        public ScaleTransform ScaleTransform => DeadlockScaleTransform;
        public TranslateTransform TranslateTransform => DeadlockTranslateTransform;
        public DeadlockPlaybackControl Playback => PlaybackControl;

        public event SelectionChangedEventHandler? ProcessesSelectionChanged;
        public event SelectionChangedEventHandler? ResourcesSelectionChanged;
        public event SelectionChangedEventHandler? XelSelectionChanged;
        public event RoutedEventHandler? XelSearchRequested;
        public event RoutedEventHandler? LaqEvidenceRequested;
        public event RoutedEventHandler? LocateSelectionRequested;

        public void OpenEvidence()
        {
            if (!EvidenceTabs.IsKeyboardFocusWithin) _evidenceReturnFocus = Keyboard.FocusedElement;
            if (!_evidenceOpen) EvidenceRow.Height = new GridLength(System.Math.Max(100, _evidenceHeight));
            _evidenceOpen = true;
            EvidenceTabs.Visibility = EvidenceSplitter.Visibility = Visibility.Visible;
            EvidenceSplitterRow.Height = new GridLength(5);
            EvidenceToggle.Content = "收起证据";
            ConstrainEvidenceHeight();
            UpdateLayout();
            (EvidenceTabs.SelectedIndex == 0 ? SqlEvidenceReader : EvidenceTabs.SelectedIndex == 1 ? StackEvidenceReader : XmlEvidenceReader).Focus();
        }

        private void OpenEvidence_Click(object sender, RoutedEventArgs e) => OpenEvidence();
        private void LocateSelection_Click(object sender, RoutedEventArgs e) => LocateSelectionRequested?.Invoke(this, e);
        private void RelationEndpoint_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is Core.ViewModels.MainViewModel model && sender is Button { DataContext: Core.ViewModels.DeadlockRelationRow row, Tag: string endpoint })
            {
                model.DeadlockWorkspace.OpenRelationEndpoint(row, endpoint);
                // The endpoint buttons become unavailable after leaving a relation.
                // Keep keyboard navigation on the newly selected object's facts.
                SelectionFactsReader.Focus();
            }
        }

        private void LocateVictim_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not Core.ViewModels.MainViewModel model) return;
            var victim = VictimSelector.SelectedItem as DeadlockProcess ?? System.Linq.Enumerable.FirstOrDefault(model.DeadlockWorkspace.KnownVictims);
            if (victim == null) return;
            model.DeadlockWorkspace.SelectProcess(victim);
            LocateSelectionRequested?.Invoke(this, e);
        }
        public event RoutedEventHandler? ToggleLeftClicked;
        public event RoutedEventHandler? ToggleRightClicked;
        public event RoutedEventHandler? ZoomToFitClicked;
        public event RoutedEventHandler? PlaybackModeChecked;
        public event RoutedEventHandler? PlaybackModeUnchecked;
        public event RoutedEventHandler? CopyDeadlockMermaidClicked;
        public event RoutedEventHandler? OpenDeadlockMermaidClicked;
        public event SelectionChangedEventHandler? PatternsSelectionChanged;

        private void DeadlockProcessesList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            ProcessesSelectionChanged?.Invoke(sender, e);

        private void DeadlockResourcesList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            ResourcesSelectionChanged?.Invoke(sender, e);

        private void XelDeadlockSelector_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            XelSelectionChanged?.Invoke(sender, e);

        private void XelSearch_Click(object sender, RoutedEventArgs e) => XelSearchRequested?.Invoke(sender, e);

        private void LaqEvidence_Click(object sender, RoutedEventArgs e) => LaqEvidenceRequested?.Invoke(sender, e);

        private void ToggleLeft_Click(object sender, RoutedEventArgs e)
        {
            RememberPanelWidths();
            if (_compact != true) ToggleLeftClicked?.Invoke(sender, e);
            _leftOpen = !_leftOpen;
            if (_compact == true && _leftOpen) _rightOpen = false;
            ApplyPanelLayout();
            if (!_leftOpen) ToggleLeftBtn.Focus();
        }

        private void ToggleRight_Click(object sender, RoutedEventArgs e)
        {
            RememberPanelWidths();
            if (_compact != true) ToggleRightClicked?.Invoke(sender, e);
            _rightOpen = !_rightOpen;
            if (_compact == true && _rightOpen) _leftOpen = false;
            ApplyPanelLayout();
            if (!_rightOpen) ToggleRightBtn.Focus();
        }

        private void ZoomToFitDeadlock_Click(object sender, RoutedEventArgs e) =>
            ZoomToFitClicked?.Invoke(sender, e);

        private void PlaybackModeToggle_Checked(object sender, RoutedEventArgs e) =>
            PlaybackModeChecked?.Invoke(sender, e);

        private void PlaybackModeToggle_Unchecked(object sender, RoutedEventArgs e) =>
            PlaybackModeUnchecked?.Invoke(sender, e);

        private void CopyDeadlockMermaid_Click(object sender, RoutedEventArgs e) =>
            CopyDeadlockMermaidClicked?.Invoke(sender, e);

        private void OpenDeadlockMermaidInBrowser_Click(object sender, RoutedEventArgs e) =>
            OpenDeadlockMermaidClicked?.Invoke(sender, e);

        private void DeadlockPatternsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
            PatternsSelectionChanged?.Invoke(sender, e);
    }
}
