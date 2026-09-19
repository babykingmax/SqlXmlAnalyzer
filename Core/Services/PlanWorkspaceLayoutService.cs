namespace SqlXmlAnalyzer.Core.Services;

public enum PlanWorkspaceLayoutMode { Wide, Medium, Narrow }
public enum PlanWorkspacePane { Graph, Issues, Details }

public sealed record PlanWorkspaceLayout(
    PlanWorkspaceLayoutMode Mode, double LeftWidth, double RightWidth,
    bool ShowGraph, bool ShowIssues, bool ShowDetails,
    bool IssuesOverlay = false, bool DetailsOverlay = false)
{
    public double LeftDockWidth => IssuesOverlay ? 0 : LeftWidth;
    public double RightDockWidth => DetailsOverlay ? 0 : RightWidth;
    public double LeftSplitterWidth => ShowIssues && !IssuesOverlay ? 4 : 0;
    public double RightSplitterWidth => ShowDetails && !DetailsOverlay ? 4 : 0;
}

/// <summary>Pure layout policy shared by resizing, navigation and persisted preferences.</summary>
public static class PlanWorkspaceLayoutService
{
    public const double MinimumCanvasWidth = 640;

    public static PlanWorkspaceLayout Calculate(double width, bool leftOpen = false, bool rightOpen = true,
        PlanWorkspacePane activePane = PlanWorkspacePane.Graph, double leftWidth = 280, double rightWidth = 320,
        double horizontalInset = 0, double canvasHorizontalInset = 0)
    {
        width = double.IsFinite(width) ? Math.Max(0, width) : 0;
        double contentWidth = Math.Max(0, width - (double.IsFinite(horizontalInset) ? Math.Max(0, horizontalInset) : 0));
        double minimumGraphWidth = MinimumCanvasWidth +
            (double.IsFinite(canvasHorizontalInset) ? Math.Max(0, canvasHorizontalInset) : 0);
        leftWidth = double.IsFinite(leftWidth) ? Math.Clamp(leftWidth, 220, 480) : 280;
        rightWidth = double.IsFinite(rightWidth) ? Math.Clamp(rightWidth, 260, 520) : 320;
        if (width < 1100)
        {
            bool issues = leftOpen && activePane == PlanWorkspacePane.Issues;
            bool details = rightOpen && activePane == PlanWorkspacePane.Details;
            // Drawers never remove/recreate the graph or change its available viewport.
            return new(PlanWorkspaceLayoutMode.Narrow,
                issues ? Math.Min(leftWidth, contentWidth * 0.9) : 0,
                details ? Math.Min(rightWidth, contentWidth * 0.9) : 0,
                true, issues, details, issues, details);
        }

        bool issueOverlay = leftOpen && (width < 1440 ||
            contentWidth - leftWidth - 4 - (rightOpen ? rightWidth + 4 : 0) < minimumGraphWidth);
        double dockedRight = rightOpen
            ? Math.Min(rightWidth, Math.Max(0, contentWidth - minimumGraphWidth - 4)) : 0;
        return new(width >= 1440 ? PlanWorkspaceLayoutMode.Wide : PlanWorkspaceLayoutMode.Medium,
            leftOpen ? leftWidth : 0, dockedRight, true, leftOpen, rightOpen, issueOverlay);
    }

    public static double AuxiliaryHeight(double requested, double workspaceHeight) =>
        Math.Clamp(double.IsFinite(requested) ? requested : 220, 80,
            Math.Max(80, Math.Min(600, Math.Max(0, workspaceHeight) * 0.35)));
}
