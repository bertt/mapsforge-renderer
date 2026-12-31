using Mapsforge.Core.Theme;

namespace Mapsforge.Core.Scene;

public readonly record struct TileKey(int Zoom, int X, int Y);

public enum DrawKind { Area, Casing, Line, LineSymbol }

/// <summary>
/// One resolved drawing operation in tile-local logical pixels (0..<see cref="TileScene.TileSize"/>).
/// Stroke widths, dashes and symbol sizes are already scaled for the tile's zoom level.
/// </summary>
public sealed class DrawOp
{
    public DrawKind Kind { get; init; }
    public RenderInstruction Instruction { get; init; } = null!;
    /// <summary>Interleaved x,y point arrays. Areas: contours filled with the even-odd rule. Lines: open or closed polylines.</summary>
    public float[][] Rings { get; init; } = [];
    public uint Color { get; init; }
    public float Width { get; init; }
    public float[]? Dash { get; init; }
    /// <summary>Scale applied to symbol size, gap and start offset (line symbols only).</summary>
    public float Scale { get; init; } = 1;
    public long SortKey { get; init; }
}

public enum PointKind { Caption, Circle, Symbol }

/// <summary>A point feature (label, circle or symbol) in normalized world coordinates; placed per frame so that labels never clip at tile borders.</summary>
public sealed class PointItem
{
    public PointKind Kind { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    public RenderInstruction Instruction { get; init; } = null!;
    public string? Text { get; init; }
    public int Priority { get; init; }
}

/// <summary>The fully resolved, renderer-independent content of one map tile.</summary>
public sealed class TileScene
{
    public const int TileSize = 256;

    public TileKey Key { get; init; }
    public uint Background { get; init; }
    public IReadOnlyList<DrawOp> Ops { get; init; } = [];
    public IReadOnlyList<PointItem> Points { get; init; } = [];
}

/// <summary>Scaling knobs for stroke widths, text and symbols.</summary>
public sealed class RenderOptions
{
    /// <summary>Multiplier for all line widths and dash lengths.</summary>
    public float StrokeScale { get; set; } = 1f;
    public float TextScale { get; set; } = 1f;
    public float SymbolScale { get; set; } = 1f;

    /// <summary>Line widths grow with zoom (like VTM) between <see cref="StrokeMinZoom"/> and <see cref="StrokeMaxZoom"/>.</summary>
    public int StrokeMinZoom { get; set; } = 12;
    public int StrokeMaxZoom { get; set; } = 17;
    public float StrokeIncreasePerZoom { get; set; } = 1.3f;

    public float ZoomStrokeFactor(int zoom) =>
        zoom <= StrokeMinZoom ? 1f : MathF.Pow(StrokeIncreasePerZoom, Math.Min(zoom, StrokeMaxZoom) - StrokeMinZoom);
}
