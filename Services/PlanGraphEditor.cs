using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Nodify;

namespace SqlXmlAnalyzer;

/// <summary>Execution-plan viewport with local, mouse-anchored gestures.</summary>
public sealed class PlanGraphEditor : NodifyEditor
{
    internal event EventHandler? UserViewportChanged;

    static PlanGraphEditor()
    {
        // Nodify 6 coerces the minimum to 10%, even when XAML asks for 2%.
        // A tall 64-node page needs the lower range to fit without clipping.
        MinViewportZoomProperty.OverrideMetadata(typeof(PlanGraphEditor),
            new FrameworkPropertyMetadata(Services.PlanGraphViewportUiActionService.DefaultMinimumZoom, null, (_, value) =>
                double.IsFinite((double)value)
                    ? Math.Max(Services.PlanGraphViewportUiActionService.MinimumFitZoom, (double)value)
                    : Services.PlanGraphViewportUiActionService.DefaultMinimumZoom));
    }

    internal void SetViewport(double zoom, Point center, bool fitCurrentGraph = false)
    {
        if (!double.IsFinite(zoom) || zoom <= 0) zoom = 1;
        // BringIntoView disables interaction synchronously, before WPF has
        // ticked its animation clock and reports IsAnimated on the property.
        bool nodifyPanPending = IsPanning && DisablePanning && DisableZooming;
        bool animatedPan = nodifyPanPending || DependencyPropertyHelper.GetValueSource(this, ViewportLocationProperty).IsAnimated;
        if (animatedPan)
        {
            BeginAnimation(ViewportLocationProperty, null);
            // Nodify's animated BringIntoView disables these until completion.
            // An explicit toolbar action supersedes that animation immediately.
            if (nodifyPanPending)
            {
                IsPanning = false;
                DisablePanning = false;
                DisableZooming = false;
            }
        }
        if (DependencyPropertyHelper.GetValueSource(this, ViewportZoomProperty).IsAnimated)
            BeginAnimation(ViewportZoomProperty, null);
        if (fitCurrentGraph)
        {
            // Only Fit opens the extra range required by this page. Ordinary
            // zoom-out stops at that fitted scale, rather than tending to zero.
            MinViewportZoom = Math.Clamp(zoom, Services.PlanGraphViewportUiActionService.MinimumFitZoom,
                Services.PlanGraphViewportUiActionService.DefaultMinimumZoom);
        }
        else if (zoom >= Services.PlanGraphViewportUiActionService.DefaultMinimumZoom)
            MinViewportZoom = Services.PlanGraphViewportUiActionService.DefaultMinimumZoom;
        ViewportZoom = Math.Clamp(zoom, MinViewportZoom, MaxViewportZoom);
        ViewportLocation = Services.PlanGraphViewportUiActionService.CenteredLocation(center,
            new Size(ActualWidth, ActualHeight), ViewportZoom);
        // A zoom at the origin can leave the location unchanged. In that case
        // Nodify does not raise its location callback, so refresh explicitly.
        TranslateTransform.X = -ViewportLocation.X * ViewportZoom;
        TranslateTransform.Y = -ViewportLocation.Y * ViewportZoom;
    }

    internal void PanViewport(Point location)
    {
        if (location == ViewportLocation) return;
        SetViewport(ViewportZoom, Services.PlanGraphViewportUiActionService.ViewportCenter(location,
            new Size(ActualWidth, ActualHeight), ViewportZoom));
        UserViewportChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (e.Handled || IsNestedScrollControl(e.OriginalSource)) return;
        // Do not call Nodify's default wheel handler: its mapping is global
        // and shared with deadlock and comparison workspaces.
        e.Handled = HandleGraphWheel(e.Delta, Keyboard.Modifiers, e.GetPosition(this));
    }

    internal bool HandleGraphWheel(int delta, ModifierKeys modifiers, Point pointer)
    {
        if (delta == 0) return false;
        if (modifiers == ModifierKeys.Control)
        {
            if (DisableZooming) return false;
            double zoom = Math.Clamp(ViewportZoom * Math.Pow(1.2, delta / 120.0), MinViewportZoom, MaxViewportZoom);
            Point anchor = new(ViewportLocation.X + pointer.X / ViewportZoom, ViewportLocation.Y + pointer.Y / ViewportZoom);
            Point location = new(anchor.X - pointer.X / zoom, anchor.Y - pointer.Y / zoom);
            SetViewport(zoom, Services.PlanGraphViewportUiActionService.ViewportCenter(location,
                new Size(ActualWidth, ActualHeight), zoom));
        }
        else if (modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            if (DisablePanning) return false;
            double distance = -delta / 120.0 * 48 / ViewportZoom;
            Point location = modifiers == ModifierKeys.Shift
                ? new Point(ViewportLocation.X + distance, ViewportLocation.Y)
                : new Point(ViewportLocation.X, ViewportLocation.Y + distance);
            SetViewport(ViewportZoom, Services.PlanGraphViewportUiActionService.ViewportCenter(location,
                new Size(ActualWidth, ActualHeight), ViewportZoom));
        }
        else return false;
        // Even at a zoom limit this explicit gesture supersedes a queued fit.
        UserViewportChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    internal bool IsNestedScrollControl(object? originalSource)
    {
        DependencyObject? current = originalSource as DependencyObject;
        while (current != null && !ReferenceEquals(current, this))
        {
            if (current is ComboBox or TextBoxBase or ScrollBar or ListBox or DataGrid or ScrollViewer) return true;
            current = current switch
            {
                FrameworkContentElement content => content.Parent,
                Visual visual => VisualTreeHelper.GetParent(visual) ?? LogicalTreeHelper.GetParent(visual),
                _ => LogicalTreeHelper.GetParent(current)
            };
        }
        return false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Point previousLocation = ViewportLocation;
        base.OnMouseMove(e);
        // Includes Nodify's native pan gestures. Mere hover and node dragging
        // leave the viewport untouched and must not cancel a queued fit.
        if (ViewportLocation != previousLocation)
            UserViewportChanged?.Invoke(this, EventArgs.Empty);
    }
}
