using System.Collections.Immutable;
using SqlXmlAnalyzer.Core.Models;

namespace SqlXmlAnalyzer.Core.Services;

public enum PlanGraphReadingMode { Overview, Branch }

public sealed record PlanGraphViewport(double Zoom, double CenterX, double CenterY);

public sealed record PlanGraphNavigationEntry(
    PlanGraphReadingMode Mode, PlanOperatorKey? Root, PlanOperatorKey? Selection,
    PlanGraphViewport Viewport, ImmutableHashSet<PlanOperatorKey> TemporaryExpanded, bool ShowWholePlan = false);

/// <summary>Source-local history. Each entry saves view state before a scope change.</summary>
public sealed class PlanGraphNavigationState
{
    private readonly Stack<PlanGraphNavigationEntry> _back = new();
    public PlanGraphNavigationEntry? Current { get; private set; }
    public bool CanGoBack => _back.Count > 0;
    public long Revision { get; private set; }

    public void Reset(PlanGraphNavigationEntry? entry)
    {
        _back.Clear();
        Current = entry;
        Revision++;
    }

    public void Update(PlanGraphNavigationEntry entry) => Current = entry;

    public long Navigate(PlanGraphNavigationEntry current, PlanGraphNavigationEntry destination)
    {
        _back.Push(current);
        Current = destination;
        return ++Revision;
    }

    public PlanGraphNavigationEntry? GoBack()
    {
        if (!_back.TryPop(out var previous)) return null;
        Current = previous;
        Revision++;
        return previous;
    }
}
