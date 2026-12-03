using System.Xml.Linq;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Core.ViewModels;

namespace SqlXmlAnalyzer.Services;

internal static class CollectedPlanSnapshotFactory
{
    internal static PlanSnapshot Create(CapturedPlan plan, XDocument document, string title, int versionNumber)
    {
        var snapshot = new TuningSessionService().CaptureSnapshot(document, null, versionNumber, plan.CollectedUtc.UtcDateTime);
        snapshot.Title = title;
        // The XML remains authoritative, including multi-statement batches and cache plans without QueryText.
        if (string.IsNullOrWhiteSpace(snapshot.StatementText) || snapshot.StatementText == "Unable to extract SQL statement")
            snapshot.StatementText = plan.QueryText ?? snapshot.StatementText;
        return snapshot;
    }
}
