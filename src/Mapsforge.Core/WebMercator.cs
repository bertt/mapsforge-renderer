namespace Mapsforge.Core;

/// <summary>
/// Spherical Web Mercator helpers. "World" coordinates are normalized to [0,1] on both axes,
/// with (0,0) at the north-west corner (180°W, ~85.05°N) so that tile x/y at zoom z are simply world * 2^z.
/// </summary>
public static class WebMercator
{
    public const double MaxLatitude = 85.0511287798066;

    public static double LonToX(double lon) => (lon + 180.0) / 360.0;

    public static double LatToY(double lat)
    {
        lat = Math.Clamp(lat, -MaxLatitude, MaxLatitude);
        var sin = Math.Sin(lat * Math.PI / 180.0);
        return 0.5 - Math.Log((1 + sin) / (1 - sin)) / (4 * Math.PI);
    }

    public static double XToLon(double x) => x * 360.0 - 180.0;

    public static double YToLat(double y)
    {
        var n = Math.PI * (1 - 2 * y);
        return Math.Atan(Math.Sinh(n)) * 180.0 / Math.PI;
    }

    /// <summary>Ground resolution in metres per (logical 256px tile) pixel at the given latitude and zoom.</summary>
    public static double MetersPerPixel(double lat, double zoom, int tileSize = 256) =>
        Math.Cos(lat * Math.PI / 180.0) * 2 * Math.PI * 6378137.0 / (tileSize * Math.Pow(2, zoom));
}
