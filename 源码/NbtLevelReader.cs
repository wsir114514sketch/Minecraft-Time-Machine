using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace GtnhBackupManager;

/// <summary>
/// Read-only Minecraft GZip + Big-Endian NBT parser for level.dat inspection and validation.
/// </summary>
public static class NbtLevelReader
{
    private const byte TagEnd = 0;
    private const byte TagByte = 1;
    private const byte TagShort = 2;
    private const byte TagInt = 3;
    private const byte TagLong = 4;
    private const byte TagFloat = 5;
    private const byte TagDouble = 6;
    private const byte TagByteArray = 7;
    private const byte TagString = 8;
    private const byte TagList = 9;
    private const byte TagCompound = 10;
    private const byte TagIntArray = 11;
    private const byte TagLongArray = 12;

    public static bool IsValidLevelDat(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return false;
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return IsValidLevelDat(fs);
        }
        catch
        {
            return false;
        }
    }

    public static bool IsValidLevelDat(Stream stream)
    {
        try
        {
            return TryParseInternal(stream, out _);
        }
        catch
        {
            return false;
        }
    }

    public static LevelDatInfo? TryReadFromFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return TryReadFromStream(fs);
        }
        catch
        {
            return null;
        }
    }

    public static LevelDatInfo? TryReadFromStream(Stream stream)
    {
        try
        {
            return TryParseInternal(stream, out var info) ? info : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseInternal(Stream input, out LevelDatInfo? info)
    {
        info = null;
        var b1 = input.ReadByte();
        var b2 = input.ReadByte();
        if (b1 != 0x1F || b2 != 0x8B)
        {
            return false;
        }

        // Reconstruct stream starting with the two GZip magic bytes already read.
        using var prefix = new MemoryStream(new[] { (byte)b1, (byte)b2 });
        using var combined = new ConcatStream(prefix, input);
        using var gzip = new GZipStream(combined, CompressionMode.Decompress, leaveOpen: true);

        var rootTag = ReadByte(gzip);
        if (rootTag != TagCompound)
        {
            return false;
        }
        _ = ReadString(gzip);

        string? levelName = null;
        long? lastPlayedMs = null;
        long? timeTicks = null;
        int? gameType = null;
        bool? hardcore = null;
        string? mcVersion = null;
        var foundDataCompound = false;

        while (true)
        {
            var tagType = ReadByte(gzip);
            if (tagType == TagEnd) break;

            var name = ReadString(gzip);
            if (tagType == TagCompound && name == "Data")
            {
                foundDataCompound = true;
                while (true)
                {
                    var childType = ReadByte(gzip);
                    if (childType == TagEnd) break;
                    var childName = ReadString(gzip);

                    switch (childName)
                    {
                        case "LevelName" when childType == TagString:
                            levelName = ReadString(gzip);
                            break;
                        case "LastPlayed" when childType == TagLong:
                            lastPlayedMs = ReadInt64(gzip);
                            break;
                        case "Time" when childType == TagLong:
                            timeTicks = ReadInt64(gzip);
                            break;
                        case "GameType" when childType == TagInt:
                            gameType = ReadInt32(gzip);
                            break;
                        case "hardcore" when childType == TagByte:
                            hardcore = ReadByte(gzip) != 0;
                            break;
                        case "Version" when childType == TagCompound:
                            while (true)
                            {
                                var vType = ReadByte(gzip);
                                if (vType == TagEnd) break;
                                var vName = ReadString(gzip);
                                if (vName == "Name" && vType == TagString)
                                {
                                    mcVersion = ReadString(gzip);
                                }
                                else
                                {
                                    SkipPayload(gzip, vType);
                                }
                            }
                            break;
                        default:
                            SkipPayload(gzip, childType);
                            break;
                    }
                }
            }
            else
            {
                SkipPayload(gzip, tagType);
            }
        }

        if (!foundDataCompound)
        {
            return false;
        }

        DateTimeOffset? lastPlayedAt = null;
        if (lastPlayedMs is > 0 and < 4102444800000L)
        {
            lastPlayedAt = DateTimeOffset.FromUnixTimeMilliseconds(lastPlayedMs.Value).ToLocalTime();
        }

        int? inGameDays = timeTicks is >= 0 ? (int)(timeTicks.Value / 24000L) : null;
        var gameTypeLabel = gameType switch
        {
            0 => "生存",
            1 => "创造",
            2 => "冒险",
            3 => "旁观",
            _ => null
        };

        info = new LevelDatInfo(
            levelName,
            lastPlayedMs,
            lastPlayedAt,
            timeTicks,
            inGameDays,
            gameType,
            gameTypeLabel,
            hardcore,
            mcVersion
        );
        return true;
    }

    private static void SkipPayload(Stream s, byte tagType)
    {
        switch (tagType)
        {
            case TagEnd:
                return;
            case TagByte:
                SkipBytes(s, 1);
                return;
            case TagShort:
                SkipBytes(s, 2);
                return;
            case TagInt:
            case TagFloat:
                SkipBytes(s, 4);
                return;
            case TagLong:
            case TagDouble:
                SkipBytes(s, 8);
                return;
            case TagByteArray:
            {
                var len = ReadInt32(s);
                if (len < 0) throw new InvalidDataException("Negative TAG_Byte_Array length");
                SkipBytes(s, len);
                return;
            }
            case TagString:
            {
                var len = ReadUInt16(s);
                SkipBytes(s, len);
                return;
            }
            case TagList:
            {
                var elemType = ReadByte(s);
                var count = ReadInt32(s);
                if (count < 0) throw new InvalidDataException("Negative TAG_List count");
                for (var i = 0; i < count; i++)
                {
                    SkipPayload(s, elemType);
                }
                return;
            }
            case TagCompound:
            {
                while (true)
                {
                    var childType = ReadByte(s);
                    if (childType == TagEnd) return;
                    _ = ReadString(s);
                    SkipPayload(s, childType);
                }
            }
            case TagIntArray:
            {
                var len = ReadInt32(s);
                if (len < 0) throw new InvalidDataException("Negative TAG_Int_Array length");
                SkipBytes(s, (long)len * 4);
                return;
            }
            case TagLongArray:
            {
                var len = ReadInt32(s);
                if (len < 0) throw new InvalidDataException("Negative TAG_Long_Array length");
                SkipBytes(s, (long)len * 8);
                return;
            }
            default:
                throw new InvalidDataException($"Unknown NBT tag type: {tagType}");
        }
    }

    private static byte ReadByte(Stream s)
    {
        var b = s.ReadByte();
        if (b < 0) throw new EndOfStreamException();
        return (byte)b;
    }

    private static void ReadExact(Stream s, Span<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = s.Read(buffer[offset..]);
            if (n <= 0) throw new EndOfStreamException();
            offset += n;
        }
    }

    private static void SkipBytes(Stream s, long count)
    {
        if (count == 0) return;
        Span<byte> scratch = stackalloc byte[4096];
        var remaining = count;
        while (remaining > 0)
        {
            var chunk = (int)Math.Min(remaining, scratch.Length);
            ReadExact(s, scratch[..chunk]);
            remaining -= chunk;
        }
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

    private static string ReadString(Stream s)
    {
        var len = ReadUInt16(s);
        if (len == 0) return string.Empty;
        var buf = len <= 512 ? stackalloc byte[len] : new byte[len];
        ReadExact(s, buf);
        return Encoding.UTF8.GetString(buf);
    }

    private sealed class ConcatStream : Stream
    {
        private readonly Stream _first;
        private readonly Stream _second;
        private bool _firstDone;

        public ConcatStream(Stream first, Stream second)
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
