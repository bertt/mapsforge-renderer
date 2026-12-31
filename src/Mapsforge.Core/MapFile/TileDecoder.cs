using System.Text;

namespace Mapsforge.Core.MapData;

/// <summary>Decodes the binary payload of one base-zoom tile into POIs and ways in world coordinates.</summary>
internal static class TileDecoder
{
    private const int DebugSignatureLength = 32;

    public static MapTileData Decode(byte[] data, ZoomInterval interval, MapFileInfo info, double originLat, double originLon)
    {
        var r = new ByteReader(data);
        var debug = interval.HasDebugInfo;
        if (debug) r.Skip(DebugSignatureLength);

        var rows = interval.MaxZoom - interval.MinZoom + 1;
        var poiCounts = new int[rows];
        var wayCounts = new int[rows];
        for (var i = 0; i < rows; i++)
        {
            poiCounts[i] = r.ReadVarU();
            wayCounts[i] = r.ReadVarU();
        }
        var firstWayOffset = r.ReadVarU();
        var waysStart = r.Position + firstWayOffset;

        var pois = new List<Poi>(poiCounts.Sum());
        for (var row = 0; row < rows; row++)
        for (var i = 0; i < poiCounts[row]; i++)
            pois.Add(ReadPoi(r, info, debug, originLat, originLon, interval.MinZoom + row));

        r.Position = waysStart;
        var ways = new List<Way>(wayCounts.Sum());
        for (var row = 0; row < rows; row++)
        for (var i = 0; i < wayCounts[row]; i++)
        {
            var way = ReadWay(r, info, debug, originLat, originLon, interval.MinZoom + row);
            if (way != null)
                ways.Add(way);
        }

        return new MapTileData { Pois = pois.ToArray(), Ways = ways.ToArray() };
    }

    private static Poi ReadPoi(ByteReader r, MapFileInfo info, bool debug, double originLat, double originLon, int minZoom)
    {
        if (debug) r.Skip(DebugSignatureLength);
        var lat = originLat + r.ReadVarS() / 1e6;
        var lon = originLon + r.ReadVarS() / 1e6;
        var special = r.ReadByte();
        var layer = (special >> 4) - 5;
        var tags = ReadTags(r, info.PoiTags, special & 0x0F, out var tagKey);
        var flags = r.ReadByte();
        var name = (flags & 0x80) != 0 ? r.ReadString() : null;
        var house = (flags & 0x40) != 0 ? r.ReadString() : null;
        if ((flags & 0x20) != 0) r.ReadVarS(); // elevation, not used for rendering

        return new Poi
        {
            X = WebMercator.LonToX(lon),
            Y = WebMercator.LatToY(lat),
            Layer = layer,
            MinZoom = minZoom,
            Tags = tags,
            Name = name,
            HouseNumber = house,
            TagKey = tagKey,
        };
    }

    private static Way? ReadWay(ByteReader r, MapFileInfo info, bool debug, double originLat, double originLon, int minZoom)
    {
        if (debug) r.Skip(DebugSignatureLength);
        var size = r.ReadVarU();
        var end = r.Position + size;
        try
        {
            r.Skip(2); // sub-tile bitmask
            var special = r.ReadByte();
            var layer = (special >> 4) - 5;
            var tags = ReadTags(r, info.WayTags, special & 0x0F, out var tagKey);
            var flags = r.ReadByte();
            var name = (flags & 0x80) != 0 ? r.ReadString() : null;
            var house = (flags & 0x40) != 0 ? r.ReadString() : null;
            var reference = (flags & 0x20) != 0 ? r.ReadString() : null;
            var hasLabel = (flags & 0x10) != 0;
            var labelDLat = hasLabel ? r.ReadVarS() : 0;
            var labelDLon = hasLabel ? r.ReadVarS() : 0;
            var blockCount = (flags & 0x08) != 0 ? r.ReadVarU() : 1;
            var doubleDelta = (flags & 0x04) != 0;

            var blocks = new double[blockCount][][];
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            double firstLat = 0, firstLon = 0;
            for (var b = 0; b < blockCount; b++)
            {
                var ringCount = r.ReadVarU();
                var rings = new double[ringCount][];
                for (var c = 0; c < ringCount; c++)
                {
                    var nodeCount = r.ReadVarU();
                    var ring = new double[nodeCount * 2];
                    var lat = originLat + r.ReadVarS() / 1e6;
                    var lon = originLon + r.ReadVarS() / 1e6;
                    if (b == 0 && c == 0) { firstLat = lat; firstLon = lon; }
                    Store(ring, 0, lat, lon, ref minX, ref minY, ref maxX, ref maxY);

                    int dLat = 0, dLon = 0;
                    for (var i = 1; i < nodeCount; i++)
                    {
                        var a = r.ReadVarS();
                        var o = r.ReadVarS();
                        if (doubleDelta) { dLat += a; dLon += o; }
                        else { dLat = a; dLon = o; }
                        lat += dLat / 1e6;
                        lon += dLon / 1e6;
                        Store(ring, i, lat, lon, ref minX, ref minY, ref maxX, ref maxY);
                    }
                    rings[c] = ring;
                }
                blocks[b] = rings;
            }

            if (blocks.Length == 0 || blocks[0].Length == 0 || blocks[0][0].Length < 4)
                return null;

            var first = blocks[0][0];
            var closed = first[0] == first[^2] && first[1] == first[^1];

            double labelX = double.NaN, labelY = double.NaN;
            if (hasLabel)
            {
                // The label offset is relative to the first node; fall back to tile-relative if that lands outside the way.
                var x = WebMercator.LonToX(firstLon + labelDLon / 1e6);
                var y = WebMercator.LatToY(firstLat + labelDLat / 1e6);
                var margin = Math.Max(maxX - minX, maxY - minY);
                if (x < minX - margin || x > maxX + margin || y < minY - margin || y > maxY + margin)
                {
                    x = WebMercator.LonToX(originLon + labelDLon / 1e6);
                    y = WebMercator.LatToY(originLat + labelDLat / 1e6);
                }
                labelX = x;
                labelY = y;
            }

            return new Way
            {
                Layer = layer,
                MinZoom = minZoom,
                Tags = tags,
                Name = name,
                HouseNumber = house,
                Ref = reference,
                TagKey = tagKey,
                LabelX = labelX,
                LabelY = labelY,
                Blocks = blocks,
                MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY,
                IsClosed = closed,
            };
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException)
        {
            return null;
        }
        finally
        {
            r.Position = end;
        }
    }

    private static void Store(double[] ring, int index, double lat, double lon, ref double minX, ref double minY, ref double maxX, ref double maxY)
    {
        var x = WebMercator.LonToX(lon);
        var y = WebMercator.LatToY(lat);
        ring[index * 2] = x;
        ring[index * 2 + 1] = y;
        if (x < minX) minX = x;
        if (x > maxX) maxX = x;
        if (y < minY) minY = y;
        if (y > maxY) maxY = y;
    }

    private static Tag[] ReadTags(ByteReader r, Tag[] table, int count, out string tagKey)
    {
        var tags = new Tag[count];
        var key = new StringBuilder(count);
        for (var i = 0; i < count; i++)
        {
            var id = r.ReadVarU();
            var tag = table[id];
            if (tag.Value.Length == 2 && tag.Value[0] == '%')
            {
                var value = tag.Value[1] switch
                {
                    'b' => r.ReadByte().ToString(),
                    'h' => r.ReadShort().ToString(),
                    'i' => r.ReadInt().ToString(),
                    'f' => r.ReadFloat().ToString(System.Globalization.CultureInfo.InvariantCulture),
                    's' => r.ReadString(),
                    _ => tag.Value,
                };
                tag = new Tag(tag.Key, value);
                key.Append((char)id).Append(value).Append('\u0001');
            }
            else
            {
                key.Append((char)id);
            }
            tags[i] = tag;
        }
        tagKey = key.ToString();
        return tags;
    }
}
