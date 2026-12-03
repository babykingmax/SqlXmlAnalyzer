using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

// Substitutes prove the locator policy only; they do not certify a real UI workflow.
public sealed class SemanticSelectionTests
{
    private sealed class Node(string id, string type, string name = "")
    {
        public string Id = id, Type = type, Name = name;
        public Node? Parent, Container;
        public bool Selection = false;
        public List<Node> Children = [];
        public Node Add(Node node) { Children.Add(node); node.Parent = this; return node; }
    }
    private sealed class Tree : ISelectionTree<Node>
    {
        public bool RejectDescendants;
        public string Identity(Node n) => n.Id;
        public string Name(Node n) => n.Name;
        public string Type(Node n) => n.Type;
        public Node? Parent(Node n) => n.Parent;
        public IEnumerable<Node> Descendants(Node n) => RejectDescendants
            ? throw new InvalidOperationException("Collapsed popup descendants must not be read")
            : n.Children.SelectMany(c => new[] { c }.Concat(Descendants(c)));
        public bool SupportsSelectionItem(Node n) => n.Selection;
        public Node? SelectionContainer(Node n) => n.Container;
    }
    private readonly Tree _tree = new();
    [Fact]
    public void VerifyCurrent_CollapseRemovesLabelsWithoutChangingActualSelection()
    {
        var (combo, list, item) = Example();
        var lifetime = new SelectionLifetime("run", 42, 100);
        var receipt = new SelectionReceipt(lifetime, combo.Id, item.Id, list.Id,
            SemanticSelection.Label(_tree, item), DateTimeOffset.UtcNow, true);
        item.Children.Clear();
        _tree.RejectDescendants = true;
        var actual = SemanticSelection.VerifyCurrent(_tree, combo, new[] { item }, _ => true, lifetime, receipt, true);
        Assert.Equal(item.Id, actual.ItemId);
        Assert.True(actual.IsSelected);
        Assert.True(actual.IsCollapsed);
    }
    [Theory]
    [InlineData("zero", "SELECTION_ZERO")]
    [InlineData("multiple", "SELECTION_AMBIGUOUS")]
    [InlineData("other-item", "SELECTION_ITEM_CHANGED")]
    [InlineData("false", "SELECTION_NOT_SELECTED")]
    [InlineData("pattern", "SELECTION_PATTERN")]
    [InlineData("foreign", "SELECTION_OWNERSHIP")]
    [InlineData("selector", "SELECTION_SELECTOR_CHANGED")]
    [InlineData("container", "SELECTION_CONTAINER_CHANGED")]
    [InlineData("expanded", "SELECTION_NOT_COLLAPSED")]
    [InlineData("lifetime", "SELECTION_LIFETIME")]
    public void VerifyCurrent_RejectsChangedOrInvalidLiveState(string change, string reason)
    {
        var (combo, list, item) = Example();
        var lifetime = new SelectionLifetime("run", 42, 100);
        var receipt = new SelectionReceipt(lifetime, combo.Id, item.Id, list.Id, "1", DateTimeOffset.UtcNow, true);
        Node[] selected = [item];
        switch (change)
        {
            case "zero": selected = []; break;
            case "multiple": selected = [item, item]; break;
            case "other-item": item.Id = "other"; break;
            case "pattern": item.Selection = false; break;
            case "foreign": item.Container = new("foreign", "List"); break;
            case "selector": combo.Id = "recreated"; break;
            case "container": list.Id = "recreated"; break;
            case "lifetime": lifetime = lifetime with { StartUtcTicks = 101 }; break;
        }
        Assert.Contains(reason, Assert.Throws<ProbeIssue>(() => SemanticSelection.VerifyCurrent(
            _tree, combo, selected, _ => change != "false", lifetime, receipt, change != "expanded")).Message);
    }
    [Fact]
    public void VerifyCurrent_ProviderFailureIsNotConvertedToTimeout()
    {
        var (combo, list, item) = Example();
        var lifetime = new SelectionLifetime("run", 42, 100);
        var receipt = new SelectionReceipt(lifetime, combo.Id, item.Id, list.Id, "1", DateTimeOffset.UtcNow, false);
        Assert.Throws<UnauthorizedAccessException>(() => SemanticSelection.VerifyCurrent(_tree, combo,
            new[] { item }, _ => throw new UnauthorizedAccessException("denied"), lifetime, receipt, true));
        Assert.Throws<FlaUI.Core.Exceptions.ElementNotAvailableException>(() => SemanticSelection.VerifyCurrent(_tree, combo,
            new[] { item }, _ => throw new FlaUI.Core.Exceptions.ElementNotAvailableException(), lifetime, receipt, true));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectOnce_CollapseAndLaterVerificationNeverRepeatSelection(bool failAfterCollapse)
    {
        var (combo, list, item) = Example();
        var lifetime = new SelectionLifetime("run", 42, 100);
        int selections = 0, collapses = 0;
        var receipt = new SelectionReceipt(lifetime, combo.Id, item.Id, list.Id, "1", DateTimeOffset.UtcNow, true);
        CurrentSelectionObservation Read(SelectionReceipt observed) => SemanticSelection.VerifyCurrent(_tree,
            combo, new[] { item }, _ => !failAfterCollapse, lifetime, observed, collapses == 1);
        SelectionCompletion Execute() => SemanticSelection.SelectOnce(() => selections++, () => receipt,
            () => { collapses++; item.Children.Clear(); _tree.RejectDescendants = true; }, Read);
        if (failAfterCollapse) Assert.Throws<ProbeIssue>(Execute);
        else
        {
            var completed = Execute();
            Assert.True(completed.Expanded.AlreadySelected);
            Assert.True(Read(completed.Expanded).IsSelected);
        }
        Assert.Equal(1, selections);
        Assert.Equal(1, collapses);
    }
    [Fact]
    public void Label_ExpandedAmbiguousLabelsStillFail()
    {
        var (_, _, item) = Example(); item.Add(new Node("other", "Text", "2"));
        Assert.Contains("SELECTION_LABEL", Assert.Throws<ProbeIssue>(() => SemanticSelection.Label(_tree, item)).Message);
    }
    private static (Node combo, Node list, Node item) Example()
    {
        var combo = new Node("combo", "ComboBox");
        var list = combo.Add(new Node("internal", "List"));
        var item = list.Add(new Node("item", "ListItem", "PlanBatch object") { Selection = true, Container = list });
        item.Add(new Node("decorator", "Pane")).Add(new Node("presenter", "Custom")).Add(new Node("text", "Text", "1"));
        return (combo, list, item);
    }

    [Fact]
    public void Resolve_ExactTextFindsNonDirectAncestorAndInternalSelectionContainer()
    {
        var (combo, _, item) = Example();
        Assert.Same(item, SemanticSelection.Resolve(_tree, combo, "1", false));
        Assert.Equal("1", SemanticSelection.Label(_tree, item));
    }
    [Fact]
    public void Resolve_DuplicateLabelsInOneItemDeduplicateByIdentity()
    {
        var (combo, _, item) = Example(); item.Add(new Node("text2", "Text", "1"));
        Assert.Same(item, SemanticSelection.Resolve(_tree, combo, "1", false));
        Assert.Equal("1", SemanticSelection.Label(_tree, item));
    }
    [Fact]
    public void Resolve_OutsideSameLabelIsNotSearched()
    {
        var desktop = new Node("desktop", "Pane"); var (combo, _, item) = Example(); desktop.Add(combo);
        var other = desktop.Add(new Node("other", "ComboBox"));
        other.Add(new Node("outside", "ListItem", "1") { Selection = true, Container = other });
        Assert.Same(item, SemanticSelection.Resolve(_tree, combo, "1", false));
        item.Children.Clear(); Assert.Contains("SELECTION_ZERO", Assert.Throws<ProbeIssue>(() => SemanticSelection.Resolve(_tree, combo, "1", true)).Message);
    }
    [Fact]
    public void Resolve_TwoItemsWithSameLabelAreAmbiguousEvenWhileLoading()
    {
        var (combo, list, _) = Example();
        list.Add(new Node("duplicate", "ListItem") { Selection = true, Container = list }).Add(new Node("t2", "Text", "1"));
        Assert.Contains("SELECTION_AMBIGUOUS", Assert.Throws<ProbeIssue>(() => SemanticSelection.Resolve(_tree, combo, "1", true)).Message);
    }
    [Fact]
    public void Resolve_MissingSelectionItemIsNotPending()
    {
        var (combo, _, item) = Example(); item.Selection = false;
        Assert.Contains("SELECTION_PATTERN", Assert.Throws<ProbeIssue>(() => SemanticSelection.Resolve(_tree, combo, "1", true)).Message);
    }
    [Fact]
    public void Resolve_WrongSelectionContainerIsNotPending()
    {
        var (combo, _, item) = Example(); item.Container = new Node("other", "List");
        Assert.Contains("SELECTION_OWNERSHIP", Assert.Throws<ProbeIssue>(() => SemanticSelection.Resolve(_tree, combo, "1", true)).Message);
    }
    [Fact]
    public void Resolve_ContainerMustAlsoBeAncestorOfItem()
    {
        var (combo, _, item) = Example(); item.Container = combo.Add(new Node("siblingList", "List"));
        Assert.Contains("SELECTION_OWNERSHIP", Assert.Throws<ProbeIssue>(() => SemanticSelection.Resolve(_tree, combo, "1", true)).Message);
    }
    [Fact]
    public void Resolve_MissingContainerIsNotPending()
    {
        var (combo, _, item) = Example(); item.Container = null;
        Assert.Contains("SELECTION_OWNERSHIP", Assert.Throws<ProbeIssue>(() => SemanticSelection.Resolve(_tree, combo, "1", true)).Message);
    }
    [Fact]
    public void Resolve_LateItemsPendingOnlyWhileKnownExpansionLoads()
    {
        var (combo, list, item) = Example(); list.Children.Clear();
        Assert.Null(SemanticSelection.Resolve(_tree, combo, "1", true));
        Assert.Contains("SELECTION_ZERO", Assert.Throws<ProbeIssue>(() => SemanticSelection.Resolve(_tree, combo, "1", false)).Message);
        list.Add(item); Assert.Same(item, SemanticSelection.Resolve(_tree, combo, "1", true));
    }
    [Fact]
    public void Resolve_FuzzyLabelIsRejectedImmediatelyForMaterializedItems()
    {
        var (combo, _, _) = Example();
        Assert.Contains("SELECTION_ZERO", Assert.Throws<ProbeIssue>(() => SemanticSelection.Resolve(_tree, combo, "11", true)).Message);
    }
    [Fact]
    public void Resolve_TextWithoutItemCannotBecomePending()
    {
        var combo = new Node("combo", "ComboBox"); combo.Add(new Node("t", "Text", "1"));
        Assert.Contains("SELECTION_PATTERN", Assert.Throws<ProbeIssue>(() => SemanticSelection.Resolve(_tree, combo, "1", true)).Message);
    }
    [Theory]
    [InlineData("other", true, "1")]
    [InlineData("item", false, "1")]
    [InlineData("item", true, "2")]
    public void Selection_ActualStateMismatchDoesNotPass(string selected, bool isSelected, string label)
        => Assert.Contains("SELECTION_STATE", Assert.Throws<ProbeIssue>(() => SemanticSelection.RequireSelected("item", selected, isSelected, label, "1")).Message);
    [Fact]
    public void Selection_ActualStatePassesWhenAllThreeFactsMatch()
        => SemanticSelection.RequireSelected("item", "item", true, "1", "1");
    [Fact]
    public void Resolve_PermissionFailurePropagates()
    {
        var tree = new DeniedTree();
        Assert.Throws<UnauthorizedAccessException>(() => SemanticSelection.Resolve(tree, new object(), "1", true));
    }
    private sealed class DeniedTree : ISelectionTree<object>
    {
        public string Identity(object n) => "id";
        public string Name(object n) => "1";
        public string Type(object n) => "Text";
        public object? Parent(object n) => null;
        public IEnumerable<object> Descendants(object n) => throw new UnauthorizedAccessException("UIA denied");
        public bool SupportsSelectionItem(object n) => false;
        public object? SelectionContainer(object n) => null;
    }
}
