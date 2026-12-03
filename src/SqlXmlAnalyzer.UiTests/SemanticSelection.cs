namespace SqlXmlAnalyzer.UiTests;

public sealed record SelectionLifetime(string RunId, int ProcessId, long StartUtcTicks);
public sealed record SelectionReceipt(SelectionLifetime Lifetime, string SelectorId, string ItemId,
    string ContainerId, string ExpandedLabel, DateTimeOffset ObservedUtc, bool AlreadySelected);
public sealed record CurrentSelectionObservation(SelectionLifetime Lifetime, string SelectorId, string ItemId,
    string ContainerId, bool IsSelected, bool IsCollapsed, DateTimeOffset ObservedUtc);
public sealed record SelectionCompletion(SelectionReceipt Expanded, CurrentSelectionObservation Collapsed);

// Used by both the real UIA adapter and tool-only tree substitutes. No desktop fallback.
public interface ISelectionTree<T> where T : class
{
    string Identity(T node);
    string Name(T node);
    string Type(T node);
    T? Parent(T node);
    IEnumerable<T> Descendants(T node);
    bool SupportsSelectionItem(T node);
    T? SelectionContainer(T node);
}

public static class SemanticSelection
{
    // A failed observation must never retry the mutating action.
    public static SelectionCompletion SelectOnce(Action select, Func<SelectionReceipt> observeExpanded,
        Action collapse, Func<SelectionReceipt, CurrentSelectionObservation> observeCollapsed)
    {
        select();
        var receipt = observeExpanded();
        collapse();
        return new(receipt, observeCollapsed(receipt));
    }

    public static CurrentSelectionObservation VerifyCurrent<T>(ISelectionTree<T> tree, T scope,
        IReadOnlyList<T> selected, Func<T, bool> isSelected, SelectionLifetime lifetime,
        SelectionReceipt receipt, bool isCollapsed) where T : class
    {
        if (lifetime != receipt.Lifetime) throw Error("SELECTION_LIFETIME", "Run or application process changed");
        if (tree.Identity(scope) != receipt.SelectorId) throw Error("SELECTION_SELECTOR_CHANGED", tree.Identity(scope));
        if (!isCollapsed) throw Error("SELECTION_NOT_COLLAPSED", tree.Identity(scope));
        if (selected.Count == 0) throw Error("SELECTION_ZERO", "Current selection is empty");
        if (selected.Count != 1) throw Error("SELECTION_AMBIGUOUS", "Current selection count=" + selected.Count);
        var item = selected.Single();
        if (tree.Type(item) != "ListItem") throw Error("SELECTION_TYPE", tree.Type(item));
        RequireOwnership(tree, item, scope);
        string itemId = tree.Identity(item), containerId = tree.Identity(tree.SelectionContainer(item)!);
        if (itemId != receipt.ItemId) throw Error("SELECTION_ITEM_CHANGED", itemId);
        if (containerId != receipt.ContainerId) throw Error("SELECTION_CONTAINER_CHANGED", containerId);
        bool actualSelected = isSelected(item);
        if (!actualSelected) throw Error("SELECTION_NOT_SELECTED", itemId);
        // The expanded label is provenance, not a fresh collapsed-label observation.
        return new(lifetime, tree.Identity(scope), tree.Identity(item), tree.Identity(tree.SelectionContainer(item)!),
            actualSelected, isCollapsed, DateTimeOffset.UtcNow);
    }

    public static bool Within<T>(ISelectionTree<T> tree, T node, T scope) where T : class
    {
        var visited = new HashSet<string>();
        for (T? current = node; current != null; current = tree.Parent(current))
        {
            string id = tree.Identity(current);
            if (!visited.Add(id)) throw Error("SELECTION_HIERARCHY", "Cycle in provider ancestry");
            if (id == tree.Identity(scope)) return true;
        }
        return false;
    }

    public static void RequireOwnership<T>(ISelectionTree<T> tree, T item, T scope) where T : class
    {
        if (!tree.SupportsSelectionItem(item)) throw Error("SELECTION_PATTERN", tree.Identity(item));
        var container = tree.SelectionContainer(item);
        // A WPF internal List is valid; a sibling selector or unrelated popup is not.
        if (!Within(tree, item, scope) || container == null || !Within(tree, container, scope)
            || !Within(tree, item, container) || tree.Identity(container) == tree.Identity(item))
            throw Error("SELECTION_OWNERSHIP", $"item={tree.Identity(item)}; container={ (container == null ? "null" : tree.Identity(container)) }; scope={tree.Identity(scope)}");
    }

    public static T? Resolve<T>(ISelectionTree<T> tree, T scope, string exactLabel, bool awaitingExpansionItems) where T : class
    {
        var descendants = tree.Descendants(scope).ToArray();
        var labels = descendants.Where(n => tree.Name(n) == exactLabel && tree.Type(n) is "Text" or "ListItem").ToArray();
        var items = new Dictionary<string, T>();
        foreach (var label in labels)
        {
            if (!Within(tree, label, scope)) throw Error("SELECTION_OWNERSHIP", "Label outside selector");
            T? item = label;
            var visited = new HashSet<string>();
            while (item != null && tree.Identity(item) != tree.Identity(scope) && tree.Type(item) != "ListItem")
            {
                if (!visited.Add(tree.Identity(item))) throw Error("SELECTION_HIERARCHY", "Cycle above label");
                item = tree.Parent(item);
            }
            if (item == null || tree.Type(item) != "ListItem") throw Error("SELECTION_PATTERN", "Exact label has no ListItem ancestor");
            RequireOwnership(tree, item, scope);
            items.TryAdd(tree.Identity(item), item);
        }
        if (items.Count == 0)
        {
            // Only an expanded popup with no materialized items is a known pending state.
            if (awaitingExpansionItems && !descendants.Any(n => tree.Type(n) == "ListItem")) return null;
            throw Error("SELECTION_ZERO", $"Exact label={exactLabel}; no matching item; materialized={descendants.Length}");
        }
        if (items.Count != 1) throw Error("SELECTION_AMBIGUOUS", $"Exact label={exactLabel}; items={string.Join(",", items.Keys)}");
        return items.Values.Single();
    }

    public static string Label<T>(ISelectionTree<T> tree, T item) where T : class
    {
        var labels = tree.Descendants(item).Where(n => tree.Type(n) == "Text")
            .Select(tree.Name).Distinct(StringComparer.Ordinal).ToArray();
        if (labels.Length != 1) throw Error("SELECTION_LABEL", $"Expected one distinct child label; actual={labels.Length}; item={tree.Identity(item)}");
        return labels.Single();
    }

    public static void RequireSelected(string targetId, string selectedId, bool isSelected, string label, string expectedLabel)
    {
        if (targetId != selectedId || !isSelected || label != expectedLabel)
            throw Error("SELECTION_STATE", $"target={targetId}; selected={selectedId}; IsSelected={isSelected}; label={label}; expected={expectedLabel}");
    }

    private static ProbeIssue Error(string reason, string detail) => new("FAIL", "HARNESS_DEFECT", reason + ": " + detail);
}
