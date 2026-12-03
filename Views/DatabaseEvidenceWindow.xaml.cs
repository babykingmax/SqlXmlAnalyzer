using System.Windows;
using Microsoft.Win32;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.ViewModels;

namespace SqlXmlAnalyzer.Views;

public partial class DatabaseEvidenceWindow : Window
{
    private readonly Func<CapturedPlan, string, Task> _openPlan;
    public DatabaseEvidenceViewModel Model { get; }
    public DatabaseEvidenceWindow(DatabaseEvidenceViewModel model, Func<CapturedPlan, string, Task> openPlan)
    {
        InitializeComponent();
        Model = model; DataContext = model; _openPlan = openPlan;
        Closing += (_, args) => { if (Model.IsBusy) { Model.Cancel(); args.Cancel = true; } };
        Closed += (_, _) => Password.Clear();
    }
    private async void CollectClick(object sender, RoutedEventArgs args)
    {
        if (HasValidationError(this)) { MessageBox.Show(this, "请修正红框中的时间或连接设置。", "输入无效"); return; }
        string password = Password.Password; Password.Clear();
        await Model.CollectAsync(password);
    }
    private static bool HasValidationError(DependencyObject element)
    {
        if (System.Windows.Controls.Validation.GetHasError(element)) return true;
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(element); i++)
            if (HasValidationError(System.Windows.Media.VisualTreeHelper.GetChild(element, i))) return true;
        return false;
    }
    private void CancelClick(object sender, RoutedEventArgs args) => Model.Cancel();
    private async void ImportClick(object sender, RoutedEventArgs args)
    {
        var dialog = new OpenFileDialog { Filter = "数据库证据包|*.sqlevidence" };
        if (dialog.ShowDialog(this) == true) await Model.ImportAsync(dialog.FileName);
    }
    private async void SaveClick(object sender, RoutedEventArgs args)
    {
        if (Model.Capture == null) return;
        var dialog = new SaveFileDialog { Filter = "原始数据库证据包（含 SQL，未脱敏）|*.sqlevidence", FileName = "evidence-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".sqlevidence" };
        if (dialog.ShowDialog(this) == true) await Model.SaveAsync(dialog.FileName);
    }
    private async Task Open(string target)
    {
        if (Model.SelectedPlan is not { } plan || Model.IsBusy) return;
        try { await _openPlan(plan, target); }
        catch (Exception ex) { MessageBox.Show(this, ExceptionPolicy.Describe(ex, "Collection.OpenPlan"), "计划打开失败"); }
    }
    private async void OpenPlanClick(object sender, RoutedEventArgs args) => await Open("Open");
    private async void PlanAClick(object sender, RoutedEventArgs args) => await Open("A");
    private async void PlanBClick(object sender, RoutedEventArgs args) => await Open("B");
}
