using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SqlXmlAnalyzer.Application.Experiments;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.ViewModels;

namespace SqlXmlAnalyzer.Views;

public partial class ExperimentWindow : Window
{
    private readonly Func<string, Task> _openPlan;
    public ExperimentViewModel Model { get; }
    public ExperimentWindow(ExperimentViewModel model, Func<string, Task> openPlan)
    {
        InitializeComponent(); Model = model; DataContext = model; _openPlan = openPlan;
        Closing += (_, e) => { if (model.IsBusy) { model.Cancel(); e.Cancel = true; } };
        Closed += (_, _) => Password.Clear();
    }
    private async void ProbeClick(object sender, RoutedEventArgs e) => await Model.ProbeAsync(Password.Password);
    private async void RunClick(object sender, RoutedEventArgs e)
    { string password = Password.Password; Password.Clear(); await Model.RunAsync(password); }
    private void CancelClick(object sender, RoutedEventArgs e) => Model.Cancel();
    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "实验档案|*.sqlexperiment" };
        if (dialog.ShowDialog(this) == true) await Model.ImportAsync(dialog.FileName);
    }
    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        if (Model.Report == null) return;
        var dialog = new SaveFileDialog { Filter = "原始实验档案（含 SQL 和参数，未脱敏）|*.sqlexperiment", FileName = "experiment-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") };
        if (dialog.ShowDialog(this) == true) await Model.SaveAsync(dialog.FileName);
    }
    private async void ShareClick(object sender, RoutedEventArgs e)
    {
        if (Model.Report == null) return;
        try
        {
            string preview = ExperimentArchive.CreateSharePreview(Model.Report);
            var window = new Window { Title = "分享摘要预览 · 核对后导出", Owner = this, Width = 850, Height = 650, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var panel = new DockPanel { Margin = new Thickness(12) };
            var approve = new Button { Content = "已核对这些内容，导出摘要", Margin = new Thickness(0, 8, 0, 0) };
            approve.Click += (_, _) => window.DialogResult = true;
            DockPanel.SetDock(approve, Dock.Bottom); panel.Children.Add(approve);
            panel.Children.Add(new TextBox { Text = preview, IsReadOnly = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto });
            window.Content = panel;
            if (window.ShowDialog() != true) return;
            var dialog = new SaveFileDialog { Filter = "已预览的实验摘要|*.json", FileName = "experiment-summary-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") };
            if (dialog.ShowDialog(this) == true) await Model.SaveAsync(dialog.FileName, preview);
        }
        catch (Exception ex) { MessageBox.Show(this, ExceptionPolicy.Describe(ex, "Experiment.SharePreview"), "导出失败"); }
    }
    private async Task ImportIndex(bool before)
    {
        var dialog = new OpenFileDialog { Filter = "数据库证据包|*.sqlevidence" };
        if (dialog.ShowDialog(this) == true) await Model.ImportIndexEvidenceAsync(dialog.FileName, before);
    }
    private async void BeforeIndexClick(object sender, RoutedEventArgs e) => await ImportIndex(true);
    private async void AfterIndexClick(object sender, RoutedEventArgs e) => await ImportIndex(false);
    private async void OpenPlanClick(object sender, RoutedEventArgs e)
    {
        if (Model.IsBusy || Model.SelectedSample?.ActualPlan is not { } xml) return;
        try { await _openPlan(xml); }
        catch (Exception ex) { MessageBox.Show(this, ExceptionPolicy.Describe(ex, "Experiment.OpenPlan"), "计划打开失败"); }
    }
}
