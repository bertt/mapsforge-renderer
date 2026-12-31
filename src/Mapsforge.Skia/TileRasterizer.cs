using Mapsforge.Core.Scene;
using Mapsforge.Core.Theme;
using SkiaSharp;

namespace Mapsforge.Skia;

/// <summary>Loads and caches theme symbol bitmaps (PNG etc.) relative to the theme directory.</summary>
public sealed class SymbolCache : IDisposable
{
    private readonly string _baseDirectory;
    private readonly Dictionary<string, SKImage?> _images = [];

    public SymbolCache(string baseDirectory) => _baseDirectory = baseDirectory;

    public SKImage? Get(string path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        lock (_images)
        {
            if (_images.TryGetValue(path, out var cached))
                return cached;
            var full = Path.IsPathRooted(path) ? path : Path.Combine(_baseDirectory, path);
            SKImage? image = null;
            try
            {
                if (File.Exists(full))
                    image = SKImage.FromEncodedData(full);
            }
            catch (IOException) { }
            _images[path] = image;
            return image;
        }
    }

    public void Dispose()
    {
        lock (_images)
        {
            foreach (var image in _images.Values)
                image?.Dispose();
            _images.Clear();
        }
    }
}

/// <summary>Draws a <see cref="TileScene"/> onto a Skia canvas whose coordinate system is the 256x256 logical tile. Not thread-safe; use one instance per thread.</summary>
public sealed class TileRasterizer : IDisposable
{
    private readonly SymbolCache _symbols;
    private readonly SKPaint _paint = new() { IsAntialias = true };
    private readonly Dictionary<(float, float, float, float, int), SKPathEffect> _dashes = [];
    private readonly Dictionary<float[][], SKPath> _paths = new(ReferenceEqualityComparer.Instance);

    public TileRasterizer(SymbolCache symbols) => _symbols = symbols;

    public void Draw(TileScene scene, SKCanvas canvas)
    {
        canvas.Clear(ToColor(scene.Background));
        foreach (var op in scene.Ops)
        {
            switch (op.Kind)
            {
                case DrawKind.Area: DrawArea(op, canvas); break;
                case DrawKind.Casing:
                case DrawKind.Line: DrawLine(op, canvas); break;
                case DrawKind.LineSymbol: DrawLineSymbols(op, canvas); break;
            }
        }

        foreach (var path in _paths.Values)
            path.Dispose();
        _paths.Clear();
    }

    public void Dispose()
    {
        _paint.Dispose();
        foreach (var effect in _dashes.Values)
            effect.Dispose();
        _dashes.Clear();
    }

    private void DrawArea(DrawOp op, SKCanvas canvas)
    {
        var area = (AreaInstruction)op.Instruction;
        var path = GetPath(op.Rings, closed: true);
        if (area.HasFill)
        {
            Configure(_paint, SKPaintStyle.Fill, area.Fill);
            canvas.DrawPath(path, _paint);
        }
        if (op.Width > 0 && (area.Stroke >> 24) != 0)
        {
            Configure(_paint, SKPaintStyle.Stroke, area.Stroke);
            _paint.StrokeWidth = op.Width;
            canvas.DrawPath(path, _paint);
        }
    }

    private void DrawLine(DrawOp op, SKCanvas canvas)
    {
        var line = (LineInstruction)op.Instruction;
        Configure(_paint, SKPaintStyle.Stroke, op.Color);
        _paint.StrokeWidth = Math.Max(op.Width, 0.5f);
        _paint.StrokeJoin = SKStrokeJoin.Round;
        _paint.StrokeCap = ToCap(line.Cap);
        _paint.PathEffect = op.Kind == DrawKind.Line ? GetDash(op.Dash) : null;
        canvas.DrawPath(GetPath(op.Rings, closed: false), _paint);
        _paint.PathEffect = null;
    }

    private void DrawLineSymbols(DrawOp op, SKCanvas canvas)
    {
        var symbol = (LineSymbolInstruction)op.Instruction;
        var image = _symbols.Get(symbol.Path);
        if (image == null)
            return;

        var width = (symbol.Width > 0 ? symbol.Width : image.Width) * op.Scale;
        var height = symbol.Height > 0 ? symbol.Height * op.Scale : width * image.Height / image.Width;
        var gap = Math.Max(symbol.Gap * op.Scale, 1);
        var dest = new SKRect(-width / 2, -height / 2, width / 2, height / 2);
        using var imagePaint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium };

        foreach (var ring in op.Rings)
        {
            var next = symbol.Start * op.Scale;
            var travelled = 0f;
            for (var i = 0; i + 3 < ring.Length; i += 2)
            {
                float ax = ring[i], ay = ring[i + 1], bx = ring[i + 2], by = ring[i + 3];
                var length = MathF.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
                if (length <= 0)
                    continue;
                while (next <= travelled + length)
                {
                    var t = (next - travelled) / length;
                    canvas.Save();
                    canvas.Translate(ax + (bx - ax) * t, ay + (by - ay) * t);
                    if (symbol.Rotate)
                    {
                        var degrees = MathF.Atan2(by - ay, bx - ax) * 180f / MathF.PI;
                        if (degrees > 90) degrees -= 180;
                        else if (degrees < -90) degrees += 180;
                        canvas.RotateDegrees(degrees);
                    }
                    canvas.DrawImage(image, dest, imagePaint);
                    canvas.Restore();
                    if (!symbol.Repeat)
                        return;
                    next += gap;
                }
                travelled += length;
            }
        }
    }

    private SKPath GetPath(float[][] rings, bool closed)
    {
        if (_paths.TryGetValue(rings, out var cached))
            return cached;

        var path = new SKPath { FillType = SKPathFillType.EvenOdd };
        foreach (var ring in rings)
        {
            if (ring.Length < 4)
                continue;
            path.MoveTo(ring[0], ring[1]);
            for (var i = 2; i + 1 < ring.Length; i += 2)
                path.LineTo(ring[i], ring[i + 1]);
            if (closed)
                path.Close();
        }
        _paths[rings] = path;
        return path;
    }

    private SKPathEffect? GetDash(float[]? dash)
    {
        if (dash == null || dash.Length < 2)
            return null;
        var key = (dash[0], dash[1], dash.Length > 2 ? dash[2] : 0f, dash.Length > 3 ? dash[3] : 0f, dash.Length);
        if (!_dashes.TryGetValue(key, out var effect))
            _dashes[key] = effect = SKPathEffect.CreateDash(dash.Length % 2 == 0 ? dash : dash.Concat(dash).ToArray(), 0);
        return effect;
    }

    private static void Configure(SKPaint paint, SKPaintStyle style, uint argb)
    {
        paint.Style = style;
        paint.Color = ToColor(argb);
        paint.PathEffect = null;
    }

    internal static SKColor ToColor(uint argb) => new(argb);

    private static SKStrokeCap ToCap(StrokeCap cap) => cap switch
    {
        StrokeCap.Butt => SKStrokeCap.Butt,
        StrokeCap.Square => SKStrokeCap.Square,
        _ => SKStrokeCap.Round,
    };
}
