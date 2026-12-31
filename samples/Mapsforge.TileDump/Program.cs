using System.Diagnostics;
using System.Globalization;
using Mapsforge.Core;
using Mapsforge.Core.MapData;
using Mapsforge.Core.Theme;
using Mapsforge.Skia;
using SkiaSharp;

// Renders a view of a Mapsforge map to a PNG on the CPU. Usage:
//   TileDump <map> <theme.xml> <lat> <lon> <zoom> <out.png> [width height] [styleLayerId]
if (args.Length < 6)
{
    Console.WriteLine("Usage: TileDump <map> <theme.xml> <lat> <lon> <zoom> <out.png> [width height] [styleLayerId]");
    return 1;
}

using var map = MapFile.Open(args[0]);
var info = map.Info;
Console.WriteLine($"Map v{info.FileVersion}, bounds {info.MinLat:F4},{info.MinLon:F4} - {info.MaxLat:F4},{info.MaxLon:F4}, intervals: " +
    string.Join(" ", info.ZoomIntervals.Select(i => $"[{i.MinZoom}-{i.MaxZoom} base {i.BaseZoom}]")));

var theme = RenderTheme.Load(args[1], args.Length > 8 ? args[8] : null);
Console.WriteLine($"Theme style layer: {theme.SelectedStyleLayer}");

var lat = double.Parse(args[2], CultureInfo.InvariantCulture);
var lon = double.Parse(args[3], CultureInfo.InvariantCulture);
var zoom = double.Parse(args[4], CultureInfo.InvariantCulture);
var width = args.Length > 7 ? int.Parse(args[6]) : 1024;
var height = args.Length > 7 ? int.Parse(args[7]) : 768;

using var renderer = new MapRenderer(map, theme);
var viewport = new Viewport(WebMercator.LonToX(lon), WebMercator.LatToY(lat), zoom, width, height);
using var surface = SKSurface.Create(new SKImageInfo(width, height));

var timer = Stopwatch.StartNew();
for (var frame = 0; frame < 400; frame++)
{
    renderer.Render(surface.Canvas, null, viewport, 1f);
    if (!renderer.NeedsAnotherFrame)
        break;
    Thread.Sleep(5);
}
Console.WriteLine($"Rendered in {timer.ElapsedMilliseconds} ms: {renderer.Stats.TilesReady}/{renderer.Stats.TilesVisible} tiles, {renderer.Stats.Labels} labels" +
    (renderer.Stats.LastError is { } error ? $", error: {error}" : ""));

using var image = surface.Snapshot();
using var data = image.Encode(SKEncodedImageFormat.Png, 100);
File.WriteAllBytes(args[5], data.ToArray());
return 0;
