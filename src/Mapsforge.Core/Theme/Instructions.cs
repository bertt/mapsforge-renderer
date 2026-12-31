namespace Mapsforge.Core.Theme;

public enum StrokeCap { Butt, Round, Square }

[Flags]
public enum FontStyle { Normal = 0, Bold = 1, Italic = 2 }

/// <summary>Base class of all drawing instructions of a render theme. <see cref="Order"/> is the document order and defines z-order.</summary>
public abstract class RenderInstruction
{
    public int Order { get; internal set; }
}

public sealed class LineInstruction : RenderInstruction
{
    public uint Stroke { get; init; }
    public float Width { get; init; }
    public float[]? DashArray { get; init; }
    public StrokeCap Cap { get; init; } = StrokeCap.Round;
    public string? OutlineId { get; init; }
    public bool IsFixedWidth { get; init; }
}

public sealed class AreaInstruction : RenderInstruction
{
    public uint Fill { get; init; }
    public bool HasFill { get; init; }
    public uint Stroke { get; init; }
    public float StrokeWidth { get; init; }
}

public sealed class CaptionInstruction : RenderInstruction
{
    public string Key { get; init; } = "name";
    public FontStyle Style { get; init; }
    public float Size { get; init; } = 10;
    public int Priority { get; init; }
    public uint Fill { get; init; } = 0xFF000000;
    public uint Stroke { get; init; } = 0xFFFFFFFF;
    public float StrokeWidth { get; init; }
    public float Dy { get; init; }
}

public sealed class CircleInstruction : RenderInstruction
{
    public float Radius { get; init; }
    public uint Fill { get; init; }
    public uint Stroke { get; init; }
    public float StrokeWidth { get; init; }
}

public sealed class SymbolInstruction : RenderInstruction
{
    public string Path { get; init; } = "";
    public float Width { get; init; }
    public float Height { get; init; }
    public int Priority { get; init; }
}

/// <summary>Symbol repeated along a line.</summary>
public sealed class LineSymbolInstruction : RenderInstruction
{
    public string Path { get; init; } = "";
    public float Width { get; init; }
    public float Height { get; init; }
    public bool Repeat { get; init; }
    public float Gap { get; init; } = 200;
    public float Start { get; init; } = 30;
    public bool Rotate { get; init; } = true;
}

/// <summary>Casing drawn below lines that reference it by id; the extra width is applied on both sides.</summary>
public sealed record OutlineStyle(uint Stroke, float Width);

/// <summary>One entry of the theme's style menu (e.g. a colour scheme).</summary>
public sealed record StyleLayer(string Id, string Name, bool IsDefault);
