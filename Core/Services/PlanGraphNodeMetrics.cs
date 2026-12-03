namespace SqlXmlAnalyzer.Core.Services
{
    public sealed record PlanGraphCardMetrics(double Width, double Height, double SiblingGap, double HorizontalGap, double VerticalGap);
    /// <summary>
    /// Shared outer dimensions of an execution-plan card, in WPF device-independent units.
    /// Layout, viewport bounds and connection anchors must use the same dimensions.
    /// </summary>
    public static class PlanGraphNodeMetrics
    {
        public const double Width = 260;
        public const double Height = 88;
        public const double BoundaryHeight = 26;
        public static PlanGraphCardMetrics Standard { get; } = new(Width, Height, 24, 72, 64);
        public static PlanGraphCardMetrics Compact { get; } = new(140, 92, 10, 24, 32);
    }
}
