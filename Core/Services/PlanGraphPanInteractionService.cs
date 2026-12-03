using System;
using System.Windows;

namespace SqlXmlAnalyzer.Core.Services
{
    public sealed record PlanGraphPanState(
        bool IsPanning,
        Point LastPointerPosition)
    {
        public bool IsPending { get; init; }
    }

    public sealed record PlanGraphPanUpdate(
        PlanGraphPanState State,
        Point ViewportLocation);

    public sealed class PlanGraphPanInteractionService
    {
        public PlanGraphPanState Arm(Point pointerPosition) => new(false, pointerPosition) { IsPending = true };

        public bool ExceedsDragThreshold(PlanGraphPanState state, Point pointerPosition, double horizontal, double vertical)
            => state.IsPending && (Math.Abs(pointerPosition.X - state.LastPointerPosition.X) >= horizontal
                || Math.Abs(pointerPosition.Y - state.LastPointerPosition.Y) >= vertical);

        public PlanGraphPanState Begin(Point pointerPosition)
        {
            return new PlanGraphPanState(
                IsPanning: true,
                pointerPosition);
        }

        public PlanGraphPanUpdate? Pan(
            PlanGraphPanState state,
            Point currentPointerPosition,
            Point currentViewportLocation,
            double viewportZoom)
        {
            if (!state.IsPanning)
            {
                return null;
            }

            if (viewportZoom <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(viewportZoom),
                    "Viewport zoom must be greater than zero.");
            }

            Vector delta = currentPointerPosition - state.LastPointerPosition;
            return new PlanGraphPanUpdate(
                new PlanGraphPanState(
                    IsPanning: true,
                    currentPointerPosition),
                new Point(
                    currentViewportLocation.X - delta.X / viewportZoom,
                    currentViewportLocation.Y - delta.Y / viewportZoom));
        }

        public PlanGraphPanState End(PlanGraphPanState state)
        {
            return new PlanGraphPanState(
                IsPanning: false,
                state.LastPointerPosition);
        }
    }
}
