using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer;

/// <summary>Draws the complete immutable plan without creating a card/container per operator.</summary>
public sealed class PlanGraphOverview : FrameworkElement
{
    private PlanGraphSnapshot? _snapshot;
    private PlanOperatorKey? _selection;
    private IReadOnlySet<PlanOperatorKey> _readingKeys = new HashSet<PlanOperatorKey>();
    private IReadOnlySet<PlanOperatorKey> _collapsedKeys = new HashSet<PlanOperatorKey>();
    private readonly Dictionary<PlanOperatorKey, Rect> _hitRects = new();
    private PlanGraphViewport _viewport = new(1, 0, 0);
    private bool _fitPending = true;
    private Point? _pointerStart;
    private Point _lastPointer;
    private bool _dragging;
    private int _clickCount;
    private Window? _inputWindow;

    public PlanGraphOverview()
    {
        Focusable = true;
        ClipToBounds = true;
        Loaded += (_, _) =>
        {
            _inputWindow = Window.GetWindow(this);
            if (_inputWindow != null) _inputWindow.Deactivated += Window_Deactivated;
        };
        Unloaded += (_, _) =>
        {
            EndPan();
            if (_inputWindow != null) _inputWindow.Deactivated -= Window_Deactivated;
            _inputWindow = null;
        };
    }
    private void Window_Deactivated(object? sender, EventArgs e) => EndPan();
    public void CancelGesture() => EndPan();
    private void EndPan()
    {
        _pointerStart = null;
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
    }
    public PlanGraphSnapshot? Snapshot
    {
        get => _snapshot;
        set { _snapshot = value; _fitPending = true; InvalidateVisual(); }
    }
    public PlanOperatorKey? Selection
    {
        get => _selection;
        set { _selection = value; InvalidateVisual(); }
    }
    public IReadOnlySet<PlanOperatorKey> ReadingKeys
    {
        get => _readingKeys;
        set { _readingKeys = value; InvalidateVisual(); }
    }
    public IReadOnlySet<PlanOperatorKey> CollapsedKeys
    {
        get => _collapsedKeys;
        set { _collapsedKeys = value; InvalidateVisual(); }
    }
    public PlanGraphViewport Viewport => _viewport;
    public event EventHandler? ViewportChanged;
    public void FitToContent() { _fitPending = true; InvalidateVisual(); }
    public void SetViewport(PlanGraphViewport viewport)
    {
        _viewport = viewport with { Zoom = Math.Clamp(viewport.Zoom, 0.000001, 4) };
        _fitPending = false;
        InvalidateVisual();
        ViewportChanged?.Invoke(this, EventArgs.Empty);
    }
    public event EventHandler<PlanOperatorKey>? OperatorSelected;
    public event EventHandler<PlanOperatorKey>? OperatorOpened;

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        drawing.DrawRectangle(FindBrush("SurfaceBrush", Brushes.White), null, new Rect(RenderSize));
        _hitRects.Clear();
        if (_snapshot == null || _snapshot.Nodes.IsEmpty || ActualWidth <= 0 || ActualHeight <= 0) return;
        var bounds = Rect.Empty;
        foreach (var node in _snapshot.Nodes)
            bounds.Union(new Rect(node.X, node.Y, _snapshot.CardMetrics.Width, _snapshot.CardMetrics.Height));
        double padding = Math.Min(24, Math.Min(ActualWidth, ActualHeight) / 4);
        if (_fitPending)
        {
            double fit = Math.Min((ActualWidth - padding * 2) / bounds.Width, (ActualHeight - padding * 2) / bounds.Height);
            _viewport = new(Math.Clamp(fit, 0.000001, 1), bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
            _fitPending = false;
            ViewportChanged?.Invoke(this, EventArgs.Empty);
        }
        double zoom = _viewport.Zoom;
        if (!double.IsFinite(zoom) || zoom <= 0) return;
        double offsetX = ActualWidth / 2 - _viewport.CenterX * zoom;
        double offsetY = ActualHeight / 2 - _viewport.CenterY * zoom;
        foreach (var node in _snapshot.Nodes)
            _hitRects[node.Key] = new Rect(node.X * zoom + offsetX, node.Y * zoom + offsetY,
                _snapshot.CardMetrics.Width * zoom, _snapshot.CardMetrics.Height * zoom);

        var edgePen = new Pen(FindBrush("SecondaryTextBrush", Brushes.Gray), 0.8);
        foreach (var node in _snapshot.Nodes)
        {
            if (node.Parent is not { } parent || !_hitRects.TryGetValue(parent, out var target)) continue;
            Rect source = _hitRects[node.Key];
            drawing.DrawLine(edgePen, new Point(source.X + source.Width / 2, source.Y + source.Height / 2),
                new Point(target.X + target.Width / 2, target.Y + target.Height / 2));
        }
        var selectedPen = new Pen(FindBrush("AccentBrush", Brushes.DodgerBlue), 2);
        var borderPen = new Pen(FindBrush("BorderBrush", Brushes.Gray), 0.7);
        foreach (var node in _snapshot.Nodes)
        {
            Rect rect = _hitRects[node.Key];
            Brush fill = node.ProblemCount > 0 ? Brushes.DarkOrange
                : _readingKeys.Contains(node.Key) ? FindBrush("SelectionBrush", Brushes.LightBlue)
                : FindBrush("DisabledSurfaceBrush", Brushes.LightGray);
            // Subpixel operators remain structural marks; labels never shrink into unreadable text.
            var mark = new Rect(rect.X, rect.Y, Math.Max(1.5, rect.Width), Math.Max(1.5, rect.Height));
            drawing.DrawRoundedRectangle(fill, borderPen, mark, 2, 2);
            if (_collapsedKeys.Contains(node.Key) && mark.Width >= 8)
                drawing.DrawLine(selectedPen, new Point(mark.Right - 7, mark.Top + 4), new Point(mark.Right - 2, mark.Top + 4));
            if (rect.Width >= 85 && rect.Height >= 20)
            {
                var text = new FormattedText(node.Operator, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 12, FindBrush("TextBrush", Brushes.Black), VisualTreeHelper.GetDpi(this).PixelsPerDip)
                    { MaxTextWidth = Math.Max(1, rect.Width - 8), MaxTextHeight = Math.Max(1, rect.Height - 4), Trimming = TextTrimming.CharacterEllipsis };
                drawing.DrawText(text, new Point(rect.X + 4, rect.Y + 2));
            }
        }
        if (_selection is { } selection && _hitRects.TryGetValue(selection, out var selectedRect))
        {
            // Draw last so dense structural marks cannot cover the selected location.
            // This visual outline never changes the true geometry or hit targets.
            double width = Math.Max(8, selectedRect.Width);
            double height = Math.Max(8, selectedRect.Height);
            var marker = new Rect(selectedRect.X + (selectedRect.Width - width) / 2,
                selectedRect.Y + (selectedRect.Height - height) / 2, width, height);
            drawing.DrawRoundedRectangle(null, selectedPen, marker, 2, 2);
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        _pointerStart = _lastPointer = e.GetPosition(this);
        _clickCount = e.ClickCount;
        _dragging = false;
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        bool clicked = _pointerStart != null && !_dragging;
        _pointerStart = null;
        _dragging = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (clicked) ActivatePoint(e.GetPosition(this), _clickCount == 2);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        _pointerStart = null;
        _dragging = false;
        base.OnLostMouseCapture(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_pointerStart is { } start && e.LeftButton == MouseButtonState.Pressed)
        {
            Point pointer = e.GetPosition(this);
            if (!_dragging && (Math.Abs(pointer.X - start.X) >= SystemParameters.MinimumHorizontalDragDistance
                || Math.Abs(pointer.Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance)) { _dragging = true; CaptureMouse(); }
            if (_dragging)
            {
                Vector delta = pointer - _lastPointer;
                SetViewport(_viewport with { CenterX = _viewport.CenterX - delta.X / _viewport.Zoom,
                    CenterY = _viewport.CenterY - delta.Y / _viewport.Zoom });
                _lastPointer = pointer;
                e.Handled = true;
                return;
            }
        }
        else if (e.LeftButton != MouseButtonState.Pressed) { _pointerStart = null; _dragging = false; }
        var candidates = HitCandidates(e.GetPosition(this));
        ToolTip = candidates.Count == 1 && _snapshot!.ByKey.TryGetValue(candidates[0], out var node)
            ? $"{node.Operator} · {node.Object} · Node {node.Key.NodeId}\n双击查看详情；使用“阅读分支”进入节点阅读。"
            : candidates.Count > 1 ? $"此位置包含 {candidates.Count} 个算子；单击放大后再选择，或使用查找。" : null;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            ZoomAt(e.GetPosition(this), Math.Pow(1.2, e.Delta / 120.0));
        }
        else if (Keyboard.Modifiers == ModifierKeys.Shift)
            SetViewport(_viewport with { CenterX = _viewport.CenterX - 48 * e.Delta / 120.0 / _viewport.Zoom });
        else if (Keyboard.Modifiers == ModifierKeys.None)
            SetViewport(_viewport with { CenterY = _viewport.CenterY - 48 * e.Delta / 120.0 / _viewport.Zoom });
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CancelGesture();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Selection is { } key)
        {
            OperatorOpened?.Invoke(this, key);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    internal IReadOnlyList<PlanOperatorKey> HitCandidates(Point point)
    {
        var matches = new List<PlanOperatorKey>();
        foreach (var pair in _hitRects)
        {
            Rect area = pair.Value;
            area.Inflate(Math.Max(0, (6 - area.Width) / 2), Math.Max(0, (6 - area.Height) / 2));
            if (!area.Contains(point)) continue;
            matches.Add(pair.Key);
        }
        return matches;
    }

    internal void ActivatePoint(Point point, bool openDetails)
    {
        var candidates = HitCandidates(point);
        if (candidates.Count > 1)
        {
            // A six-DIP hit target may overlap many tiny structural marks.
            // Never guess which operator the user intended to investigate.
            ZoomAt(point, 1.2);
            ToolTip = $"此位置包含 {candidates.Count} 个算子；已放大，请继续放大或查找后选择。";
            return;
        }
        if (candidates.Count == 0) return;
        Selection = candidates[0];
        OperatorSelected?.Invoke(this, candidates[0]);
        if (openDetails) OperatorOpened?.Invoke(this, candidates[0]);
    }

    private void ZoomAt(Point pointer, double factor)
    {
        double zoom = Math.Clamp(_viewport.Zoom * factor, 0.000001, 4);
        double x = pointer.X - ActualWidth / 2;
        double y = pointer.Y - ActualHeight / 2;
        SetViewport(new(zoom, _viewport.CenterX + x / _viewport.Zoom - x / zoom,
            _viewport.CenterY + y / _viewport.Zoom - y / zoom));
    }

    private Brush FindBrush(string name, Brush fallback) => TryFindResource(name) as Brush ?? fallback;
    protected override AutomationPeer OnCreateAutomationPeer() => new OverviewPeer(this);
    private sealed class OverviewPeer(PlanGraphOverview owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(PlanGraphOverview);
        protected override string GetNameCore() => "完整计划概览；查找并使用阅读分支按钮进入可读分支";
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;
    }
}
