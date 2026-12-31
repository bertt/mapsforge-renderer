using Mapsforge.Core.MapData;
using Mapsforge.Core.Theme;

namespace Mapsforge.Core.Scene;

/// <summary>Turns map data plus a render theme into a <see cref="TileScene"/> for a given tile. Thread-safe.</summary>
public sealed class TileSceneBuilder
{
    private const float DecimationEpsilon = 0.4f;
    private const float CullMarginPx = 24f;

    private readonly MapFile _map;
    private readonly RenderTheme _theme;
    private readonly RenderOptions _options;

    public TileSceneBuilder(MapFile map, RenderTheme theme, RenderOptions? options = null)
    {
        _map = map;
        _theme = theme;
        _options = options ?? new RenderOptions();
    }

    public TileScene Build(int zoom, int tileX, int tileY)
    {
        var (_, tiles) = _map.QueryTile(zoom, tileX, tileY);
        var n = 1 << zoom;
        var scale = (double)n * TileScene.TileSize; // world units -> tile pixels
        var originX = (double)tileX;
        var originY = (double)tileY;
        var margin = CullMarginPx / scale;
        double minWx = tileX / (double)n, maxWx = (tileX + 1) / (double)n;
        double minWy = tileY / (double)n, maxWy = (tileY + 1) / (double)n;

        var ops = new List<DrawOp>();
        var points = new List<PointItem>();
        var strokeFactor = _options.StrokeScale * _options.ZoomStrokeFactor(zoom);

        foreach (var tile in tiles)
        {
            foreach (var poi in tile.Pois)
            {
                if (poi.MinZoom > zoom || poi.X < minWx || poi.X >= maxWx || poi.Y < minWy || poi.Y >= maxWy)
                    continue;
                foreach (var instruction in _theme.MatchPoi(poi, zoom))
                    AddPoint(points, instruction, poi.X, poi.Y, poi.Tags, poi.Name, null, poi.HouseNumber);
            }

            foreach (var way in tile.Ways)
            {
                if (way.MinZoom > zoom ||
                    way.MaxX < minWx - margin || way.MinX > maxWx + margin ||
                    way.MaxY < minWy - margin || way.MinY > maxWy + margin)
                    continue;
                if ((way.MaxX - way.MinX) * scale < 0.5 && (way.MaxY - way.MinY) * scale < 0.5)
                    continue;

                var instructions = _theme.MatchWay(way, zoom);
                if (instructions.Count == 0)
                    continue;

                float[][]? lineRings = null;
                foreach (var instruction in instructions)
                {
                    switch (instruction)
                    {
                        case AreaInstruction area when way.IsClosed:
                            foreach (var block in way.Blocks)
                            {
                                var rings = ToPixels(block, originX, originY, scale);
                                ops.Add(new DrawOp
                                {
                                    Kind = DrawKind.Area,
                                    Instruction = area,
                                    Rings = rings,
                                    Color = area.Fill,
                                    Width = area.StrokeWidth * strokeFactor,
                                    SortKey = SortKey(way.Layer, DrawKind.Area, area.Order),
                                });
                            }
                            break;

                        case LineInstruction line:
                            lineRings ??= ToPixels(way.Blocks.SelectMany(b => b).ToArray(), originX, originY, scale);
                            var width = line.IsFixedWidth ? line.Width * _options.StrokeScale : line.Width * strokeFactor;
                            var dashScale = line.IsFixedWidth ? _options.StrokeScale : strokeFactor;
                            if (line.OutlineId != null && _theme.GetOutline(line.OutlineId) is { } outline)
                            {
                                ops.Add(new DrawOp
                                {
                                    Kind = DrawKind.Casing,
                                    Instruction = line,
                                    Rings = lineRings,
                                    Color = outline.Stroke,
                                    Width = width + 2 * outline.Width * dashScale,
                                    SortKey = SortKey(way.Layer, DrawKind.Casing, line.Order),
                                });
                            }
                            ops.Add(new DrawOp
                            {
                                Kind = DrawKind.Line,
                                Instruction = line,
                                Rings = lineRings,
                                Color = line.Stroke,
                                Width = width,
                                Dash = line.DashArray?.Select(d => d * dashScale).ToArray(),
                                SortKey = SortKey(way.Layer, DrawKind.Line, line.Order),
                            });
                            break;

                        case LineSymbolInstruction symbol when symbol.Repeat:
                            lineRings ??= ToPixels(way.Blocks.SelectMany(b => b).ToArray(), originX, originY, scale);
                            ops.Add(new DrawOp
                            {
                                Kind = DrawKind.LineSymbol,
                                Instruction = symbol,
                                Rings = lineRings,
                                Scale = _options.SymbolScale,
                                SortKey = SortKey(way.Layer, DrawKind.LineSymbol, symbol.Order),
                            });
                            break;

                        case CaptionInstruction or SymbolInstruction or CircleInstruction:
                            var (lx, ly) = LabelPosition(way);
                            if (lx >= minWx && lx < maxWx && ly >= minWy && ly < maxWy)
                                AddPoint(points, instruction, lx, ly, way.Tags, way.Name, way.Ref, way.HouseNumber);
                            break;
                    }
                }
            }
        }

        ops.Sort((a, b) => a.SortKey.CompareTo(b.SortKey));
        return new TileScene
        {
            Key = new TileKey(zoom, tileX, tileY),
            Background = _theme.MapBackground,
            Ops = ops,
            Points = points,
        };
    }

    private static long SortKey(int layer, DrawKind kind, int order)
    {
        var cls = kind switch { DrawKind.Area => 0, DrawKind.Casing => 1, _ => 2 };
        return ((long)(Math.Clamp(layer, -8, 15) + 8) << 40) | ((long)cls << 32) | (uint)order;
    }

    private void AddPoint(List<PointItem> points, RenderInstruction instruction, double x, double y,
        Tag[] tags, string? name, string? reference, string? house)
    {
        switch (instruction)
        {
            case CaptionInstruction caption:
                var text = caption.Key switch
                {
                    "name" => name,
                    "ref" => reference,
                    "addr:housenumber" => house,
                    var key => tags.FirstOrDefault(t => t.Key == key).Value,
                };
                if (!string.IsNullOrEmpty(text))
                    points.Add(new PointItem { Kind = PointKind.Caption, X = x, Y = y, Instruction = caption, Text = text, Priority = caption.Priority });
                break;
            case CircleInstruction circle:
                points.Add(new PointItem { Kind = PointKind.Circle, X = x, Y = y, Instruction = circle, Priority = 100 });
                break;
            case SymbolInstruction symbol:
                points.Add(new PointItem { Kind = PointKind.Symbol, X = x, Y = y, Instruction = symbol, Priority = symbol.Priority });
                break;
        }
    }

    internal static (double X, double Y) LabelPosition(Way way) =>
        double.IsNaN(way.LabelX) ? ((way.MinX + way.MaxX) / 2, (way.MinY + way.MaxY) / 2) : (way.LabelX, way.LabelY);

    private static float[][] ToPixels(double[][] rings, double originX, double originY, double scale)
    {
        var result = new float[rings.Length][];
        for (var r = 0; r < rings.Length; r++)
        {
            var src = rings[r];
            var count = src.Length / 2;
            var dst = new float[src.Length];
            var dx = (float)(src[0] * scale - originX * TileScene.TileSize);
            var dy = (float)(src[1] * scale - originY * TileScene.TileSize);
            dst[0] = dx;
            dst[1] = dy;
            var written = 1;
            for (var i = 1; i < count; i++)
            {
                var x = (float)(src[i * 2] * scale - originX * TileScene.TileSize);
                var y = (float)(src[i * 2 + 1] * scale - originY * TileScene.TileSize);
                var last = i == count - 1;
                if (!last && MathF.Abs(x - dst[written * 2 - 2]) < DecimationEpsilon && MathF.Abs(y - dst[written * 2 - 1]) < DecimationEpsilon)
                    continue;
                dst[written * 2] = x;
                dst[written * 2 + 1] = y;
                written++;
            }
            result[r] = written * 2 == dst.Length ? dst : dst[..(written * 2)];
        }
        return result;
    }
}
