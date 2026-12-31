using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Mapsforge.Core.MapData;

/// <summary>
/// Thread-safe random access reader for Mapsforge binary map files (format versions 3-5).
/// Tiles are decoded on demand using positional reads and kept in a small LRU cache.
/// </summary>
public sealed class MapFile : IDisposable
{
    private const string MagicBytes = "mapsforge binary OSM";
    private const int DebugSignatureLength = 32;
    private const int IndexDebugSignatureLength = 16;

    private readonly SafeFileHandle _handle;
    private readonly object _cacheLock = new();
    private readonly Dictionary<(int Interval, int X, int Y), LinkedListNode<CacheEntry>> _cache = new();
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly int _cacheCapacity;

    private sealed record CacheEntry((int Interval, int X, int Y) Key, Lazy<MapTileData> Data);

    private MapFile(SafeFileHandle handle, MapFileInfo info, int cacheCapacity)
    {
        _handle = handle;
        Info = info;
        _cacheCapacity = cacheCapacity;
    }

    public MapFileInfo Info { get; }

    public static MapFile Open(string path, int tileCacheCapacity = 128)
    {
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        try
        {
            return new MapFile(handle, ReadHeader(handle), tileCacheCapacity);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public void Dispose() => _handle.Dispose();

    /// <summary>
    /// Returns the decoded base tiles that cover the given view tile, together with the zoom interval they belong to.
    /// Items must still be filtered by <see cref="Poi.MinZoom"/> / <see cref="Way.MinZoom"/>.
    /// </summary>
    public (ZoomInterval Interval, IReadOnlyList<MapTileData> Tiles) QueryTile(int zoom, int tileX, int tileY)
    {
        var intervalIndex = SelectInterval(zoom);
        var interval = Info.ZoomIntervals[intervalIndex];
        var tiles = new List<MapTileData>();

        int x0, x1, y0, y1;
        if (zoom >= interval.BaseZoom)
        {
            var shift = zoom - interval.BaseZoom;
            x0 = x1 = tileX >> shift;
            y0 = y1 = tileY >> shift;
        }
        else
        {
            var shift = interval.BaseZoom - zoom;
            x0 = tileX << shift;
            x1 = ((tileX + 1) << shift) - 1;
            y0 = tileY << shift;
            y1 = ((tileY + 1) << shift) - 1;
        }

        x0 = Math.Max(x0, interval.MinTileX);
        x1 = Math.Min(x1, interval.MaxTileX);
        y0 = Math.Max(y0, interval.MinTileY);
        y1 = Math.Min(y1, interval.MaxTileY);

        for (var y = y0; y <= y1; y++)
        for (var x = x0; x <= x1; x++)
        {
            var data = GetBaseTile(intervalIndex, x, y);
            if (data.Pois.Length > 0 || data.Ways.Length > 0)
                tiles.Add(data);
        }
        return (interval, tiles);
    }

    private int SelectInterval(int zoom)
    {
        var intervals = Info.ZoomIntervals;
        for (var i = 0; i < intervals.Count; i++)
            if (zoom <= intervals[i].MaxZoom)
                return i;
        return intervals.Count - 1;
    }

    private MapTileData GetBaseTile(int intervalIndex, int x, int y)
    {
        var key = (intervalIndex, x, y);
        Lazy<MapTileData> lazy;
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                lazy = node.Value.Data;
            }
            else
            {
                lazy = new Lazy<MapTileData>(() => DecodeTile(intervalIndex, x, y), LazyThreadSafetyMode.ExecutionAndPublication);
                _cache[key] = _lru.AddFirst(new CacheEntry(key, lazy));
                while (_cache.Count > _cacheCapacity)
                {
                    _cache.Remove(_lru.Last!.Value.Key);
                    _lru.RemoveLast();
                }
            }
        }
        return lazy.Value;
    }

    // ---- header ----------------------------------------------------------------------------------------------

    private static MapFileInfo ReadHeader(SafeFileHandle handle)
    {
        var prefix = new byte[MagicBytes.Length + 4];
        ReadExactly(handle, prefix, 0);
        if (Encoding.ASCII.GetString(prefix, 0, MagicBytes.Length) != MagicBytes)
            throw new InvalidDataException("Not a Mapsforge map file (magic bytes mismatch).");

        var headerSize = new ByteReader(prefix, MagicBytes.Length).ReadInt();
        var buffer = new byte[headerSize];
        ReadExactly(handle, buffer, prefix.Length);
        var r = new ByteReader(buffer);

        var version = r.ReadInt();
        if (version is < 3 or > 5)
            throw new NotSupportedException($"Unsupported Mapsforge file version {version}.");
        var fileSize = r.ReadLong();
        var created = r.ReadLong();
        var minLat = r.ReadInt() / 1e6;
        var minLon = r.ReadInt() / 1e6;
        var maxLat = r.ReadInt() / 1e6;
        var maxLon = r.ReadInt() / 1e6;
        var tileSize = r.ReadShort();
        var projection = r.ReadString();
        var flags = r.ReadByte();
        var debug = (flags & 0x80) != 0;

        double? startLat = null, startLon = null;
        int? startZoom = null;
        string? language = null, comment = null, createdBy = null;
        if ((flags & 0x40) != 0)
        {
            startLat = r.ReadInt() / 1e6;
            startLon = r.ReadInt() / 1e6;
        }
        if ((flags & 0x20) != 0) startZoom = r.ReadByte();
        if ((flags & 0x10) != 0) language = r.ReadString();
        if ((flags & 0x08) != 0) comment = r.ReadString();
        if ((flags & 0x04) != 0) createdBy = r.ReadString();

        var poiTags = ReadTags(r);
        var wayTags = ReadTags(r);

        var intervalCount = r.ReadByte();
        var intervals = new List<ZoomInterval>(intervalCount);
        for (var i = 0; i < intervalCount; i++)
        {
            var baseZoom = r.ReadByte();
            var minZoom = r.ReadByte();
            var maxZoom = r.ReadByte();
            var start = r.ReadLong();
            var size = r.ReadLong();
            var n = 1 << baseZoom;
            intervals.Add(new ZoomInterval
            {
                BaseZoom = baseZoom,
                MinZoom = minZoom,
                MaxZoom = maxZoom,
                SubFileStart = start,
                SubFileSize = size,
                HasDebugInfo = debug,
                MinTileX = Math.Clamp((int)Math.Floor(WebMercator.LonToX(minLon) * n), 0, n - 1),
                MaxTileX = Math.Clamp((int)Math.Floor(WebMercator.LonToX(maxLon) * n), 0, n - 1),
                MinTileY = Math.Clamp((int)Math.Floor(WebMercator.LatToY(maxLat) * n), 0, n - 1),
                MaxTileY = Math.Clamp((int)Math.Floor(WebMercator.LatToY(minLat) * n), 0, n - 1),
            });
        }

        return new MapFileInfo
        {
            FileVersion = version,
            FileSize = fileSize,
            CreationDate = DateTimeOffset.FromUnixTimeMilliseconds(created),
            MinLat = minLat, MinLon = minLon, MaxLat = maxLat, MaxLon = maxLon,
            TileSize = tileSize,
            Projection = projection,
            HasDebugInfo = debug,
            StartLat = startLat, StartLon = startLon, StartZoom = startZoom,
            LanguagePreference = language,
            Comment = comment,
            CreatedBy = createdBy,
            ZoomIntervals = intervals,
            PoiTags = poiTags,
            WayTags = wayTags,
        };
    }

    private static Tag[] ReadTags(ByteReader r)
    {
        var count = (ushort)r.ReadShort();
        var tags = new Tag[count];
        for (var i = 0; i < count; i++)
        {
            var text = r.ReadString();
            var eq = text.IndexOf('=');
            tags[i] = eq < 0 ? new Tag(text, "") : new Tag(text[..eq], text[(eq + 1)..]);
        }
        return tags;
    }

    // ---- tile decoding ---------------------------------------------------------------------------------------

    private MapTileData DecodeTile(int intervalIndex, int tileX, int tileY)
    {
        var interval = Info.ZoomIntervals[intervalIndex];
        var tileNumber = (long)(tileY - interval.MinTileY) * interval.Columns + (tileX - interval.MinTileX);
        var indexStart = interval.SubFileStart + (interval.HasDebugInfo ? IndexDebugSignatureLength : 0);
        var totalTiles = (long)interval.Columns * interval.Rows;

        var entry = new byte[10];
        var entryCount = tileNumber + 1 < totalTiles ? 2 : 1;
        ReadExactly(_handle, entry.AsSpan(0, entryCount * 5), indexStart + tileNumber * 5);
        var begin = ReadIndexOffset(entry, 0);
        long end = entryCount == 2 ? ReadIndexOffset(entry, 5) : interval.SubFileSize;
        var length = (int)(end - begin);
        if (length <= 0)
            return MapTileData.Empty;

        var data = new byte[length];
        ReadExactly(_handle, data, interval.SubFileStart + begin);

        var n = 1 << interval.BaseZoom;
        var originLat = WebMercator.YToLat((double)tileY / n);
        var originLon = WebMercator.XToLon((double)tileX / n);
        return TileDecoder.Decode(data, interval, Info, originLat, originLon);
    }

    private static long ReadIndexOffset(byte[] buffer, int offset)
    {
        long value = 0;
        for (var i = 0; i < 5; i++)
            value = (value << 8) | buffer[offset + i];
        return value & 0x7FFFFFFFFFL; // the top bit flags a pure water tile
    }

    private static void ReadExactly(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = RandomAccess.Read(handle, buffer[read..], offset + read);
            if (n == 0)
                throw new EndOfStreamException("Unexpected end of map file.");
            read += n;
        }
    }
}
