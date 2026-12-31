using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Mapsforge.Core;
using Mapsforge.Core.MapData;
using Mapsforge.Core.Theme;
using Mapsforge.Skia;
using Mapsui.Extensions;
using Mapsui.UI.Avalonia;

namespace Mapsforge.Mapsui;

/// <summary>
/// Shows the Mapsforge renderer inside a Mapsui <see cref="MapControl"/>: Mapsui provides navigation (pan, zoom, animation),
/// the Mapsforge renderer draws the map through a custom style renderer.
/// </summary>
public sealed class MainWindow : Window
{
    private const double SpMax = 20037508.342789244;

    private readonly MapControl _mapControl = new() { ClipToBounds = true };
    private readonly TextBlock _info = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(8) };
    private readonly TextBlock _status = new() { Margin = new Thickness(8, 3) };
    private readonly MapFile _map;
    private readonly RenderTheme _theme;
    private readonly MapRenderer _renderer;
    private Point _pressPosition;

    public MainWindow()
    {
        Title = "Mapsforge + Mapsui";
        Width = 1200;
        Height = 780;

        var dataDir = Path.Combine(AppContext.BaseDirectory, "data");
        _map = MapFile.Open(Path.Combine(dataDir, "84.map"));
        _theme = RenderTheme.Load(Path.Combine(dataDir, "vtm-elemnt-2026.xml"));
        _renderer = new MapRenderer(_map, _theme);
        _renderer.Invalidated += () => Dispatcher.UIThread.Post(_mapControl.RefreshGraphics, DispatcherPriority.Render);

        _mapControl.Map.Layers.Add(MapsforgeLayer.Create(_renderer));
        _mapControl.Map.BackColor = global::Mapsui.Styles.Color.White;
        // the control has no size yet in the constructor, so fit the view after the window is shown
        Opened += (_, _) => Dispatcher.UIThread.Post(ZoomToFullExtent, DispatcherPriority.Loaded);

        var zoomIn = new Button { Content = "Zoom In" };
        zoomIn.Click += (_, _) => _mapControl.Map.Navigator.ZoomIn(300);
        var zoomOut = new Button { Content = "Zoom Out" };
        zoomOut.Click += (_, _) => _mapControl.Map.Navigator.ZoomOut(300);
        var full = new Button { Content = "Full Extent" };
        full.Click += (_, _) => ZoomToFullExtent();
        var clear = new Button { Content = "Clear Selection" };
        clear.Click += (_, _) => Select([]);
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(6),
            Children = { zoomIn, zoomOut, full, clear },
        };

        var side = new Border
        {
            Width = 300,
            BorderThickness = new Thickness(1, 0, 0, 0),
            BorderBrush = Avalonia.Media.Brushes.LightGray,
            Child = new ScrollViewer { Content = _info },
        };

        var root = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        DockPanel.SetDock(side, Dock.Right);
        root.Children.Add(toolbar);
        root.Children.Add(_status);
        root.Children.Add(side);
        root.Children.Add(_mapControl);
        Content = root;

        _info.Text = "Click on the map to identify features.";
        _mapControl.PointerPressed += (_, e) => _pressPosition = e.GetPosition(_mapControl);
        _mapControl.PointerReleased += async (_, e) => await OnReleasedAsync(e);

        // keep drawing while tiles are still being built or rasterized
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        timer.Tick += (_, _) =>
        {
            if (_renderer.NeedsAnotherFrame)
                _mapControl.RefreshGraphics();
            var stats = _renderer.Stats;
            _status.Text = $"zoom {stats.Zoom}   tiles {stats.TilesReady}/{stats.TilesVisible}   labels {stats.Labels}   " +
                $"{(stats.UsesGpu ? "GPU" : "CPU")}   {stats.FrameMilliseconds:F1} ms";
        };
        timer.Start();

        Closed += (_, _) => { _renderer.Dispose(); _map.Dispose(); };
    }

    private void ZoomToFullExtent()
    {
        var info = _map.Info;
        var (x0, y0) = ToSphericalMercator(info.MinLon, info.MinLat);
        var (x1, y1) = ToSphericalMercator(info.MaxLon, info.MaxLat);
        _mapControl.Map.Navigator.ZoomToBox(new global::Mapsui.MRect(x0, y0, x1, y1), global::Mapsui.MBoxFit.Fit, 300);
    }

    private static (double X, double Y) ToSphericalMercator(double lon, double lat) =>
        ((WebMercator.LonToX(lon) - 0.5) * 2 * SpMax, (0.5 - WebMercator.LatToY(lat)) * 2 * SpMax);

    private async Task OnReleasedAsync(PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Left)
            return;
        var position = e.GetPosition(_mapControl);
        if (Math.Abs(position.X - _pressPosition.X) > 4 || Math.Abs(position.Y - _pressPosition.Y) > 4)
            return; // it was a drag

        var viewport = _mapControl.Map.Navigator.Viewport;
        var world = viewport.ScreenToWorld(position.X, position.Y);
        var view = MapsforgeStyleRenderer.ToViewport(viewport);
        var (wx, wy) = (( world.X + SpMax) / (2 * SpMax), (SpMax - world.Y) / (2 * SpMax));
        var zoom = Math.Clamp((int)Math.Round(view.Zoom), 0, 21);
        var tolerance = 8 / view.Scale;

        var features = await Task.Run(() => FeatureQuery.Identify(_map, _theme, zoom, wx, wy, tolerance));
        Select(features.Count > 0 ? [features[0]] : []);
        _info.Text = features.Count == 0
            ? "No features at this location."
            : string.Join("\n\n", features.Take(10).Select(f =>
                $"{f.Title} ({f.Kind})\n" + string.Join("\n", f.Tags.Select(t => $"  {t.Key} = {t.Value}"))));
    }

    private void Select(IReadOnlyList<MapFeature> features)
    {
        _renderer.Selection = features;
        if (features.Count == 0 && _info.Text?.StartsWith("Click") == false)
            _info.Text = "Click on the map to identify features.";
    }
}
