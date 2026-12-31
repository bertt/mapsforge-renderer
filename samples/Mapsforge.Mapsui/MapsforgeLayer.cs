using Mapsforge.Core;
using Mapsforge.Skia;
using Mapsui;
using Mapsui.Layers;
using Mapsui.Nts;
using Mapsui.Rendering;
using Mapsui.Rendering.Skia;
using Mapsui.Rendering.Skia.SkiaStyles;
using Mapsui.Styles;
using NetTopologySuite.Geometries;
using SkiaSharp;
using MapRenderer = Mapsforge.Skia.MapRenderer;

namespace Mapsforge.Mapsui;

/// <summary>Style that tells Mapsui to draw the feature with a <see cref="MapRenderer"/> instead of a vector symbol.</summary>
public sealed class MapsforgeStyle(MapRenderer renderer) : BaseStyle
{
    public MapRenderer Renderer { get; } = renderer;
}

/// <summary>
/// Mapsui style renderer that hands Mapsui's SkiaSharp canvas (and its GPU context, if any) to the Mapsforge renderer.
/// Mapsui viewports use spherical-mercator metres; they are converted to the normalized world coordinates used by Mapsforge.Core.
/// </summary>
public sealed class MapsforgeStyleRenderer : ISkiaStyleRenderer
{
    private const double HalfWorld = 20037508.342789244;

    public bool Draw(SKCanvas canvas, global::Mapsui.Viewport viewport, ILayer layer, IFeature feature, IStyle style,
        RenderService renderService, long iteration)
    {
        if (style is not MapsforgeStyle mapsforge)
            return false;

        var view = ToViewport(viewport);
        // Mapsui scales the canvas to device-independent units; Mapsforge wants the scale as the density
        mapsforge.Renderer.Render(canvas, canvas.Context as GRContext, view, canvas.TotalMatrix.ScaleX);
        return true;
    }

    public static Core.Viewport ToViewport(global::Mapsui.Viewport viewport) => new(
        (viewport.CenterX + HalfWorld) / (2 * HalfWorld),
        (HalfWorld - viewport.CenterY) / (2 * HalfWorld),
        Math.Log2(2 * HalfWorld / (Core.Viewport.TileSize * viewport.Resolution)),
        viewport.Width,
        viewport.Height);
}

/// <summary>Creates a layer that covers the whole world and is drawn by <see cref="MapsforgeStyleRenderer"/>.</summary>
public static class MapsforgeLayer
{
    private const double HalfWorld = 20037508.342789244;

    public static ILayer Create(MapRenderer renderer)
    {
        MapRenderer_Register();
        var factory = new GeometryFactory();
        var world = factory.CreatePolygon([
            new Coordinate(-HalfWorld, -HalfWorld), new Coordinate(HalfWorld, -HalfWorld),
            new Coordinate(HalfWorld, HalfWorld), new Coordinate(-HalfWorld, HalfWorld), new Coordinate(-HalfWorld, -HalfWorld)]);
        var feature = new GeometryFeature(world);
        feature.Styles.Add(new MapsforgeStyle(renderer));
        return new MemoryLayer("Mapsforge") { Features = [feature], Style = null };
    }

    private static bool _registered;

    private static void MapRenderer_Register()
    {
        if (_registered)
            return;
        _registered = true;
        global::Mapsui.Rendering.Skia.MapRenderer.RegisterStyleRenderer(typeof(MapsforgeStyle), new MapsforgeStyleRenderer());
    }
}
