using System;
using System.Globalization;
using System.Linq;
using System.Windows.Data;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.ViewModels;

namespace SqlXmlAnalyzer.Converters;

// Keeps the list's original process instances: selection is never keyed by SPID.
public sealed class DeadlockProcessRoleConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not DeadlockProcess process || values[1] is not DeadlockAnalysisOutput analysis
            || !analysis.Processes.Any(candidate => ReferenceEquals(candidate, process))) return "未采集";
        return (parameter as string) switch
        {
            "Identity" => DeadlockWorkspaceViewModel.ProcessIdentity(process),
            "Ecid" => DeadlockWorkspaceViewModel.Present(process.Ecid),
            _ => analysis.Graph.VictimProcessIds.Contains(process.Id) ? "受害者" : "参与进程"
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
