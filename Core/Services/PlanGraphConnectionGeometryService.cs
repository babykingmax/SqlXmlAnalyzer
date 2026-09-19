namespace SqlXmlAnalyzer.Core.Services
{
    public enum PlanGraphConnectionLayout
    {
        Horizontal,
        Vertical
    }

    public sealed record PlanGraphConnectionGeometryNode(
        double X,
        double Y,
        double Width = PlanGraphNodeMetrics.Width,
        double Height = PlanGraphNodeMetrics.Height);

    public sealed record PlanGraphConnectionPoint(
        double X,
        double Y);

    public sealed class PlanGraphConnectionGeometryService
    {

        public double GetArrowAngle(PlanGraphConnectionLayout layout)
        {
            return layout == PlanGraphConnectionLayout.Horizontal ? 180 : -90;
        }

        public PlanGraphConnectionPoint CalculateSourceLocation(
            PlanGraphConnectionGeometryNode? source,
            PlanGraphConnectionGeometryNode? target,
            PlanGraphConnectionLayout layout)
        {
            if (source == null)
            {
                return new PlanGraphConnectionPoint(0, 0);
            }

            if (layout == PlanGraphConnectionLayout.Horizontal)
            {
                return new PlanGraphConnectionPoint(
                    target == null || source.X > target.X
                        ? source.X
                        : source.X + source.Width,
                    source.Y + source.Height / 2);
            }

            return new PlanGraphConnectionPoint(
                source.X + source.Width / 2,
                target == null || source.Y > target.Y
                    ? source.Y
                    : source.Y + source.Height);
        }

        public PlanGraphConnectionPoint CalculateTargetLocation(
            PlanGraphConnectionGeometryNode? source,
            PlanGraphConnectionGeometryNode? target,
            PlanGraphConnectionLayout layout)
        {
            if (target == null)
            {
                return new PlanGraphConnectionPoint(0, 0);
            }

            if (layout == PlanGraphConnectionLayout.Horizontal)
            {
                return new PlanGraphConnectionPoint(
                    source == null || source.X > target.X
                        ? target.X + target.Width
                        : target.X,
                    target.Y + target.Height / 2);
            }

            return new PlanGraphConnectionPoint(
                target.X + target.Width / 2,
                source == null || source.Y > target.Y
                    ? target.Y + target.Height
                    : target.Y);
        }

        public PlanGraphConnectionPoint CalculateLabelLocation(
            PlanGraphConnectionPoint sourceLocation,
            PlanGraphConnectionPoint targetLocation,
            string? labelText)
        {
            double x = (sourceLocation.X + targetLocation.X) / 2;
            double estimatedWidth = 8 + (labelText?.Length ?? 1) * 5.2;
            double y = (sourceLocation.Y + targetLocation.Y) / 2;

            return new PlanGraphConnectionPoint(
                x - estimatedWidth / 2,
                y - 8);
        }
    }
}
