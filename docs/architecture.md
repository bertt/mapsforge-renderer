# Architecture

```
.map file ──MapFile/TileDecoder──▶ MapTileData (world coords, tags)
                                        │  RenderTheme (rules → instructions, cached per tag set)
                                        ▼
                               TileSceneBuilder ──▶ TileScene (sorted DrawOps + point items)
                                        │  background tasks
                                        ▼
                    TileRasterizer ──▶ GPU texture per 256 px tile (SkiaSharp / GRContext)
                                        ▼
        MapRenderer.Render: compose textures + overlay (symbols, collision-free captions, selection)
```

## Core
* **MapFile**: parses the header (versions 3–5) and the tile index; reads sub-file tiles through positional I/O
  and keeps an LRU cache of lazily decoded base-zoom tiles. Views at zoom above a base zoom clip/cull its geometry.
* **RenderTheme**: parses `<rule>` trees, `stylemenu` categories, style symbols and outline layers. Matching results
  are cached per distinct tag set, which makes styling of repeated features nearly free.
* **TileSceneBuilder**: culls by bounding box, decimates sub-pixel vertices and emits draw ops ordered by way layer,
  then areas, casings and lines. Points are emitted only by the tile containing them, so labels are not duplicated.
* **FeatureQuery**: hit-tests only what the theme draws; points and lines rank by distance, polygons last (smaller first).

## Skia
* Tiles are rasterized into GPU surfaces within a per-frame time budget (8 ms); parents/children serve as
  placeholders while a tile is missing, so panning and zooming never show holes.
* Texture rectangles are snapped to device pixels. Fractional zoom scales the textures of the nearest integer zoom.
* Captions and symbols are drawn per frame over the tiles with greedy collision detection, so text stays upright and crisp.
* Without a `GRContext` the same code path renders into CPU surfaces.

## Viewer
`MapCanvas` hosts an `ICustomDrawOperation` that leases Avalonia's Skia canvas (and its GPU context) and calls
`MapRenderer.Render`. Input (pan, zoom animation, box zoom, extent history) is handled in the control; identify
runs on a background task.
