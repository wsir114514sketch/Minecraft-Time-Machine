using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using GtnhBackupManager;

namespace McTimeMachine.Tests;

internal static class TestAssert
{
    public static void True(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException($"Assertion failed: {message}");
    }

    public static void False(bool condition, string message)
    {
        if (condition) throw new InvalidOperationException($"Assertion failed (expected false): {message}");
    }

    public static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"Assertion failed: {message}. Expected='{expected}', Actual='{actual}'");
        }
    }

    public static void Contains(string haystack, string needle, string message)
    {
        if (!haystack.Contains(needle, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Assertion failed: {message}. '{needle}' not found in '{haystack}'");
        }
    }

    public static void Throws<TEx>(Action action, string message) where TEx : Exception
    {
        try
        {
            action();
        }
        catch (TEx)
        {
            return;
        }
        throw new InvalidOperationException($"Assertion failed: {message}. Expected exception {typeof(TEx).Name}");
    }
}

internal static class TestHelpers
{
    public static string CreateTempDir(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    public static void SafeDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    public static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(src, file);
            var target = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    public static byte[] BuildLevelDatBytes(
        string levelName = "TestWorld",
        long timeTicks = 48000,
        long dayTimeTicks = 12000,
        int gameType = 0,
        bool hardcore = false,
        string? mcVersion = "1.20.4",
        long seed = 123456789L,
        long? lastPlayedMs = null,
        bool includeVersionCompound = true,
        bool includeDayTime = true)
    {
        using var raw = new MemoryStream();
        WriteTagHeader(raw, 10, ""); // Root compound
        WriteTagHeader(raw, 10, "Data");

        WriteStringTag(raw, "LevelName", levelName);
        WriteLongTag(raw, "LastPlayed", lastPlayedMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        WriteLongTag(raw, "Time", timeTicks);
        if (includeDayTime) WriteLongTag(raw, "DayTime", dayTimeTicks);
        WriteIntTag(raw, "GameType", gameType);
        WriteByteTag(raw, "hardcore", hardcore ? (byte)1 : (byte)0);
        WriteLongTag(raw, "RandomSeed", seed);
        WriteIntTag(raw, "version", 19133);

        if (includeVersionCompound && mcVersion != null)
        {
            WriteTagHeader(raw, 10, "Version");
            WriteStringTag(raw, "Name", mcVersion);
            WriteIntTag(raw, "Id", 3700);
            raw.WriteByte(0); // End Version
        }

        raw.WriteByte(0); // End Data
        raw.WriteByte(0); // End Root

        using var gzOut = new MemoryStream();
        using (var gz = new GZipStream(gzOut, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(gz);
        }
        return gzOut.ToArray();
    }

    public static string CreateSyntheticWorld(
        string mcRoot,
        string worldName,
        string? mcVersion = "1.20.4",
        int extraRegionBytes = 4096)
    {
        var worldDir = Path.Combine(mcRoot, "saves", worldName);
        Directory.CreateDirectory(worldDir);
        Directory.CreateDirectory(Path.Combine(worldDir, "region"));
        Directory.CreateDirectory(Path.Combine(worldDir, "data"));

        File.WriteAllBytes(Path.Combine(worldDir, "level.dat"), BuildLevelDatBytes(levelName: worldName, mcVersion: mcVersion));

        var regionData = new byte[extraRegionBytes];
        new Random(42).NextBytes(regionData);
        File.WriteAllBytes(Path.Combine(worldDir, "region", "r.0.0.mca"), regionData);
        File.WriteAllText(Path.Combine(worldDir, "data", "custom.txt"), $"world={worldName};v=1");
        return worldDir;
    }

    public static void WaitForJob(BackupService service, string jobId, int timeoutSeconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            var job = service.GetJob(jobId);
            if (job != null && (job.Status == "completed" || job.Status == "failed"))
            {
                if (job.Status == "failed")
                {
                    throw new InvalidOperationException($"Job {jobId} failed: {job.Error}\n{string.Join("\n", job.Logs)}");
                }
                return;
            }
            Thread.Sleep(50);
        }
        throw new TimeoutException($"Job {jobId} timed out");
    }

    public static void WriteTagHeader(Stream s, byte tagType, string name)
    {
        s.WriteByte(tagType);
        WriteNbtString(s, name);
    }

    public static void WriteNbtString(Stream s, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> len = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(len, (ushort)bytes.Length);
        s.Write(len);
        s.Write(bytes);
    }

    public static void WriteStringTag(Stream s, string name, string value)
    {
        WriteTagHeader(s, 8, name);
        WriteNbtString(s, value);
    }

    public static void WriteByteTag(Stream s, string name, byte value)
    {
        WriteTagHeader(s, 1, name);
        s.WriteByte(value);
    }

    public static void WriteShortTag(Stream s, string name, short value)
    {
        WriteTagHeader(s, 2, name);
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteInt16BigEndian(buf, value);
        s.Write(buf);
    }

    public static void WriteIntTag(Stream s, string name, int value)
    {
        WriteTagHeader(s, 3, name);
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        s.Write(buf);
    }

    public static void WriteLongTag(Stream s, string name, long value)
    {
        WriteTagHeader(s, 4, name);
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        s.Write(buf);
    }

    public static void WriteFloatTag(Stream s, string name, float value)
    {
        WriteTagHeader(s, 5, name);
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteSingleBigEndian(buf, value);
        s.Write(buf);
    }

    public static void WriteDoubleTag(Stream s, string name, double value)
    {
        WriteTagHeader(s, 6, name);
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(buf, value);
        s.Write(buf);
    }
}
