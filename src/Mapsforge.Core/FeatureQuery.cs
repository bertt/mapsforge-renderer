using Mapsforge.Core.MapData;
using Mapsforge.Core.Scene;
using Mapsforge.Core.Theme;

namespace Mapsforge.Core;

public enum FeatureKind { Point, Line, Polygon }

/// <summary>A map feature returned by <see cref="FeatureQuery"/>, with its attributes and geometry in world coordinates.</summary>
public sealed class MapFeature
{
    public FeatureKind Kind { get; init; }
    public IReadOnlyList<Tag> Tags { get; init; } = [];
    public string? Name { get; init; }
    public string? Ref { get; init; }
    public string? HouseNumber { get; init; }
    public int Layer { get; init; }
    public double X { get; init; }
    public double Y { get; init; }
    /// <summary>Rings of the geometry as interleaved x,y world coordinates (empty for points).</summary>
    public IReadOnlyList<double[]> Rings { get; init; } = [];
    /// <summary>Index into <see cref="Rings"/> where each block (outer ring followed by its holes) starts.</summary>
    public IReadOnlyList<int> BlockStarts { get; init; } = [];
    public double Distance { get; init; }

    public string Title
    {
        get
        {
            if (!string.IsNullOrEmpty(Name)) return Name;
            foreach (var key in new[] { "highway", "waterway", "railway", "natural", "landuse", "leisure", "amenity", "place", "building" })
                if (Tags.FirstOrDefault(t => t.Key == key) is { Key: not null } t)
                    return $"{t.Key} = {t.Value}";
            return Tags.Count > 0 ? $"{Tags[0].Key} = {Tags[0].Value}" : Kind.ToString();
        }
    }
}

/// <summary>Result of <see cref="FeatureQuery.Count"/>.</summary>
public readonly record struct FeatureCount(int Points, int Lines, int Polygons, int Tiles)
{
    public int Total => Points + Lines + Polygons;
}

/// <summary>Hit testing ("identify") against the features that are actually drawn by the theme at a zoom level.</summary>
public static class FeatureQuery
{
    /// <param name="zoom">Integer zoom level at which features are evaluated.</param>
    /// <param name="toleranceWorld">Pick tolerance in world units (use pixels / (256 * 2^zoom)).</param>
    public static IReadOnlyList<MapFeature> Identify(MapFile map, RenderTheme theme, int zoom, double wx, double wy, double toleranceWorld)
    {
        var n = 1 << zoom;
        var tileX = Math.Clamp((int)(wx * n), 0, n - 1);
        var tileY = Math.Clamp((int)(wy * n), 0, n - 1);
        var (_, tiles) = map.QueryTile(zoom, tileX, tileY);
        var result = new List<MapFeature>();

        foreach (var tile in tiles)
        {
            foreach (var poi in tile.Pois)
            {
                if (poi.MinZoom > zoom) continue;
                var dist = Math.Sqrt((poi.X - wx) * (poi.X - wx) + (poi.Y - wy) * (poi.Y - wy));
                if (dist > toleranceWorld * 1.5) continue;
                if (!theme.MatchPoi(poi, zoom).Any(i => i is SymbolInstruction or CircleInstruction or CaptionInstruction)) continue;
                result.Add(new MapFeature
                {
                    Kind = FeatureKind.Point, Tags = poi.Tags, Name = poi.Name, HouseNumber = poi.HouseNumber,
                    Layer = poi.Layer, X = poi.X, Y = poi.Y, Distance = dist,
                });
            }

            foreach (var way in tile.Ways)
            {
                if (way.MinZoom > zoom ||
                    wx < way.MinX - toleranceWorld || wx > way.MaxX + toleranceWorld ||
                    wy < way.MinY - toleranceWorld || wy > way.MaxY + toleranceWorld)
                    continue;

                var instructions = theme.MatchWay(way, zoom);
                var drawsArea = way.IsClosed && instructions.Any(i => i is AreaInstruction);
                var drawsLine = instructions.Any(i => i is LineInstruction or LineSymbolInstruction);
                if (!drawsArea && !drawsLine) continue;

                double best = double.MaxValue;
                if (drawsLine)
                    foreach (var block in way.Blocks)
                        foreach (var ring in block)
                            best = Math.Min(best, DistanceToPolyline(ring, wx, wy));
                var kind = FeatureKind.Line;
                if (drawsArea && best > toleranceWorld && way.Blocks.Any(b => Contains(b, wx, wy)))
                {
                    best = 0;
                    kind = FeatureKind.Polygon;
                }
                else if (drawsArea && !drawsLine)
                {
                    continue;
                }
                if (best > toleranceWorld) continue;

                var rings = new List<double[]>();
                var blockStarts = new List<int>();
                foreach (var block in way.Blocks)
                {
                    blockStarts.Add(rings.Count);
                    rings.AddRange(block);
                }
                var (lx, ly) = TileSceneBuilder.LabelPosition(way);
                result.Add(new MapFeature
                {
                    Kind = kind, Tags = way.Tags, Name = way.Name, Ref = way.Ref, HouseNumber = way.HouseNumber,
                    Layer = way.Layer, X = lx, Y = ly, Rings = rings, BlockStarts = blockStarts,
                    // polygons rank behind lines/points; smaller areas first
                    Distance = kind == FeatureKind.Polygon ? 1 + (way.MaxX - way.MinX) * (way.MaxY - way.MinY) : best,
                });
            }
        }

        return result.OrderBy(f => f.Kind == FeatureKind.Polygon ? 1 : 0).ThenBy(f => f.Distance).ToList();
    }

    /// <summary>
    /// Counts the features that the theme draws at <paramref name="zoom"/> inside a world extent, grouped by kind.
    /// Features stored in several tiles are counted once.
    /// </summary>
    public static FeatureCount Count(MapFile map, RenderTheme theme, int zoom, double minX, double minY, double maxX, double maxY)
    {
        // when the extent spans many tiles, look up coarser tiles; base tiles are shared anyway
        var lookupZoom = zoom;
        int x0, x1, y0, y1;
        while (true)
        {
            var n = 1 << lookupZoom;
            x0 = Math.Clamp((int)(minX * n), 0, n - 1); x1 = Math.Clamp((int)(maxX * n), 0, n - 1);
            y0 = Math.Clamp((int)(minY * n), 0, n - 1); y1 = Math.Clamp((int)(maxY * n), 0, n - 1);
            if ((long)(x1 - x0 + 1) * (y1 - y0 + 1) <= 64 || lookupZoom == 0) break;
            lookupZoom--;
        }

        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        int points = 0, lines = 0, polygons = 0, tileCount = 0;
        for (var ty = y0; ty <= y1; ty++)
            for (var tx = x0; tx <= x1; tx++)
            {
                tileCount++;
                foreach (var tile in map.QueryTile(lookupZoom, tx, ty).Item2)
                {
                    foreach (var poi in tile.Pois)
                    {
                        if (poi.MinZoom > zoom || poi.X < minX || poi.X > maxX || poi.Y < minY || poi.Y > maxY || !seen.Add(poi)) continue;
                        if (theme.MatchPoi(poi, zoom).Any(i => i is SymbolInstruction or CircleInstruction or CaptionInstruction))
                            points++;
                    }
                    foreach (var way in tile.Ways)
                    {
                        if (way.MinZoom > zoom || way.MaxX < minX || way.MinX > maxX || way.MaxY < minY || way.MinY > maxY || !seen.Add(way)) continue;
                        var instructions = theme.MatchWay(way, zoom);
                        if (instructions.Any(i => i is LineInstruction or LineSymbolInstruction)) lines++;
                        else if (way.IsClosed && instructions.Any(i => i is AreaInstruction)) polygons++;
                    }
                }
            }
        return new FeatureCount(points, lines, polygons, tileCount);
    }

    private static double DistanceToPolyline(double[] ring, double px, double py)
    {
        var best = double.MaxValue;
        for (var i = 0; i + 3 < ring.Length; i += 2)
        {
            double ax = ring[i], ay = ring[i + 1], bx = ring[i + 2], by = ring[i + 3];
            double dx = bx - ax, dy = by - ay;
            var len2 = dx * dx + dy * dy;
            var t = len2 == 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / len2, 0, 1);
            var cx = ax + t * dx - px;
            var cy = ay + t * dy - py;
            best = Math.Min(best, Math.Sqrt(cx * cx + cy * cy));
        }
        return best;
    }

    /// <summary>Even-odd containment over all rings of a block (outer ring plus holes).</summary>
    private static bool Contains(double[][] block, double px, double py)
    {
        var inside = false;
        foreach (var ring in block)
        {
            var count = ring.Length / 2;
            for (int i = 0, j = count - 1; i < count; j = i++)
            {
                double xi = ring[i * 2], yi = ring[i * 2 + 1], xj = ring[j * 2], yj = ring[j * 2 + 1];
                if ((yi > py) != (yj > py) && px < (xj - xi) * (py - yi) / (yj - yi) + xi)
                    inside = !inside;
            }
        }
        return inside;
    }
}
