using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Mapsforge.Core;
using Mapsforge.Core.MapData;
using Mapsforge.Core.Theme;
using Mapsforge.Skia;

namespace Mapsforge.Viewer;

public sealed class MainWindow : Window
{
    private const double IdentifyTolerancePixels = 8;

    private readonly MapCanvas _canvas = new();
    private readonly AttributePane _attributes = new() { IsVisible = false };
    private readonly TextBlock _status = new() { Margin = new Thickness(8, 3) };
    private readonly TextBlock _coords = new() { Margin = new Thickness(8, 3), MinWidth = 220 };
    private readonly TreeView _toc = new() { Margin = new Thickness(2), Background = Brushes.Transparent };
    private readonly ComboBox _styles = new() { Width = 150 };
    private readonly Dictionary<MapTool, Button> _toolButtons = [];
    private readonly Button _backButton;
    private readonly Button _forwardButton;

    private MapFile? _map;
    private RenderTheme? _theme;
    private MapRenderer? _renderer;
    private string? _mapPath;
    private string? _themePath;
    private IReadOnlyList<MapFeature> _selection = [];
    private bool _updatingStyles;
    private int _identifyId;
    private float _strokeScale = 1f;

    public MainWindow()
    {
        Title = "Mapsforge Viewer";
        Width = 1280;
        Height = 800;

        _backButton = Ribbon.Button("\uE72B", "Previous Extent", _canvas.GoBack);
        _forwardButton = Ribbon.Button("\uE72A", "Next Extent", _canvas.GoForward);
        foreach (var (tool, glyph, text) in new[]
        {
            (MapTool.Explore, "\uE7C9", "Explore"),
            (MapTool.ZoomIn, "\uE8A3", "Zoom In"),
            (MapTool.ZoomOut, "\uE71F", "Zoom Out"),
        })
            _toolButtons[tool] = Ribbon.Button(glyph, text, () => SetTool(tool), tool == MapTool.Explore
                ? "Drag to pan, click to identify, wheel to zoom" : "Click or drag a box");
        SetTool(MapTool.Explore);

        _styles.SelectionChanged += (_, _) =>
        {
            if (!_updatingStyles && _styles.SelectedItem is StyleLayer layer)
                LoadTheme(layer.Id);
        };

        var ribbon = new Ribbon(
            Ribbon.Tab("Map",
                Ribbon.Group("Navigate", _toolButtons[MapTool.Explore], _toolButtons[MapTool.ZoomIn], _toolButtons[MapTool.ZoomOut],
                    Ribbon.Button("\uE80F", "Full Extent", () => ZoomFullExtent()), _backButton, _forwardButton),
                Ribbon.Group("Selection",
                    Ribbon.Button("\uE721", "Zoom To Selection", ZoomToSelection),
                    Ribbon.Button("\uE894", "Clear Selection", () => SetSelection([]))),
                Ribbon.Group("Data",
                    Ribbon.Button("\uE8E5", "Open Map", () => _ = OpenMapAsync()),
                    Ribbon.Button("\uE790", "Open Style", () => _ = OpenThemeAsync()))),
            Ribbon.Tab("View",
                Ribbon.Group("Zoom",
                    Ribbon.Button("\uE710", "Fixed Zoom In", () => _canvas.ZoomBy(1)),
                    Ribbon.Button("\uE738", "Fixed Zoom Out", () => _canvas.ZoomBy(-1))),
                Ribbon.Group("Style", Ribbon.Labeled("Style layer", _styles),
                    Ribbon.Button("\uE8E1", "Thicker Lines", () => ChangeLineWidth(1.2f)),
                    Ribbon.Button("\uE8E0", "Thinner Lines", () => ChangeLineWidth(1 / 1.2f)))),
            Ribbon.Tab("Help",
                Ribbon.Group("About", Ribbon.Button("\uE946", "About", () => _ = ShowMessageAsync("Mapsforge Viewer",
                    "GPU-accelerated Mapsforge map viewer.\n\nDrag: pan · Wheel: zoom · Click: identify and select\nArrow keys: pan · +/-: zoom")))));

        var toc = new Border
        {
            Width = 200,
            Background = new SolidColorBrush(Color.Parse("#F7F9FC")),
            BorderBrush = new SolidColorBrush(Color.Parse("#C8D3E0")),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new StackPanel
            {
                Children =
                {
                    new Border { Background = new SolidColorBrush(Color.Parse("#E6EEF7")), Padding = new Thickness(8, 4),
                        Child = new TextBlock { Text = "Contents", FontWeight = FontWeight.SemiBold } },
                    _toc,
                },
            },
        };

        var statusBar = new DockPanel { Background = new SolidColorBrush(Color.Parse("#E6EEF7")) };
        DockPanel.SetDock(_coords, Dock.Right);
        statusBar.Children.Add(_coords);
        statusBar.Children.Add(_status);

        var center = new DockPanel();
        DockPanel.SetDock(_attributes, Dock.Right);
        center.Children.Add(_attributes);
        center.Children.Add(_canvas);

        var root = new DockPanel();
        DockPanel.SetDock(ribbon, Dock.Top);
        DockPanel.SetDock(statusBar, Dock.Bottom);
        DockPanel.SetDock(toc, Dock.Left);
        root.Children.Add(ribbon);
        root.Children.Add(statusBar);
        root.Children.Add(toc);
        root.Children.Add(center);
        Content = root;

        _canvas.ContextMenu = CreateLayerMenu();
        _canvas.ViewChanged += UpdateStatus;
        _canvas.PointerMovedOnMap += UpdateCoordinates;
        _canvas.Clicked += p => _ = IdentifyAsync(p);
        _attributes.CloseRequested += () => { _attributes.IsVisible = false; SetSelection([]); };
        _attributes.ZoomToSelectionRequested += ZoomToSelection;
        _attributes.FeatureSelected += feature =>
        {
            _attributes.ShowAttributes(feature);
            SetSelection([feature], keepPane: true);
        };

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => UpdateStatus();
        timer.Start();

        Opened += (_, _) => LoadDefaults();
        Closed += (_, _) => { _renderer?.Dispose(); _map?.Dispose(); };
    }

    private void LoadDefaults()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "data");
        var map = Path.Combine(dir, "84.map");
        var theme = Path.Combine(dir, "vtm-elemnt-2026.xml");
        if (File.Exists(map) && File.Exists(theme))
            TryLoad(map, theme);
        else
            _status.Text = "Open a .map file and a render theme to begin.";
    }

    private void SetTool(MapTool tool)
    {
        _canvas.Tool = tool;
        foreach (var (key, button) in _toolButtons)
            Ribbon.SetActive(button, key == tool);
    }

    // ---- loading ---------------------------------------------------------------------------------------------

    private bool TryLoad(string mapPath, string themePath, string? styleLayer = null)
    {
        try
        {
            var map = mapPath == _mapPath && _map != null ? _map : MapFile.Open(mapPath);
            RenderTheme theme;
            try
            {
                theme = RenderTheme.Load(themePath, styleLayer);
            }
            catch
            {
                if (!ReferenceEquals(map, _map)) map.Dispose();
                throw;
            }

            var newMap = !ReferenceEquals(map, _map);
            var renderer = new MapRenderer(map, theme, new Mapsforge.Core.Scene.RenderOptions { StrokeScale = _strokeScale });
            _canvas.SetRenderer(renderer);
            _renderer = renderer;
            var oldMap = _map;
            _map = map;
            _theme = theme;
            _mapPath = mapPath;
            _themePath = themePath;
            if (newMap && oldMap != null)
                _ = Task.Delay(4000).ContinueWith(_ => oldMap.Dispose());

            _updatingStyles = true;
            _styles.ItemsSource = theme.StyleLayers;
            _styles.DisplayMemberBinding = new Avalonia.Data.Binding(nameof(StyleLayer.Name));
            _styles.SelectedItem = theme.StyleLayers.FirstOrDefault(l => l.Id == theme.SelectedStyleLayer);
            _updatingStyles = false;
            _styles.IsEnabled = theme.StyleLayers.Count > 0;

            SetSelection([]);
            if (newMap)
            {
                BuildToc();
                ZoomFullExtent(startView: true);
            }
            UpdateStatus();
            return true;
        }
        catch (Exception ex)
        {
            _ = ShowMessageAsync("Could not load data", ex.Message);
            return false;
        }
    }

    private void LoadTheme(string styleLayerId)
    {
        if (_mapPath != null && _themePath != null)
            TryLoad(_mapPath, _themePath, styleLayerId);
    }

    private void BuildToc()
    {
        _toc.ItemsSource = null;
        if (_map == null)
            return;
        var check = new CheckBox { Content = Path.GetFileName(_mapPath), IsChecked = true };
        check.IsCheckedChanged += (_, _) =>
        {
            _canvas.MapVisible = check.IsChecked == true;
            _canvas.InvalidateVisual();
        };
        var item = new TreeViewItem { Header = check, Tag = _map, ContextMenu = CreateLayerMenu() };
        // like ArcGIS Pro, a right click selects the layer before the menu opens
        item.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(item).Properties.IsRightButtonPressed)
                _toc.SelectedItem = item;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        var root = new TreeViewItem
        {
            Header = new TextBlock { Text = "Map", FontWeight = FontWeight.SemiBold },
            IsExpanded = true,
            ItemsSource = new[] { item },
        };
        _toc.ItemsSource = new[] { root };
        _toc.SelectedItem = item;
    }

    private ContextMenu CreateLayerMenu()
    {
        MenuItem Entry(string header, string glyph, Action action)
        {
            var entry = new MenuItem { Header = header, Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets") } };
            entry.Click += (_, _) => action();
            return entry;
        }

        return new ContextMenu
        {
            ItemsSource = new object[]
            {
                Entry("Zoom To Layer", "\uE7B3", () => ZoomFullExtent()),
                Entry("Feature Count", "\uE9D2", () => _ = ShowFeatureCountAsync()),
                Entry("Clear Selection", "\uE894", () => SetSelection([])),
                new Separator(),
                Entry("Use Style...", "\uE790", () => _ = OpenThemeAsync()),
                Entry("Change Source...", "\uE8E5", () => _ = OpenMapAsync()),
            },
        };
    }

    private async Task ShowFeatureCountAsync()
    {
        if (_map == null || _theme == null)
            return;
        var map = _map;
        var theme = _theme;
        var view = _canvas.View;
        var (x0, y0) = view.ScreenToWorld(0, 0);
        var (x1, y1) = view.ScreenToWorld(view.Width, view.Height);
        var zoom = Math.Clamp((int)Math.Round(view.Zoom), 0, 21);
        var count = await Task.Run(() => FeatureQuery.Count(map, theme, zoom,
            Math.Min(x0, x1), Math.Min(y0, y1), Math.Max(x0, x1), Math.Max(y0, y1)));
        await ShowMessageAsync("Feature Count",
            $"{Path.GetFileName(_mapPath)}\nFeatures in the current view: {count.Total:N0} ({count.Tiles} tiles)\n\n" +
            $"Points: {count.Points:N0}\nLines: {count.Lines:N0}\nPolygons: {count.Polygons:N0}");
    }

    private async Task OpenMapAsync()
    {
        var file = await PickAsync("Open Mapsforge map", "Mapsforge map", "*.map");
        if (file != null && _themePath != null)
            TryLoad(file, _themePath, _theme?.SelectedStyleLayer);
        else if (file != null)
            await ShowMessageAsync("Open Mapsforge map", "Open a render theme first.");
    }

    private async Task OpenThemeAsync()
    {
        var file = await PickAsync("Open render theme", "Render theme", "*.xml");
        if (file != null && _mapPath != null)
            TryLoad(_mapPath, file);
        else if (file != null)
            await ShowMessageAsync("Open render theme", "Open a map first.");
    }

    private async Task<string?> PickAsync(string title, string name, string pattern)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(name) { Patterns = [pattern] }],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    // ---- navigation ------------------------------------------------------------------------------------------

    private void ZoomFullExtent(bool startView = false)
    {
        if (_map == null)
            return;
        var info = _map.Info;
        if (startView)
        {
            // Start at the Domtoren in Utrecht when it lies within the map, otherwise at the map's own start position.
            const double domLat = 52.09065, domLon = 5.12314;
            var inMap = domLat >= info.MinLat && domLat <= info.MaxLat && domLon >= info.MinLon && domLon <= info.MaxLon;
            if (inMap || (info.StartLat != null && info.StartLon != null))
            {
                var lat = inMap ? domLat : info.StartLat!.Value;
                var lon = inMap ? domLon : info.StartLon!.Value;
                _canvas.NavigateTo(_canvas.View with
                {
                    CenterX = WebMercator.LonToX(lon),
                    CenterY = WebMercator.LatToY(lat),
                    Zoom = inMap ? 16 : Math.Clamp(info.StartZoom ?? 12, 0, 20),
                }, animate: false);
                return;
            }
        }
        _canvas.ZoomToBounds(WebMercator.LonToX(info.MinLon), WebMercator.LatToY(info.MaxLat),
            WebMercator.LonToX(info.MaxLon), WebMercator.LatToY(info.MinLat), animate: !startView);
    }

    private void ZoomToSelection()
    {
        if (_selection.Count == 0)
            return;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var feature in _selection)
        {
            minX = Math.Min(minX, feature.X); maxX = Math.Max(maxX, feature.X);
            minY = Math.Min(minY, feature.Y); maxY = Math.Max(maxY, feature.Y);
            foreach (var ring in feature.Rings)
                for (var i = 0; i + 1 < ring.Length; i += 2)
                {
                    minX = Math.Min(minX, ring[i]); maxX = Math.Max(maxX, ring[i]);
                    minY = Math.Min(minY, ring[i + 1]); maxY = Math.Max(maxY, ring[i + 1]);
                }
        }
        if (maxX - minX < 1e-9 && maxY - minY < 1e-9)
        {
            _canvas.NavigateTo(_canvas.View with { CenterX = minX, CenterY = minY, Zoom = Math.Max(_canvas.View.Zoom, 16) });
            return;
        }
        _canvas.ZoomToBounds(minX, minY, maxX, maxY, padding: 60);
    }

    private void ChangeLineWidth(float factor)
    {
        if (_renderer == null)
            return;
        _strokeScale = Math.Clamp(_strokeScale * factor, 0.3f, 4f);
        _renderer.Options.StrokeScale = _strokeScale;
        _renderer.ClearTiles();
    }

    // ---- identify / selection ----------------------------------------------------------------------------------

    private async Task IdentifyAsync(Point screen)
    {
        if (_map == null || _theme == null)
            return;
        var map = _map;
        var theme = _theme;
        var view = _canvas.View;
        var (wx, wy) = view.ScreenToWorld(screen.X, screen.Y);
        var tolerance = IdentifyTolerancePixels / view.Scale;
        var zoom = Math.Clamp((int)Math.Round(view.Zoom), 0, 21);
        var id = ++_identifyId;

        IReadOnlyList<MapFeature> found;
        try
        {
            found = await Task.Run(() => FeatureQuery.Identify(map, theme, zoom, wx, wy, tolerance));
        }
        catch (Exception ex)
        {
            _status.Text = "Identify failed: " + ex.Message;
            return;
        }
        if (id != _identifyId)
            return;

        _attributes.IsVisible = true;
        _attributes.Show(found);
        SetSelection(found.Count > 0 ? [found[0]] : [], keepPane: true);
    }

    private void SetSelection(IReadOnlyList<MapFeature> features, bool keepPane = false)
    {
        _selection = features;
        if (_renderer != null)
            _renderer.Selection = features;
        if (!keepPane && features.Count == 0)
            _attributes.Show([]);
    }

    // ---- status ----------------------------------------------------------------------------------------------

    private void UpdateStatus()
    {
        _backButton.IsEnabled = _canvas.CanGoBack;
        _forwardButton.IsEnabled = _canvas.CanGoForward;
        if (_renderer == null)
            return;
        var view = _canvas.View;
        var lat = WebMercator.YToLat(view.CenterY);
        var scale = WebMercator.MetersPerPixel(lat, view.Zoom) / 0.00028; // 96 dpi screen
        var stats = _renderer.Stats;
        _status.Text = $"1:{scale:N0}   zoom {view.Zoom:F2}   tiles {stats.TilesReady}/{stats.TilesVisible}   labels {stats.Labels}   " +
            $"{(stats.UsesGpu ? "GPU" : "CPU")}   {stats.FrameMilliseconds:F1} ms" +
            (stats.LastError != null ? "   error: " + stats.LastError : "");
    }

    private void UpdateCoordinates(Point p)
    {
        var (x, y) = _canvas.View.ScreenToWorld(p.X, p.Y);
        _coords.Text = $"{WebMercator.YToLat(y):F5}°, {WebMercator.XToLon(x):F5}°";
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var ok = new Button { Content = "OK", HorizontalAlignment = HorizontalAlignment.Right, Width = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 16,
                Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, ok },
            },
        };
        ok.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }
}
