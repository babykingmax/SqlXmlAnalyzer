using System.Windows;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.ViewModels;
using SqlXmlAnalyzer.Views;

namespace SqlXmlAnalyzer;

public partial class MainWindow
{
    private ExperimentWindow? _experimentWindow;
    private void OpenExperiments(object sender, RoutedEventArgs args)
    {
        if (!Core.Configuration.EnhancementAvailability.Current.ExperimentsEnabled) return;
        try
        {
            if (_experimentWindow != null) { _experimentWindow.Activate(); return; }
            var window = new ExperimentWindow(new ExperimentViewModel(), xml =>
                ExternalPlanOpen.OpenAsync(xml, "受控实验 · 独立诊断实际计划", AnalyzeExecutionPlanDocumentAsync)) { Owner = this };
            _experimentWindow = window; window.Closed += (_, _) => _experimentWindow = null; window.Show();
        }
        catch (Exception ex) { MessageBox.Show(this, ExceptionPolicy.Describe(ex, "Experiment.OpenWindow"), "受控实验"); }
    }
}
