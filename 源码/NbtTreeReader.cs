using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace GtnhBackupManager;

public abstract class NbtTag
{
    public abstract byte TagType { get; }
}

public sealed class NbtByte : NbtTag
{
    public override byte TagType => 1;
    public sbyte Value { get; }
    public NbtByte(sbyte value) => Value = value;
}

public sealed class NbtShort : NbtTag
{
    public override byte TagType => 2;
    public short Value { get; }
    public NbtShort(short value) => Value = value;
}

public sealed class NbtInt : NbtTag
{
    public override byte TagType => 3;
    public int Value { get; }
    public NbtInt(int value) => Value = value;
}

public sealed class NbtLong : NbtTag
{
    public override byte TagType => 4;
    public long Value { get; }
    public NbtLong(long value) => Value = value;
}

public sealed class NbtFloat : NbtTag
{
    public override byte TagType => 5;
    public float Value { get; }
    public NbtFloat(float value) => Value = value;
}

public sealed class NbtDouble : NbtTag
{
    public override byte TagType => 6;
    public double Value { get; }
    public NbtDouble(double value) => Value = value;
}

public sealed class NbtByteArray : NbtTag
{
    public override byte TagType => 7;
    public byte[] Value { get; }
    public NbtByteArray(byte[] value) => Value = value;
}

public sealed class NbtString : NbtTag
{
    public override byte TagType => 8;
    public string Value { get; }
    public NbtString(string value) => Value = value;
}

public sealed class NbtList : NbtTag
{
    public override byte TagType => 9;
    public byte ElementType { get; }
    public List<NbtTag> Items { get; }
    public NbtList(byte elementType, List<NbtTag> items)
    {
        ElementType = elementType;
        Items = items;
    }
}

public sealed class NbtCompound : NbtTag
{
    public override byte TagType => 10;
    public Dictionary<string, NbtTag> Entries { get; } = new(StringComparer.Ordinal);

    public NbtTag? Get(string key) => Entries.TryGetValue(key, out var tag) ? tag : null;
    public NbtCompound? GetCompound(string key) => Get(key) as NbtCompound;
    public NbtList? GetList(string key) => Get(key) as NbtList;
    public string? GetString(string key) => (Get(key) as NbtString)?.Value;

    public long? GetLong(string key) => Get(key) switch
    {
        NbtLong l => l.Value,
        NbtInt i => i.Value,
        NbtShort s => s.Value,
        NbtByte b => b.Value,
        _ => null
    };

    public int? GetInt(string key) => Get(key) switch
    {
        NbtInt i => i.Value,
        NbtShort s => s.Value,
        NbtByte b => b.Value,
        NbtLong l when l.Value is >= int.MinValue and <= int.MaxValue => (int)l.Value,
        _ => null
    };

    public double? GetDouble(string key) => Get(key) switch
    {
        NbtDouble d => d.Value,
        NbtFloat f => f.Value,
        NbtInt i => i.Value,
        NbtShort s => s.Value,
        NbtByte b => b.Value,
        NbtLong l => l.Value,
        _ => null
    };

    public float? GetFloat(string key) => Get(key) switch
    {
        NbtFloat f => f.Value,
        NbtDouble d => (float)d.Value,
        NbtShort s => s.Value,
        NbtInt i => i.Value,
        NbtByte b => b.Value,
        _ => null
    };
}

public sealed class NbtIntArray : NbtTag
{
    public override byte TagType => 11;
    public int[] Value { get; }
    public NbtIntArray(int[] value) => Value = value;
}

public sealed class NbtLongArray : NbtTag
{
    public override byte TagType => 12;
    public long[] Value { get; }
    public NbtLongArray(long[] value) => Value = value;
}

/// <summary>
/// Safe read-only Big-Endian NBT DOM parser supporting both GZip-compressed and raw NBT files
/// across Minecraft Java 1.2.2 – 1.21+.
/// </summary>
public static class NbtTreeReader
{
    private const int MaxDepth = 64;
    private const int MaxDecompressedBytes = 32 * 1024 * 1024;
    private const int MaxCollectionElements = 200_000;

    public static NbtCompound? TryReadFromFile(string path, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(path))
            {
                error = "文件不存在";
                return null;
            }
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return TryReadFromStream(fs, out error);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    public static NbtCompound? TryReadFromStream(Stream stream, out string? error)
    {
        error = null;
        try
        {
            using var rawMem = new MemoryStream();
            var b1 = stream.ReadByte();
            var b2 = stream.ReadByte();
            if (b1 < 0 || b2 < 0)
            {
                error = "NBT 文件为空或被截断";
                return null;
            }

            using var prefix = new MemoryStream(new[] { (byte)b1, (byte)b2 });
            using var combined = new PrefixConcatStream(prefix, stream);

            if (b1 == 0x1F && b2 == 0x8B)
            {
                using var gz = new GZipStream(combined, CompressionMode.Decompress, leaveOpen: true);
                CopyBounded(gz, rawMem, MaxDecompressedBytes);
            }
            else
            {
                CopyBounded(combined, rawMem, MaxDecompressedBytes);
            }

            rawMem.Position = 0;
            var rootType = ReadByte(rawMem);
            if (rootType != 10)
            {
                error = $"根节点不是 TAG_Compound (type={rootType})";
                return null;
            }
            _ = ReadString(rawMem);
            return ReadCompoundPayload(rawMem, 0);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static void CopyBounded(Stream src, MemoryStream dst, int maxBytes)
    {
        var buf = new byte[16384];
        int total = 0;
        int read;
        while ((read = src.Read(buf, 0, buf.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"NBT 解压体积超出安全上限 ({maxBytes / (1024 * 1024)} MB)");
            }
            dst.Write(buf, 0, read);
        }
    }

    private static NbtTag ReadPayload(Stream s, byte tagType, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidDataException("NBT 嵌套深度超出安全限制");
        }

        return tagType switch
        {
            1 => new NbtByte((sbyte)ReadByte(s)),
            2 => new NbtShort(ReadInt16(s)),
            3 => new NbtInt(ReadInt32(s)),
            4 => new NbtLong(ReadInt64(s)),
            5 => new NbtFloat(ReadFloat(s)),
            6 => new NbtDouble(ReadDouble(s)),
            7 => ReadByteArray(s),
            8 => new NbtString(ReadString(s)),
            9 => ReadListPayload(s, depth + 1),
            10 => ReadCompoundPayload(s, depth + 1),
            11 => ReadIntArray(s),
            12 => ReadLongArray(s),
            _ => throw new InvalidDataException($"未知 NBT 标签类型: {tagType}")
        };
    }

    private static NbtCompound ReadCompoundPayload(Stream s, int depth)
    {
        if (depth > MaxDepth) throw new InvalidDataException("NBT 嵌套深度超出安全限制");
        var compound = new NbtCompound();
        while (true)
        {
            var t = ReadByte(s);
            if (t == 0) break;
            var name = ReadString(s);
            compound.Entries[name] = ReadPayload(s, t, depth);
        }
        return compound;
    }

    private static NbtList ReadListPayload(Stream s, int depth)
    {
        var elemType = ReadByte(s);
        var count = ReadInt32(s);
        if (count < 0 || count > MaxCollectionElements)
        {
            throw new InvalidDataException($"TAG_List 长度非法: {count}");
        }
        var items = new List<NbtTag>(Math.Min(count, 1024));
        for (var i = 0; i < count; i++)
        {
            if (elemType == 0) break;
            items.Add(ReadPayload(s, elemType, depth));
        }
        return new NbtList(elemType, items);
    }

    private static NbtByteArray ReadByteArray(Stream s)
    {
        var len = ReadInt32(s);
        if (len < 0 || len > MaxDecompressedBytes) throw new InvalidDataException($"TAG_Byte_Array 长度非法: {len}");
        var data = new byte[len];
        ReadExact(s, data);
        return new NbtByteArray(data);
    }

    private static NbtIntArray ReadIntArray(Stream s)
    {
        var len = ReadInt32(s);
        if (len < 0 || len > MaxCollectionElements) throw new InvalidDataException($"TAG_Int_Array 长度非法: {len}");
        var arr = new int[len];
        for (var i = 0; i < len; i++) arr[i] = ReadInt32(s);
        return new NbtIntArray(arr);
    }

    private static NbtLongArray ReadLongArray(Stream s)
    {
        var len = ReadInt32(s);
        if (len < 0 || len > MaxCollectionElements) throw new InvalidDataException($"TAG_Long_Array 长度非法: {len}");
        var arr = new long[len];
        for (var i = 0; i < len; i++) arr[i] = ReadInt64(s);
        return new NbtLongArray(arr);
    }

    private static byte ReadByte(Stream s)
    {
        var b = s.ReadByte();
        if (b < 0) throw new EndOfStreamException("NBT 数据意外截断");
        return (byte)b;
    }

    private static void ReadExact(Stream s, Span<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = s.Read(buffer[offset..]);
            if (n <= 0) throw new EndOfStreamException("NBT 数据意外截断");
            offset += n;
        }
    }

    private static short ReadInt16(Stream s)
    {
        Span<byte> buf = stackalloc byte[2];
        ReadExact(s, buf);
        return BinaryPrimitives.ReadInt16BigEndian(buf);
    }

    private static ushort ReadUInt16(Stream s)
    {
        Span<byte> buf = stackalloc byte[2];
        ReadExact(s, buf);
        return BinaryPrimitives.ReadUInt16BigEndian(buf);
    }

    private static int ReadInt32(Stream s)
    {
        Span<byte> buf = stackalloc byte[4];
        ReadExact(s, buf);
        return BinaryPrimitives.ReadInt32BigEndian(buf);
    }

    private static long ReadInt64(Stream s)
    {
        Span<byte> buf = stackalloc byte[8];
        ReadExact(s, buf);
        return BinaryPrimitives.ReadInt64BigEndian(buf);
    }

    private static float ReadFloat(Stream s)
    {
        Span<byte> buf = stackalloc byte[4];
        ReadExact(s, buf);
        return BinaryPrimitives.ReadSingleBigEndian(buf);
    }

    private static double ReadDouble(Stream s)
    {
        Span<byte> buf = stackalloc byte[8];
        ReadExact(s, buf);
        return BinaryPrimitives.ReadDoubleBigEndian(buf);
    }

    private static string ReadString(Stream s)
    {
        var len = ReadUInt16(s);
        if (len == 0) return string.Empty;
        var buf = len <= 512 ? stackalloc byte[len] : new byte[len];
        ReadExact(s, buf);
        return Encoding.UTF8.GetString(buf);
    }

    private sealed class PrefixConcatStream : Stream
    {
        private readonly Stream _first;
        private readonly Stream _second;
        private bool _firstDone;

        public PrefixConcatStream(Stream first, Stream second)
        {
            _first = first;
            _second = second;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!_firstDone)
            {
                var n = _first.Read(buffer, offset, count);
                if (n > 0) return n;
                _firstDone = true;
            }
            return _second.Read(buffer, offset, count);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
