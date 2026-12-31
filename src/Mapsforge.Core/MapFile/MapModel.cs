namespace Mapsforge.Core.MapData;

/// <summary>A key/value pair attached to a point of interest or way.</summary>
public readonly record struct Tag(string Key, string Value);

/// <summary>A zoom interval of the map file: items stored for base zoom <see cref="BaseZoom"/> serve zoom levels MinZoom..MaxZoom.</summary>
public sealed class ZoomInterval
{
    public int BaseZoom { get; init; }
    public int MinZoom { get; init; }
    public int MaxZoom { get; init; }
    public long SubFileStart { get; init; }
    public long SubFileSize { get; init; }

    internal int MinTileX, MaxTileX, MinTileY, MaxTileY;
    internal int Columns => MaxTileX - MinTileX + 1;
    internal int Rows => MaxTileY - MinTileY + 1;
    internal bool HasDebugInfo;
}

/// <summary>Metadata read from the header of a Mapsforge map file.</summary>
public sealed class MapFileInfo
{
    public int FileVersion { get; init; }
    public long FileSize { get; init; }
    public DateTimeOffset CreationDate { get; init; }
    public double MinLat { get; init; }
    public double MinLon { get; init; }
    public double MaxLat { get; init; }
    public double MaxLon { get; init; }
    public int TileSize { get; init; }
    public string Projection { get; init; } = "";
    public bool HasDebugInfo { get; init; }
    public double? StartLat { get; init; }
    public double? StartLon { get; init; }
    public int? StartZoom { get; init; }
    public string? LanguagePreference { get; init; }
    public string? Comment { get; init; }
    public string? CreatedBy { get; init; }
    public IReadOnlyList<ZoomInterval> ZoomIntervals { get; init; } = [];

    internal Tag[] PoiTags { get; init; } = [];
    internal Tag[] WayTags { get; init; } = [];

    public int MinZoom => ZoomIntervals.Count == 0 ? 0 : ZoomIntervals.Min(i => i.MinZoom);
}

/// <summary>A point of interest decoded from a tile. Position is in normalized world coordinates.</summary>
public sealed class Poi
{
    public double X { get; init; }
    public double Y { get; init; }
    public int Layer { get; init; }
    public int MinZoom { get; init; }
    public Tag[] Tags { get; init; } = [];
    public string? Name { get; init; }
    public string? HouseNumber { get; init; }
    /// <summary>Compact identifier of the tag combination, used for rule match caching.</summary>
    public string TagKey { get; init; } = "";
}

/// <summary>A way (line or polygon) decoded from a tile. Coordinates are normalized world coordinates.</summary>
public sealed class Way
{
    public int Layer { get; init; }
    public int MinZoom { get; init; }
    public Tag[] Tags { get; init; } = [];
    public string? Name { get; init; }
    public string? HouseNumber { get; init; }
    public string? Ref { get; init; }
    public string TagKey { get; init; } = "";

    /// <summary>Label anchor stored in the file, or NaN when absent.</summary>
    public double LabelX { get; init; } = double.NaN;
    public double LabelY { get; init; } = double.NaN;

    /// <summary>Blocks of rings; each ring is an interleaved x,y array. In a block, ring 0 is the outer ring and the others are holes.</summary>
    public double[][][] Blocks { get; init; } = [];

    public double MinX { get; init; }
    public double MinY { get; init; }
    public double MaxX { get; init; }
    public double MaxY { get; init; }

    /// <summary>True when the first ring starts and ends in the same node.</summary>
    public bool IsClosed { get; init; }
}

/// <summary>All items of one base-zoom tile of the map file.</summary>
public sealed class MapTileData
{
    public static readonly MapTileData Empty = new();

    public Poi[] Pois { get; init; } = [];
    public Way[] Ways { get; init; } = [];
}
