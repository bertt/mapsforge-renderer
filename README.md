# Mapsforge Renderer for .NET

A fast .NET library that renders [Mapsforge](https://github.com/mapsforge/mapsforge) `.map` vector files using
Mapsforge/VTM XML render themes, plus an Avalonia desktop viewer with GPU-accelerated drawing.
The pipeline is inspired by [VTM](https://github.com/mapsforge/vtm): decode vector tiles once, turn them into
compact, pre-styled draw lists, rasterize each tile into a GPU texture and compose the textures every frame.

## Projects

| Project | Description |
|---|---|
| `src/Mapsforge.Core` | Platform-neutral: map file reader, theme parser/matcher, tile scene builder, viewport math, feature query (identify). |
| `src/Mapsforge.Skia` | SkiaSharp rasterizer and `MapRenderer` (tile textures on the GPU, label placement, selection highlight). |
| `samples/Mapsforge.Viewer` | Avalonia desktop viewer with a ribbon, contents pane, identify/select pane and status bar. |
| `samples/Mapsforge.Mapsui` | Minimal [Mapsui](https://mapsui.com) 5 app: Mapsui handles navigation, a custom style renderer (`MapsforgeStyleRenderer`) draws the map with `MapRenderer`; click identifies and highlights features. |
| `samples/Mapsforge.TileDump` | Console tool that renders a view to a PNG on the CPU (useful for tests and docs). |
| `data/` | Sample `84.map` (Netherlands, Utrecht area), `vtm-elemnt-2026.xml` theme and its symbols. |

## Build and run

```powershell
dotnet build MapsforgeRenderer.slnx
dotnet run --project samples/Mapsforge.Viewer
dotnet run --project samples/Mapsforge.Mapsui
# render a PNG (lat lon zoom output [width height] [styleLayerId])
dotnet run --project samples/Mapsforge.TileDump -- data/84.map data/vtm-elemnt-2026.xml 52.09 5.12 15 out.png
```

Requires the .NET 10 SDK.

## Viewer

* **Explore** (default): drag to pan, mouse wheel zooms around the cursor (smoothed), click identifies features.
* **Zoom In / Zoom Out**: click, or drag a box. Middle-drag always pans. Keyboard: arrows pan, `+`/`-` zoom.
* **Full Extent**, **Previous / Next Extent** (view history), **Zoom To Selection**, **Clear Selection**.
* **Identify and select**: clicking lists the features under the cursor (points, lines, polygons that the theme
  draws) in the right-hand pane; the tags of the chosen feature are shown and the feature is highlighted on the map.
* **Style layer** combo box (from the theme's `stylemenu`), **line width** buttons, **Open Map** / **Open Style**.
* Status bar: map scale, zoom, tiles, labels, GPU/CPU and frame time; cursor coordinates (lat/lon).

<img width="1602" height="1039" alt="image" src="https://github.com/user-attachments/assets/24af39fb-7d30-43e5-807f-6846c617ed1f" />

## Library usage

```csharp
using var map = MapFile.Open("84.map");
var theme = RenderTheme.Load("vtm-elemnt-2026.xml");      // optionally a style layer id
using var renderer = new MapRenderer(map, theme);

// inside an SKCanvas draw callback (pass the GRContext for GPU tile textures, or null for CPU)
var view = new Viewport(WebMercator.LonToX(5.12), WebMercator.LatToY(52.09), zoom: 15, width, height);
renderer.Render(canvas, grContext, view, density);

// identify
var features = FeatureQuery.Identify(map, theme, 15, worldX, worldY, toleranceWorld);
renderer.Selection = features.Take(1).ToList();
```

`Viewport` works in normalized Web Mercator world coordinates (0..1) and device-independent pixels.
`MapRenderer` owns neither the `MapFile` nor the theme; dispose them yourself.
`Render` must be called from a single (render) thread; tile building runs on background tasks and raises
`Invalidated` when new tiles are ready. Keep drawing while `NeedsAnotherFrame` is true.

## License

The code is released under the [MIT License](LICENSE). The sample data is covered by its own terms (see below).

## Sample data

`data/84.map` and `data/vtm-elemnt-2026.xml` come from [bertt/WahooMapStyles](https://github.com/bertt/WahooMapStyles/tree/main/styles/bertt).
The map is derived from OpenStreetMap data (© OpenStreetMap contributors, [ODbL](https://www.openstreetmap.org/copyright)).

## Architecture

See [docs/architecture.md](docs/architecture.md).
