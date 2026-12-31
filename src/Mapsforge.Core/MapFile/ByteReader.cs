using System.Buffers.Binary;
using System.Text;

namespace Mapsforge.Core.MapData;

/// <summary>Sequential big-endian reader with the variable byte encodings used by the Mapsforge binary format.</summary>
internal sealed class ByteReader
{
    private readonly byte[] _data;

    public ByteReader(byte[] data, int position = 0)
    {
        _data = data;
        Position = position;
    }

    public int Position { get; set; }
    public int Length => _data.Length;

    public byte ReadByte() => _data[Position++];

    public short ReadShort()
    {
        var value = BinaryPrimitives.ReadInt16BigEndian(_data.AsSpan(Position));
        Position += 2;
        return value;
    }

    public int ReadInt()
    {
        var value = BinaryPrimitives.ReadInt32BigEndian(_data.AsSpan(Position));
        Position += 4;
        return value;
    }

    public long ReadLong()
    {
        var value = BinaryPrimitives.ReadInt64BigEndian(_data.AsSpan(Position));
        Position += 8;
        return value;
    }

    public float ReadFloat() => BitConverter.Int32BitsToSingle(ReadInt());

    /// <summary>Variable-length unsigned integer (7 bits per byte, little endian, high bit = continuation).</summary>
    public int ReadVarU()
    {
        var value = 0;
        var shift = 0;
        byte b;
        while (((b = _data[Position++]) & 0x80) != 0)
        {
            value |= (b & 0x7F) << shift;
            shift += 7;
        }
        return value | (b << shift);
    }

    /// <summary>Variable-length signed integer: the last byte carries a sign bit (0x40) and 6 value bits.</summary>
    public int ReadVarS()
    {
        var value = 0;
        var shift = 0;
        byte b;
        while (((b = _data[Position++]) & 0x80) != 0)
        {
            value |= (b & 0x7F) << shift;
            shift += 7;
        }
        value |= (b & 0x3F) << shift;
        return (b & 0x40) != 0 ? -value : value;
    }

    public string ReadString()
    {
        var length = ReadVarU();
        var text = Encoding.UTF8.GetString(_data, Position, length);
        Position += length;
        return text;
    }

    public void Skip(int count) => Position += count;
}
