using System.Collections.Immutable;
using SqlXmlAnalyzer.Core.Models;

namespace SqlXmlAnalyzer.Core.Services;

/// <summary>A value snapshot of the complete loaded scope. It never references live graph cards.</summary>
public sealed record PlanGraphSnapshotNode(
    PlanOperatorKey Key, PlanOperatorKey? Parent, string Operator, string Object,
    double X, double Y, int ProblemCount = 0);

public sealed class PlanGraphSnapshot
{
    public ImmutableArray<PlanGraphSnapshotNode> Nodes { get; }
    public ImmutableDictionary<PlanOperatorKey, PlanGraphSnapshotNode> ByKey { get; }
    public ImmutableDictionary<PlanOperatorKey, ImmutableArray<PlanOperatorKey>> Children { get; }
    public ImmutableDictionary<PlanOperatorKey, int> DescendantCounts { get; }
    public ImmutableArray<PlanOperatorKey> Roots { get; }
    public PlanGraphCardMetrics CardMetrics { get; }

    public PlanGraphSnapshot(IEnumerable<PlanGraphSnapshotNode> nodes, PlanGraphCardMetrics? cardMetrics = null)
    {
        CardMetrics = cardMetrics ?? PlanGraphNodeMetrics.Standard;
        Nodes = nodes.ToImmutableArray();
        if (Nodes.Select(node => node.Key.QueryPlan).Distinct().Take(2).Count() > 1)
            throw new ArgumentException("A snapshot describes one complete QueryPlan.", nameof(nodes));
        ByKey = Nodes.ToImmutableDictionary(node => node.Key);
        var children = Nodes.ToDictionary(node => node.Key, _ => new List<PlanOperatorKey>());
        var roots = ImmutableArray.CreateBuilder<PlanOperatorKey>();
        foreach (var node in Nodes)
        {
            if (node.Parent is { } parent && ByKey.ContainsKey(parent))
            {
                if (parent.QueryPlan != node.Key.QueryPlan)
                    throw new ArgumentException("A graph edge cannot cross query-plan identity.", nameof(nodes));
                children[parent].Add(node.Key);
            }
            else roots.Add(node.Key);
        }
        Roots = roots.ToImmutable();
        Children = children.ToImmutableDictionary(pair => pair.Key, pair => pair.Value.ToImmutableArray());
        var traversal = new List<PlanOperatorKey>(Nodes.Length);
        var pending = new Stack<PlanOperatorKey>(Roots.Reverse());
        var visited = new HashSet<PlanOperatorKey>();
        while (pending.TryPop(out var key))
        {
            if (!visited.Add(key)) throw new ArgumentException("Graph snapshot must be a forest.", nameof(nodes));
            traversal.Add(key);
            foreach (var child in Children[key].Reverse()) pending.Push(child);
        }
        if (visited.Count != Nodes.Length) throw new ArgumentException("Graph snapshot contains a cycle.", nameof(nodes));
        var counts = new Dictionary<PlanOperatorKey, int>(Nodes.Length);
        for (int index = traversal.Count - 1; index >= 0; index--)
        {
            var key = traversal[index];
            counts[key] = Children[key].Sum(child => counts[child] + 1);
        }
        DescendantCounts = counts.ToImmutableDictionary();
    }
}

public enum PlanGraphBoundaryReason { Parent, Depth, Capacity, Collapsed }

public sealed record PlanGraphSliceBoundary(
    PlanOperatorKey VisibleKey, PlanOperatorKey DestinationKey, int InputOrdinal,
    int HiddenNodeCount, PlanGraphBoundaryReason Reason);

public sealed record PlanGraphSlice(
    PlanOperatorKey Root, ImmutableArray<PlanOperatorKey> Keys,
    ImmutableArray<PlanGraphSliceBoundary> Boundaries, int HiddenDescendantCount);

public sealed class PlanGraphSliceService
{
    public const int MaximumVisibleNodes = 64;
    public const int DescendantDepth = 3;

    /// <summary>Small plans retain all depths; large plans use three input levels and at most 64 cards.</summary>
    public PlanGraphSlice Create(PlanGraphSnapshot snapshot, PlanOperatorKey root,
        IReadOnlySet<PlanOperatorKey>? collapsed = null, IReadOnlySet<PlanOperatorKey>? temporaryExpanded = null,
        bool includeAllRoots = false)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!snapshot.ByKey.ContainsKey(root)) throw new ArgumentException("Root is outside this snapshot.", nameof(root));
        var keys = ImmutableArray.CreateBuilder<PlanOperatorKey>();
        var boundaries = ImmutableArray.CreateBuilder<PlanGraphSliceBoundary>();
        var pending = new Queue<(PlanOperatorKey Key, int Depth)>();
        bool smallPlan = snapshot.Nodes.Length <= MaximumVisibleNodes;
        var roots = includeAllRoots && smallPlan ? snapshot.Roots : ImmutableArray.Create(root);
        foreach (var entry in roots) pending.Enqueue((entry, 0));
        int admitted = roots.Length;
        while (pending.TryDequeue(out var current))
        {
            keys.Add(current.Key);
            var children = snapshot.Children[current.Key];
            bool isCollapsed = collapsed?.Contains(current.Key) == true && temporaryExpanded?.Contains(current.Key) != true;
            for (int index = 0; index < children.Length; index++)
            {
                var child = children[index];
                var reason = isCollapsed ? PlanGraphBoundaryReason.Collapsed
                    : !smallPlan && current.Depth >= DescendantDepth ? PlanGraphBoundaryReason.Depth
                    : admitted >= MaximumVisibleNodes ? PlanGraphBoundaryReason.Capacity : (PlanGraphBoundaryReason?)null;
                if (reason.HasValue)
                    boundaries.Add(new(current.Key, child, index + 1, 1 + snapshot.DescendantCounts[child], reason.Value));
                else
                {
                    pending.Enqueue((child, current.Depth + 1));
                    admitted++;
                }
            }
        }
        if (snapshot.ByKey[root].Parent is { } parent && snapshot.ByKey.ContainsKey(parent))
            boundaries.Insert(0, new(root, parent, 0, 0, PlanGraphBoundaryReason.Parent));
        return new(root, keys.ToImmutable(), boundaries.ToImmutable(), roots.Sum(key => snapshot.DescendantCounts[key] + 1) - keys.Count);
    }

    public ImmutableHashSet<PlanOperatorKey> AncestorsToReveal(PlanGraphSnapshot snapshot, PlanOperatorKey target,
        IReadOnlySet<PlanOperatorKey> collapsed)
    {
        var result = ImmutableHashSet.CreateBuilder<PlanOperatorKey>();
        var node = snapshot.ByKey[target];
        while (node.Parent is { } parent && snapshot.ByKey.TryGetValue(parent, out node!))
            if (collapsed.Contains(parent)) result.Add(parent);
        return result.ToImmutable();
    }
}
