using System.Windows;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.ViewModels;
using SqlXmlAnalyzer.Views;

namespace SqlXmlAnalyzer;

public partial class MainWindow
{
    private DatabaseEvidenceWindow? _evidenceWindow;
    private Services.ExternalPlanOpenService? _externalPlanOpen;
    private Services.ExternalPlanOpenService ExternalPlanOpen => _externalPlanOpen ??= new(_analysisSessions);
    private void OpenDatabaseEvidence(object sender, RoutedEventArgs args)
    {
        if (!Core.Configuration.EnhancementAvailability.Current.CollectionEnabled) return;
        try
        {
            if (_evidenceWindow != null) { _evidenceWindow.Activate(); return; }
            var window = new DatabaseEvidenceWindow(new DatabaseEvidenceViewModel(), OpenCollectedPlanAsync) { Owner = this };
            _evidenceWindow = window;
            window.Closed += (_, _) => _evidenceWindow = null;
            window.Show();
        }
        catch (Exception ex) { MessageBox.Show(this, ExceptionPolicy.Describe(ex, "Collection.OpenWindow"), "数据库证据"); }
    }

    private async Task OpenCollectedPlanAsync(CapturedPlan plan, string target)
    {
        var database = _evidenceWindow?.Model.Capture?.Database;
        string name = $"{database?.Server}/{database?.Database} [DB ID {database?.DatabaseId}, GUID {database?.DatabaseGuid ?? "未知"}] {plan.Source} {plan.QueryId}/{plan.PlanId} [{plan.CollectedUtc:u}]";
        if (target is "A" or "B")
        {
            var previous = target == "A" ? ViewModel.PlanA : ViewModel.PlanB;
            await ExternalPlanOpen.SetComparisonAsync(plan.Xml, target, document =>
            {
                var snapshot = Services.CollectedPlanSnapshotFactory.Create(plan, document, name, ViewModel.TuningHistory.Count + 1);
                ViewModel.TuningHistory.Add(snapshot);
                if (target == "A") ViewModel.PlanA = snapshot; else ViewModel.PlanB = snapshot;
                ViewModel.StatusText = "已将采集计划设为 " + target + "；在现有 A/B 工作区比较。";
            }, () => ReferenceEquals(previous, target == "A" ? ViewModel.PlanA : ViewModel.PlanB),
                detail => ViewModel.StatusText = detail);
            return;
        }
        await ExternalPlanOpen.OpenAsync(plan.Xml, name, AnalyzeExecutionPlanDocumentAsync);
    }
}
