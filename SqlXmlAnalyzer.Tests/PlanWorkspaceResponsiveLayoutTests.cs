using FluentAssertions;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanWorkspaceResponsiveLayoutTests
{
    [Theory]
    [InlineData(1440)]
    [InlineData(1920)]
    public void Wide_DefaultKeepsGraphAndFactsWithIssuesClosed(double width)
    {
        var layout = PlanWorkspaceLayoutService.Calculate(width);
        layout.Mode.Should().Be(PlanWorkspaceLayoutMode.Wide);
        layout.LeftWidth.Should().Be(0);
        layout.RightWidth.Should().Be(320);
        layout.ShowGraph.Should().BeTrue();
    }

    [Theory]
    [InlineData(1100)]
    [InlineData(1439)]
    public void Medium_IssuesUseAnOverlayWhileFactsRemainDocked(double width)
    {
        var initial = PlanWorkspaceLayoutService.Calculate(width);
        initial.ShowIssues.Should().BeFalse();
        initial.ShowDetails.Should().BeTrue();
        var issues = PlanWorkspaceLayoutService.Calculate(width, leftOpen: true, activePane: PlanWorkspacePane.Issues);
        issues.ShowIssues.Should().BeTrue();
        issues.IssuesOverlay.Should().BeTrue();
        issues.LeftDockWidth.Should().Be(0);
        issues.ShowDetails.Should().BeTrue();
        issues.ShowGraph.Should().BeTrue();
    }

    [Theory]
    [InlineData(PlanWorkspacePane.Graph, true, false, false)]
    [InlineData(PlanWorkspacePane.Issues, true, true, false)]
    [InlineData(PlanWorkspacePane.Details, true, false, true)]
    public void Narrow_KeepsTheGraphAndOnlyTheRequestedDrawer(PlanWorkspacePane pane, bool graph, bool issues, bool details)
    {
        var layout = PlanWorkspaceLayoutService.Calculate(1099, leftOpen: true, activePane: pane);
        layout.ShowGraph.Should().Be(graph);
        layout.ShowIssues.Should().Be(issues);
        layout.ShowDetails.Should().Be(details);
        layout.LeftSplitterWidth.Should().Be(0);
        layout.RightSplitterWidth.Should().Be(0);
    }

    [Fact]
    public void NarrowRoundTrip_DoesNotAlterUserPreferredWidths()
    {
        PlanWorkspaceLayoutService.Calculate(900, activePane: PlanWorkspacePane.Issues, leftWidth: 350);
        var restored = PlanWorkspaceLayoutService.Calculate(1600, leftOpen: true, leftWidth: 350, rightWidth: 410);
        restored.LeftWidth.Should().Be(350);
        restored.RightWidth.Should().Be(410);
    }

    [Theory]
    [InlineData(1100, 480, 520)]
    [InlineData(1440, 480, 520)]
    [InlineData(1920, 480, 520)]
    public void Sidebars_ReserveSixHundredFortyDipCanvasWithoutChangingStoredWidths(double width, double left, double right)
    {
        var layout = PlanWorkspaceLayoutService.Calculate(width, leftOpen: true, leftWidth: left, rightWidth: right, horizontalInset: 8);
        double canvas = width - 8 - layout.LeftDockWidth - layout.RightDockWidth - layout.LeftSplitterWidth - layout.RightSplitterWidth;
        canvas.Should().BeGreaterThanOrEqualTo(PlanWorkspaceLayoutService.MinimumCanvasWidth);
        layout.IssuesOverlay.Should().Be(width < 1920);
        if (width == 1100) layout.RightWidth.Should().Be(448);
        var restored = PlanWorkspaceLayoutService.Calculate(1920, leftOpen: true, leftWidth: left, rightWidth: right);
        restored.LeftWidth.Should().Be(left);
        restored.RightWidth.Should().Be(right);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    [InlineData(double.NaN)]
    public void TinyOrUnavailableWidth_KeepsFiniteDrawerBounds(double width)
    {
        var layout = PlanWorkspaceLayoutService.Calculate(width, leftOpen: true, activePane: PlanWorkspacePane.Issues);
        double.IsFinite(layout.LeftWidth).Should().BeTrue();
        layout.LeftWidth.Should().BeGreaterThanOrEqualTo(0);
        layout.ShowGraph.Should().BeTrue();
        layout.LeftDockWidth.Should().Be(0);
    }

    [Fact]
    public void CanvasBudget_ExcludesTheGraphBorderAndWorkspaceMargin()
    {
        var layout = PlanWorkspaceLayoutService.Calculate(1100, leftOpen: true, rightWidth: 520,
            horizontalInset: 8, canvasHorizontalInset: 2);
        layout.RightWidth.Should().Be(446);
        double editorWidth = 1100 - 8 - layout.RightDockWidth - layout.RightSplitterWidth - 2;
        editorWidth.Should().Be(640);
        layout.IssuesOverlay.Should().BeTrue();
    }

    [Fact]
    public void AuxiliaryPanel_IsBoundedAfterWindowBecomesShorter()
    {
        PlanWorkspaceLayoutService.AuxiliaryHeight(500, 600).Should().Be(210);
        PlanWorkspaceLayoutService.AuxiliaryHeight(double.NaN, 800).Should().Be(220);
    }
}
