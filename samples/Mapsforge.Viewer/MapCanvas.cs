using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Mapsforge.Core;
using Mapsforge.Skia;

namespace Mapsforge.Viewer;

public enum MapTool { Explore, ZoomIn, ZoomOut }

/// <summary>
/// Map surface with ArcGIS Pro style navigation: drag to pan, wheel to zoom at the cursor, zoom-in / zoom-out box tools,
/// extent history and click-to-identify. Drawing is delegated to <see cref="MapRenderer"/> on Avalonia's GPU-backed Skia canvas.
/// </summary>
public sealed class MapCanvas : Control
{
    private const double DragThreshold = 4;

    private MapRenderer? _renderer;
    private Viewport _view = new(0.5, 0.5, 2, 100, 100);
    private readonly DispatcherTimer _timer;
    private readonly List<Viewport> _history = [];
    private int _historyIndex = -1;

    private Point _pressPoint;
    private Point _lastPoint;
    private bool _pressed;
    private bool _dragging;
    private bool _panning;
    private Point? _boxEnd;

    private double _targetZoom;
    private Point _zoomPivot;
    private Viewport? _targetView;
    private bool _animating;

    public MapCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        Cursor = new Cursor(StandardCursorType.Arrow);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _timer.Tick += (_, _) =>
        {
            if (_renderer is { NeedsAnotherFrame: true })
                InvalidateVisual();
        };
        _timer.Start();
    }

    public MapTool Tool
    {
        get;
        set
        {
            field = value;
            Cursor = new Cursor(value == MapTool.Explore ? StandardCursorType.Arrow : StandardCursorType.Cross);
        }
    } = MapTool.Explore;

    public bool MapVisible { get; set; } = true;
    public Viewport View => _view;
    public bool CanGoBack => _historyIndex > 0;
    public bool CanGoForward => _historyIndex < _history.Count - 1;

    public event Action? ViewChanged;
    public event Action<Point>? Clicked;
    public event Action<Point>? PointerMovedOnMap;

    public void SetRenderer(MapRenderer? renderer)
    {
        var old = _renderer;
        _renderer = renderer;
        if (renderer != null)
            renderer.Invalidated += () => Dispatcher.UIThread.Post(InvalidateVisual, DispatcherPriority.Render);
        InvalidateVisual();
        if (old != null)
            _ = Task.Delay(3000).ContinueWith(_ => old.Dispose()); // the render thread may still be inside the old renderer
    }

    // ---- navigation API --------------------------------------------------------------------------------------

    public void ZoomBy(double delta, Point? pivot = null)
    {
        var target = Math.Clamp((_targetView == null && _animating ? _targetZoom : _view.Zoom) + delta, Viewport.MinZoom, Viewport.MaxZoom);
        _targetView = null;
        _targetZoom = Math.Round(target * 1000) / 1000;
        _zoomPivot = pivot ?? new Point(_view.Width / 2, _view.Height / 2);
        StartAnimation();
    }

    public void ZoomToBounds(double minX, double minY, double maxX, double maxY, double padding = 24, bool animate = true)
    {
        var target = _view.FitBounds(minX, minY, maxX, maxY, padding);
        NavigateTo(target, animate);
    }

    public void NavigateTo(Viewport target, bool animate = true)
    {
        if (!animate)
        {
            _animating = false;
            _view = target with { Width = _view.Width, Height = _view.Height };
            CommitView();
            return;
        }
        _targetView = target with { Width = _view.Width, Height = _view.Height };
        StartAnimation();
    }

    public void GoBack() => Step(-1);
    public void GoForward() => Step(1);

    private void Step(int direction)
    {
        var index = _historyIndex + direction;
        if (index < 0 || index >= _history.Count)
            return;
        _historyIndex = index;
        _targetView = _history[index] with { Width = _view.Width, Height = _view.Height };
        StartAnimation();
        ViewChanged?.Invoke();
    }

    private void StartAnimation()
    {
        if (_animating)
            return;
        _animating = true;
        if (TopLevel.GetTopLevel(this) is { } top)
            top.RequestAnimationFrame(AnimationTick);
        else
            _animating = false;
    }

    private void AnimationTick(TimeSpan _)
    {
        if (!_animating)
            return;

        const double k = 0.28; // fraction of the remaining distance covered per frame
        bool done;
        if (_targetView is { } target)
        {
            var dz = target.Zoom - _view.Zoom;
            var dx = (target.CenterX - _view.CenterX) * _view.Scale;
            var dy = (target.CenterY - _view.CenterY) * _view.Scale;
            done = Math.Abs(dz) < 0.002 && Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5;
            _view = done ? target : _view with
            {
                Zoom = _view.Zoom + dz * k,
                CenterX = _view.CenterX + (target.CenterX - _view.CenterX) * k,
                CenterY = _view.CenterY + (target.CenterY - _view.CenterY) * k,
            };
        }
        else
        {
            var dz = _targetZoom - _view.Zoom;
            done = Math.Abs(dz) < 0.002;
            _view = _view.ZoomAt(_zoomPivot.X, _zoomPivot.Y, done ? _targetZoom : _view.Zoom + dz * k);
        }

        InvalidateVisual();
        ViewChanged?.Invoke();
        if (done)
        {
            _animating = false;
            _targetView = null;
            PushHistory();
        }
        else if (TopLevel.GetTopLevel(this) is { } top)
        {
            top.RequestAnimationFrame(AnimationTick);
        }
    }

    private void CommitView()
    {
        PushHistory();
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    private void PushHistory()
    {
        if (_historyIndex >= 0 && _historyIndex < _history.Count &&
            Math.Abs(_history[_historyIndex].Zoom - _view.Zoom) < 1e-6 &&
            Math.Abs(_history[_historyIndex].CenterX - _view.CenterX) < 1e-12)
            return;
        _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
        _history.Add(_view);
        if (_history.Count > 60)
            _history.RemoveAt(0);
        _historyIndex = _history.Count - 1;
        ViewChanged?.Invoke();
    }

    // ---- input -----------------------------------------------------------------------------------------------

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        _view = _view with { Width = e.NewSize.Width, Height = e.NewSize.Height };
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        var point = e.GetCurrentPoint(this);
        _pressPoint = _lastPoint = point.Position;
        _pressed = true;
        _dragging = false;
        _panning = point.Properties.IsMiddleButtonPressed || (point.Properties.IsLeftButtonPressed && Tool == MapTool.Explore);
        if (point.Properties.IsLeftButtonPressed || point.Properties.IsMiddleButtonPressed)
            e.Pointer.Capture(this);
        _animating = false;
        _targetView = null;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var position = e.GetPosition(this);
        PointerMovedOnMap?.Invoke(position);
        if (!_pressed)
            return;

        if (!_dragging && (Math.Abs(position.X - _pressPoint.X) > DragThreshold || Math.Abs(position.Y - _pressPoint.Y) > DragThreshold))
            _dragging = true;
        if (!_dragging)
            return;

        if (_panning)
        {
            _view = _view.PanBy(position.X - _lastPoint.X, position.Y - _lastPoint.Y);
            Cursor = new Cursor(StandardCursorType.SizeAll);
            InvalidateVisual();
            ViewChanged?.Invoke();
        }
        else
        {
            _boxEnd = position;
            InvalidateVisual();
        }
        _lastPoint = position;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_pressed)
            return;
        _pressed = false;
        e.Pointer.Capture(null);
        var position = e.GetPosition(this);
        Cursor = new Cursor(Tool == MapTool.Explore ? StandardCursorType.Arrow : StandardCursorType.Cross);

        if (_dragging && _panning)
        {
            CommitView();
        }
        else if (_dragging && _boxEnd is { } end)
        {
            _boxEnd = null;
            ApplyBox(_pressPoint, end);
            InvalidateVisual();
        }
        else if (e.InitialPressMouseButton == MouseButton.Left)
        {
            switch (Tool)
            {
                case MapTool.Explore: Clicked?.Invoke(position); break;
                case MapTool.ZoomIn: ZoomBy(1, position); break;
                case MapTool.ZoomOut: ZoomBy(-1, position); break;
            }
        }
        _dragging = false;
        _boxEnd = null;
    }

    private void ApplyBox(Point a, Point b)
    {
        var left = Math.Min(a.X, b.X);
        var right = Math.Max(a.X, b.X);
        var top = Math.Min(a.Y, b.Y);
        var bottom = Math.Max(a.Y, b.Y);
        if (right - left < 4 || bottom - top < 4)
            return;

        var (x0, y0) = _view.ScreenToWorld(left, top);
        var (x1, y1) = _view.ScreenToWorld(right, bottom);
        if (Tool == MapTool.ZoomIn)
        {
            ZoomToBounds(x0, y0, x1, y1, padding: 0);
        }
        else
        {
            // zoom out so that the current view fits into the box
            var factor = Math.Min((right - left) / _view.Width, (bottom - top) / _view.Height);
            var zoom = Math.Max(_view.Zoom + Math.Log2(factor), Viewport.MinZoom);
            NavigateTo(_view with { CenterX = (x0 + x1) / 2, CenterY = (y0 + y1) / 2, Zoom = zoom });
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        ZoomBy(e.Delta.Y * 0.6, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var pan = 120 / _view.Scale;
        switch (e.Key)
        {
            case Key.Add or Key.OemPlus: ZoomBy(1); break;
            case Key.Subtract or Key.OemMinus: ZoomBy(-1); break;
            case Key.Left: NavigateTo(_view with { CenterX = _view.CenterX - pan }); break;
            case Key.Right: NavigateTo(_view with { CenterX = _view.CenterX + pan }); break;
            case Key.Up: NavigateTo(_view with { CenterY = _view.CenterY - pan }); break;
            case Key.Down: NavigateTo(_view with { CenterY = _view.CenterY + pan }); break;
            default: return;
        }
        e.Handled = true;
    }

    // ---- rendering -------------------------------------------------------------------------------------------

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Brushes.White, new Rect(Bounds.Size));
        if (_renderer != null && MapVisible)
            context.Custom(new MapDrawOperation(_renderer, _view, new Rect(Bounds.Size)));

        if (_boxEnd is { } end && _dragging && !_panning)
        {
            var box = new Rect(_pressPoint, end);
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(40, 0, 120, 215)), new Pen(new SolidColorBrush(Color.FromRgb(0, 120, 215)), 1.5), box);
        }
    }

    private sealed class MapDrawOperation(MapRenderer renderer, Viewport view, Rect bounds) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HasHitTestEnabled => false;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => false;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature)
                return;
            using var lease = feature.Lease();
            var density = lease.SkCanvas.TotalMatrix.ScaleX;
            renderer.Render(lease.SkCanvas, lease.GrContext, view, density);
        }
    }
}
