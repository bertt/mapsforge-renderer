namespace Mapsforge.Core;

/// <summary>
/// Describes what part of the world is visible: a centre in normalized world coordinates, a (fractional) zoom level
/// and the control size in device-independent pixels. One zoom level doubles the scale; a 256 px tile covers the world at zoom 0.
/// </summary>
public readonly record struct Viewport(double CenterX, double CenterY, double Zoom, double Width, double Height)
{
    public const int TileSize = 256;
    public const double MinZoom = 0;
    public const double MaxZoom = 22;

    /// <summary>Device-independent pixels per world unit.</summary>
    public double Scale => TileSize * Math.Pow(2, Zoom);

    public (double X, double Y) ScreenToWorld(double sx, double sy) =>
        (CenterX + (sx - Width / 2) / Scale, CenterY + (sy - Height / 2) / Scale);

    public (double X, double Y) WorldToScreen(double wx, double wy) =>
        ((wx - CenterX) * Scale + Width / 2, (wy - CenterY) * Scale + Height / 2);

    /// <summary>Returns a viewport zoomed to <paramref name="newZoom"/> that keeps the world point under (sx, sy) fixed on screen.</summary>
    public Viewport ZoomAt(double sx, double sy, double newZoom)
    {
        newZoom = Math.Clamp(newZoom, MinZoom, MaxZoom);
        var (wx, wy) = ScreenToWorld(sx, sy);
        var scale = TileSize * Math.Pow(2, newZoom);
        return this with { Zoom = newZoom, CenterX = wx - (sx - Width / 2) / scale, CenterY = wy - (sy - Height / 2) / scale };
    }

    public Viewport PanBy(double dxPixels, double dyPixels) =>
        this with { CenterX = CenterX - dxPixels / Scale, CenterY = CenterY - dyPixels / Scale };

    /// <summary>Viewport that shows the world rectangle completely (with an optional pixel padding).</summary>
    public Viewport FitBounds(double minX, double minY, double maxX, double maxY, double padding = 0)
    {
        var w = Math.Max(maxX - minX, 1e-9);
        var h = Math.Max(maxY - minY, 1e-9);
        var availableW = Math.Max(Width - 2 * padding, 1);
        var availableH = Math.Max(Height - 2 * padding, 1);
        var zoom = Math.Min(Math.Log2(availableW / (TileSize * w)), Math.Log2(availableH / (TileSize * h)));
        return this with { Zoom = Math.Clamp(zoom, MinZoom, MaxZoom), CenterX = (minX + maxX) / 2, CenterY = (minY + maxY) / 2 };
    }
}
