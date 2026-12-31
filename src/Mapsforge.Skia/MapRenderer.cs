using System.Collections.Concurrent;
using System.Diagnostics;
using Mapsforge.Core;
using Mapsforge.Core.MapData;
using Mapsforge.Core.Scene;
using Mapsforge.Core.Theme;
using SkiaSharp;

namespace Mapsforge.Skia;

/// <summary>Per-frame statistics, useful for a status bar.</summary>
public sealed class RenderStats
{
    public int Zoom { get; internal set; }
    public int TilesVisible { get; internal set; }
    public int TilesReady { get; internal set; }
    public int TilesPending { get; internal set; }
    public int TilesRasterized { get; internal set; }
    public int TilesCached { get; internal set; }
    public int Labels { get; internal set; }
    public double FrameMilliseconds { get; internal set; }
    public bool UsesGpu { get; internal set; }
    public string? LastError { get; internal set; }
}

/// <summary>
/// Renders a Mapsforge map onto a Skia canvas. Tile scenes are built on worker threads; the finished scenes are
/// rasterized into textures (GPU surfaces when a <see cref="GRContext"/> is supplied) on the calling render thread and
/// composed every frame. Labels, symbols and the selection highlight are drawn per frame in screen space so they never clip at tile borders.
/// </summary>
public sealed class MapRenderer : IDisposable
{
    private const int MaxCachedTiles = 450;
    private const double RasterizeBudgetMs = 8;

    private sealed class TileEntry
    {
        public TileKey Key;
        public volatile TileScene? Scene;
        public SKImage? Image;
        public bool Rasterized;
        public long LastUsed;
    }

    private readonly TileSceneBuilder _builder;
    private readonly SymbolCache _symbols;
    private readonly TileRasterizer _rasterizer;
    private readonly ConcurrentDictionary<TileKey, TileEntry> _tiles = new();
    private readonly SemaphoreSlim _workers = new(Math.Max(2, Environment.ProcessorCount - 1));
    private readonly Dictionary<(FontStyle, float), SKFont> _fonts = [];
    private readonly Dictionary<(string, FontStyle, float), float> _textWidths = [];
    private readonly SKPaint _imagePaint = new() { FilterQuality = SKFilterQuality.Medium, IsAntialias = true };
    private readonly SKPaint _shapePaint = new() { IsAntialias = true };
    private volatile HashSet<TileKey> _wanted = [];
    private GRContext? _gpu;
    private int _textureSize;
    private long _frame;
    private bool _disposed;
    private volatile bool _clearRequested;

    public MapRenderer(MapFile map, RenderTheme theme, RenderOptions? options = null)
    {
        Options = options ?? new RenderOptions();
        Theme = theme;
        Map = map;
        _builder = new TileSceneBuilder(map, theme, Options);
        _symbols = new SymbolCache(theme.BaseDirectory);
        _rasterizer = new TileRasterizer(_symbols);
    }

    public MapFile Map { get; }
    public RenderTheme Theme { get; }
    public RenderOptions Options { get; }
    public RenderStats Stats { get; } = new();

    /// <summary>True while tiles are still being built or rasterized; the host should render another frame.</summary>
    public bool NeedsAnotherFrame { get; private set; }

    /// <summary>Raised (from any thread) when background work produced something new to draw.</summary>
    public event Action? Invalidated;

    private IReadOnlyList<MapFeature> _selection = [];
    public IReadOnlyList<MapFeature> Selection
    {
        get => _selection;
        set { _selection = value; Invalidated?.Invoke(); }
    }

    /// <summary>
    /// Drawing happens in device pixels; only the translation of the current canvas matrix and its clip are respected.
    /// </summary>
    /// <param name="gpu">Skia GPU context for texture rendering, or null for CPU rasterization.</param>
    /// <param name="density">Device pixels per device-independent pixel (DPI scale).</param>
    public void Render(SKCanvas canvas, GRContext? gpu, Viewport viewport, float density)
    {
        var timer = Stopwatch.StartNew();
        _frame++;
        UseContext(gpu, density);

        // draw in device pixels, keeping only the translation (position of the control inside the window)
        var matrix = canvas.TotalMatrix;
        canvas.Save();
        canvas.SetMatrix(SKMatrix.CreateTranslation(matrix.TransX, matrix.TransY));
        try
        {
            RenderCore(canvas, viewport, density, timer);
        }
        finally
        {
            canvas.Restore();
        }
        Stats.FrameMilliseconds = timer.Elapsed.TotalMilliseconds;
    }

    private void RenderCore(SKCanvas canvas, Viewport viewport, float density, Stopwatch timer)
    {
        var zoom = Math.Clamp((int)Math.Round(viewport.Zoom), 0, 21);
        var n = 1 << zoom;
        var scale = viewport.Scale * density; // device pixels per world unit
        var halfW = viewport.Width * density / 2;
        var halfH = viewport.Height * density / 2;

        var x0 = Math.Clamp((int)Math.Floor((viewport.CenterX - halfW / scale) * n), 0, n - 1);
        var x1 = Math.Clamp((int)Math.Floor((viewport.CenterX + halfW / scale) * n), 0, n - 1);
        var y0 = Math.Clamp((int)Math.Floor((viewport.CenterY - halfH / scale) * n), 0, n - 1);
        var y1 = Math.Clamp((int)Math.Floor((viewport.CenterY + halfH / scale) * n), 0, n - 1);

        SKRect DeviceRect(int tz, int tx, int ty)
        {
            var m = 1 << tz;
            return new SKRect(
                (float)Math.Round((tx / (double)m - viewport.CenterX) * scale + halfW),
                (float)Math.Round((ty / (double)m - viewport.CenterY) * scale + halfH),
                (float)Math.Round(((tx + 1) / (double)m - viewport.CenterX) * scale + halfW),
                (float)Math.Round(((ty + 1) / (double)m - viewport.CenterY) * scale + halfH));
        }

        var visible = new List<TileKey>((x1 - x0 + 1) * (y1 - y0 + 1));
        for (var y = y0; y <= y1; y++)
        for (var x = x0; x <= x1; x++)
            visible.Add(new TileKey(zoom, x, y));
        _wanted = new HashSet<TileKey>(visible);

        canvas.Clear(PaintColor(Theme.MapBackground));

        var ready = 0;
        var rasterized = 0;
        var pending = false;
        var points = new List<PointItem>();

        foreach (var key in visible)
        {
            var entry = _tiles.GetOrAdd(key, Request);
            entry.LastUsed = _frame;
            var scene = entry.Scene;
            if (scene == null)
            {
                pending = true;
                DrawFallback(canvas, key, DeviceRect);
                continue;
            }

            if (!entry.Rasterized)
            {
                if (timer.Elapsed.TotalMilliseconds < RasterizeBudgetMs)
                {
                    Rasterize(entry, scene);
                    rasterized++;
                }
                else
                {
                    pending = true;
                    DrawFallback(canvas, key, DeviceRect);
                    points.AddRange(scene.Points);
                    continue;
                }
            }

            ready++;
            var rect = DeviceRect(zoom, key.X, key.Y);
            if (entry.Image != null)
                canvas.DrawImage(entry.Image, rect, _imagePaint);
            else
            {
                _shapePaint.Style = SKPaintStyle.Fill;
                _shapePaint.Color = PaintColor(scene.Background);
                canvas.DrawRect(rect, _shapePaint);
            }
            points.AddRange(scene.Points);
        }

        _gpu?.Flush();
        DrawSelection(canvas, viewport, density);
        var labels = DrawPoints(canvas, viewport, density, points);
        Evict();

        NeedsAnotherFrame = pending;
        Stats.Zoom = zoom;
        Stats.TilesVisible = visible.Count;
        Stats.TilesReady = ready;
        Stats.TilesPending = visible.Count - ready;
        Stats.TilesRasterized = rasterized;
        Stats.TilesCached = _tiles.Count;
        Stats.Labels = labels;
        Stats.UsesGpu = _gpu != null;
    }

    // ---- tile loading ----------------------------------------------------------------------------------------

    private TileEntry Request(TileKey key)
    {
        var entry = new TileEntry { Key = key, LastUsed = _frame };
        _ = Task.Run(async () =>
        {
            await _workers.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed)
                    return;
                if (!_wanted.Contains(key))
                {
                    _tiles.TryRemove(key, out _); // scrolled away before we got to it
                    return;
                }
                entry.Scene = _builder.Build(key.Zoom, key.X, key.Y);
            }
            catch (Exception ex)
            {
                Stats.LastError = $"Tile {key.Zoom}/{key.X}/{key.Y}: {ex.Message}";
                entry.Scene = new TileScene { Key = key, Background = Theme.MapBackground };
            }
            finally
            {
                _workers.Release();
            }
            Invalidated?.Invoke();
        });
        return entry;
    }

    /// <summary>Discards all cached tiles (e.g. after changing <see cref="Options"/>); they are rebuilt on the next frame. Thread-safe.</summary>
    public void ClearTiles()
    {
        _clearRequested = true;
        Invalidated?.Invoke();
    }

    private void UseContext(GRContext? gpu, float density)
    {
        var size = (int)Math.Ceiling(TileScene.TileSize * density);
        if (_clearRequested)
        {
            _clearRequested = false;
            _wanted = [];
            foreach (var entry in _tiles.Values)
                entry.Image?.Dispose();
            _tiles.Clear();
        }
        if (!ReferenceEquals(gpu, _gpu) || size != _textureSize)
        {
            foreach (var entry in _tiles.Values)
            {
                entry.Image?.Dispose();
                entry.Image = null;
                entry.Rasterized = false;
            }
            _gpu = gpu;
            _textureSize = size;
        }
    }

    private void Rasterize(TileEntry entry, TileScene scene)
    {
        entry.Rasterized = true;
        if (scene.Ops.Count == 0)
            return;

        var info = new SKImageInfo(_textureSize, _textureSize, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = (_gpu != null ? SKSurface.Create(_gpu, true, info, 4) : null) ?? SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Scale(_textureSize / (float)TileScene.TileSize);
        _rasterizer.Draw(scene, canvas);
        entry.Image = surface.Snapshot();
    }

    private void DrawFallback(SKCanvas canvas, TileKey key, Func<int, int, int, SKRect> deviceRect)
    {
        // a coarser tile that is already rasterized, scaled up
        for (var up = 1; up <= 4 && key.Zoom - up >= 0; up++)
        {
            var parent = new TileKey(key.Zoom - up, key.X >> up, key.Y >> up);
            if (_tiles.TryGetValue(parent, out var entry) && entry.Image is { } image)
            {
                var span = 1 << up;
                var size = image.Width / (float)span;
                var sx = (key.X & (span - 1)) * size;
                var sy = (key.Y & (span - 1)) * size;
                canvas.DrawImage(image, new SKRect(sx, sy, sx + size, sy + size), deviceRect(key.Zoom, key.X, key.Y), _imagePaint);
                return;
            }
        }

        // finer tiles, scaled down
        for (var i = 0; i < 4; i++)
        {
            var child = new TileKey(key.Zoom + 1, key.X * 2 + (i & 1), key.Y * 2 + (i >> 1));
            if (_tiles.TryGetValue(child, out var entry) && entry.Image is { } image)
                canvas.DrawImage(image, deviceRect(child.Zoom, child.X, child.Y), _imagePaint);
        }
    }

    private void Evict()
    {
        if (_tiles.Count <= MaxCachedTiles)
            return;
        foreach (var entry in _tiles.Values.Where(e => e.LastUsed < _frame - 1).OrderBy(e => e.LastUsed).Take(_tiles.Count - MaxCachedTiles * 3 / 4))
        {
            if (_tiles.TryRemove(entry.Key, out var removed))
                removed.Image?.Dispose();
        }
    }

    // ---- per-frame overlay -----------------------------------------------------------------------------------

    private int DrawPoints(SKCanvas canvas, Viewport viewport, float density, List<PointItem> points)
    {
        var scale = viewport.Scale * density;
        var halfW = viewport.Width * density / 2;
        var halfH = viewport.Height * density / 2;
        var width = viewport.Width * density;
        var height = viewport.Height * density;
        var occupied = new CollisionGrid();

        float ScreenX(double wx) => (float)((wx - viewport.CenterX) * scale + halfW);
        float ScreenY(double wy) => (float)((wy - viewport.CenterY) * scale + halfH);

        foreach (var item in points.Where(p => p.Kind != PointKind.Caption).OrderBy(p => p.Instruction.Order))
        {
            float x = ScreenX(item.X), y = ScreenY(item.Y);
            if (x < -64 || y < -64 || x > width + 64 || y > height + 64)
                continue;

            if (item.Instruction is CircleInstruction circle)
            {
                var radius = circle.Radius * Options.SymbolScale * density;
                _shapePaint.Style = SKPaintStyle.Fill;
                _shapePaint.Color = PaintColor(circle.Fill);
                canvas.DrawCircle(x, y, radius, _shapePaint);
                if (circle.StrokeWidth > 0 && (circle.Stroke >> 24) != 0)
                {
                    _shapePaint.Style = SKPaintStyle.Stroke;
                    _shapePaint.StrokeWidth = circle.StrokeWidth * density;
                    _shapePaint.Color = PaintColor(circle.Stroke);
                    canvas.DrawCircle(x, y, radius, _shapePaint);
                }
                occupied.Add(new SKRect(x - radius, y - radius, x + radius, y + radius));
            }
            else if (item.Instruction is SymbolInstruction symbol && _symbols.Get(symbol.Path) is { } image)
            {
                var w = (symbol.Width > 0 ? symbol.Width : image.Width) * Options.SymbolScale * density;
                var h = symbol.Height > 0 ? symbol.Height * Options.SymbolScale * density : w * image.Height / image.Width;
                var rect = new SKRect(x - w / 2, y - h / 2, x + w / 2, y + h / 2);
                canvas.DrawImage(image, rect, _imagePaint);
                occupied.Add(rect);
            }
        }

        var placed = 0;
        using var textPaint = new SKPaint { IsAntialias = true, StrokeJoin = SKStrokeJoin.Round };
        foreach (var item in points.Where(p => p.Kind == PointKind.Caption).OrderBy(p => p.Priority).ThenBy(p => p.Instruction.Order))
        {
            var caption = (CaptionInstruction)item.Instruction;
            float x = ScreenX(item.X), y = ScreenY(item.Y) + caption.Dy * density;
            if (x < -200 || y < -50 || x > width + 200 || y > height + 50)
                continue;

            var font = GetFont(caption.Style, caption.Size * Options.TextScale * density);
            var textWidth = MeasureText(item.Text!, caption.Style, font);
            var metrics = font.Metrics;
            var baseline = y - (metrics.Ascent + metrics.Descent) / 2;
            var pad = 2 * density;
            var box = new SKRect(x - textWidth / 2 - pad, baseline + metrics.Ascent - pad, x + textWidth / 2 + pad, baseline + metrics.Descent + pad);
            if (!occupied.TryAdd(box))
                continue;

            if (caption.StrokeWidth > 0 && (caption.Stroke >> 24) != 0)
            {
                textPaint.Style = SKPaintStyle.Stroke;
                textPaint.StrokeWidth = caption.StrokeWidth * density;
                textPaint.Color = PaintColor(caption.Stroke);
                canvas.DrawText(item.Text!, x - textWidth / 2, baseline, font, textPaint);
            }
            textPaint.Style = SKPaintStyle.Fill;
            textPaint.Color = PaintColor(caption.Fill);
            canvas.DrawText(item.Text!, x - textWidth / 2, baseline, font, textPaint);
            placed++;
        }
        return placed;
    }

    private void DrawSelection(SKCanvas canvas, Viewport viewport, float density)
    {
        if (_selection.Count == 0)
            return;

        var scale = viewport.Scale * density;
        var halfW = viewport.Width * density / 2;
        var halfH = viewport.Height * density / 2;
        var fill = new SKColor(0, 200, 255, 70);
        var outline = new SKColor(0, 150, 255);

        foreach (var feature in _selection)
        {
            if (feature.Kind == FeatureKind.Point)
            {
                var px = (float)((feature.X - viewport.CenterX) * scale + halfW);
                var py = (float)((feature.Y - viewport.CenterY) * scale + halfH);
                _shapePaint.Style = SKPaintStyle.Fill;
                _shapePaint.Color = fill;
                canvas.DrawCircle(px, py, 14 * density, _shapePaint);
                _shapePaint.Style = SKPaintStyle.Stroke;
                _shapePaint.StrokeWidth = 3 * density;
                _shapePaint.Color = outline;
                canvas.DrawCircle(px, py, 14 * density, _shapePaint);
                continue;
            }

            using var path = new SKPath { FillType = SKPathFillType.EvenOdd };
            foreach (var ring in feature.Rings)
            {
                for (var i = 0; i + 1 < ring.Length; i += 2)
                {
                    var px = (float)((ring[i] - viewport.CenterX) * scale + halfW);
                    var py = (float)((ring[i + 1] - viewport.CenterY) * scale + halfH);
                    if (i == 0) path.MoveTo(px, py);
                    else path.LineTo(px, py);
                }
            }

            if (feature.Kind == FeatureKind.Polygon)
            {
                _shapePaint.Style = SKPaintStyle.Fill;
                _shapePaint.Color = fill;
                canvas.DrawPath(path, _shapePaint);
            }
            _shapePaint.Style = SKPaintStyle.Stroke;
            _shapePaint.StrokeJoin = SKStrokeJoin.Round;
            _shapePaint.StrokeCap = SKStrokeCap.Round;
            _shapePaint.StrokeWidth = (feature.Kind == FeatureKind.Line ? 7 : 4) * density;
            _shapePaint.Color = feature.Kind == FeatureKind.Line ? new SKColor(0, 200, 255, 170) : outline;
            canvas.DrawPath(path, _shapePaint);
        }
    }

    private SKFont GetFont(FontStyle style, float size)
    {
        size = MathF.Round(size * 2) / 2;
        if (!_fonts.TryGetValue((style, size), out var font))
        {
            var fontStyle = style switch
            {
                FontStyle.Bold | FontStyle.Italic => SKFontStyle.BoldItalic,
                FontStyle.Bold => SKFontStyle.Bold,
                FontStyle.Italic => SKFontStyle.Italic,
                _ => SKFontStyle.Normal,
            };
            _fonts[(style, size)] = font = new SKFont(SKTypeface.FromFamilyName(null, fontStyle), size);
        }
        return font;
    }

    private float MeasureText(string text, FontStyle style, SKFont font)
    {
        var key = (text, style, font.Size);
        if (!_textWidths.TryGetValue(key, out var width))
        {
            if (_textWidths.Count > 20000)
                _textWidths.Clear();
            using var measure = new SKPaint(font);
            _textWidths[key] = width = measure.MeasureText(text);
        }
        return width;
    }

    private static SKColor PaintColor(uint argb) => new(argb);

    public void Dispose()
    {
        _disposed = true;
        foreach (var entry in _tiles.Values)
            entry.Image?.Dispose();
        _tiles.Clear();
        foreach (var font in _fonts.Values)
            font.Dispose();
        _rasterizer.Dispose();
        _symbols.Dispose();
        _imagePaint.Dispose();
        _shapePaint.Dispose();
    }

    /// <summary>Coarse spatial hash used for greedy label collision detection.</summary>
    private sealed class CollisionGrid
    {
        private const int Cell = 96;
        private readonly Dictionary<(int, int), List<SKRect>> _cells = [];

        public void Add(SKRect rect)
        {
            for (var cy = (int)MathF.Floor(rect.Top / Cell); cy <= (int)MathF.Floor(rect.Bottom / Cell); cy++)
            for (var cx = (int)MathF.Floor(rect.Left / Cell); cx <= (int)MathF.Floor(rect.Right / Cell); cx++)
            {
                if (!_cells.TryGetValue((cx, cy), out var list))
                    _cells[(cx, cy)] = list = [];
                list.Add(rect);
            }
        }

        public bool TryAdd(SKRect rect)
        {
            for (var cy = (int)MathF.Floor(rect.Top / Cell); cy <= (int)MathF.Floor(rect.Bottom / Cell); cy++)
            for (var cx = (int)MathF.Floor(rect.Left / Cell); cx <= (int)MathF.Floor(rect.Right / Cell); cx++)
                if (_cells.TryGetValue((cx, cy), out var list) && list.Any(r => r.IntersectsWith(rect)))
                    return false;
            Add(rect);
            return true;
        }
    }
}
