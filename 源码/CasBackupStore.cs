using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GtnhBackupManager;

public sealed record CasFileEntry(
    string Path,
    string Sha256,
    uint Crc32,
    long RawSize,
    long StoredSize,
    long LastWriteUtcTicks
);

public sealed record CasSnapshotManifest(
    int Version,
    string SnapshotId,
    string WorldName,
    string Kind,
    string? Note,
    DateTimeOffset CreatedAt,
    bool IsBase,
    string? ParentSnapshotId,
    string Layout,
    long TotalRawBytes,
    long DeltaStoredBytes,
    int AddedFiles,
    int ModifiedFiles,
    int DeletedFiles,
    int ReusedFiles,
    string ContentFingerprint,
    string? ConsistencyWarning,
    LevelDatInfo? LevelInfo,
    BackupModules Modules,
    List<string> IncludedPaths,
    List<CasFileEntry> Files
);

public sealed record CasStoreMeta(
    int Version,
    string Compression,
    DateTimeOffset CreatedAt
);

internal sealed record CasFastHashRecord(
    long Length,
    long LastWriteUtcTicks,
    string Sha256,
    uint Crc32
);

public sealed record CasDeleteResult(
    bool Ok,
    int DeletedBlobs,
    long FreedBytes,
    int ProtectedSharedBlobs,
    string? Warning
);

/// <summary>
/// Content-Addressable Storage (CAS) incremental backup engine.
/// Stores immutable GZip-compressed SHA-256 content blobs under .mc-timemachine/objects/
/// and independent point-in-time JSON manifests under .mc-timemachine/snapshots/.
/// </summary>
public sealed class CasBackupStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions CompactJsonOpts = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    // Valid RFC 1952 empty GZip stream (header + empty deflate block + CRC32=0 + ISIZE=0)
    private static readonly byte[] EmptyGzipBytes =
    {
        0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0A,
        0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    };

    private readonly string _primaryBackupDir;
    private readonly string _storeRoot;
    private readonly string _objectsDir;
    private readonly string _snapshotsDir;
    private readonly string _metaPath;
    private readonly string _fastHashCachePath;

    public CasBackupStore(string primaryBackupDir)
    {
        _primaryBackupDir = Path.GetFullPath(primaryBackupDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _storeRoot = Path.Combine(_primaryBackupDir, ".mc-timemachine");
        _objectsDir = Path.Combine(_storeRoot, "objects");
        _snapshotsDir = Path.Combine(_storeRoot, "snapshots");
        _metaPath = Path.Combine(_storeRoot, "store-meta.json");
        _fastHashCachePath = Path.Combine(_storeRoot, "fast-hash-cache.json");
    }

    public string StoreRoot => _storeRoot;
    public string ObjectsDir => _objectsDir;
    public string SnapshotsDir => _snapshotsDir;

    public void EnsureInitialized()
    {
        Directory.CreateDirectory(_storeRoot);
        Directory.CreateDirectory(_objectsDir);
        Directory.CreateDirectory(_snapshotsDir);
        if (!File.Exists(_metaPath))
        {
            var meta = new CasStoreMeta(1, "gzip", DateTimeOffset.Now);
            WriteFileAtomic(_metaPath, JsonSerializer.Serialize(meta, JsonOpts));
        }
    }

    public string GetBlobPath(string sha256)
    {
        var clean = sha256.Trim().ToLowerInvariant();
        if (clean.Length < 4) throw new ArgumentException("Invalid SHA-256 hash", nameof(sha256));
        return Path.Combine(_objectsDir, clean[..2], clean + ".gz");
    }

    public string GetManifestPath(string snapshotId)
    {
        var safeId = Path.GetFileName(snapshotId);
        return Path.Combine(_snapshotsDir, safeId + ".json");
    }

    public string GetRelativeManifestPath(string gtnhRoot, string snapshotId)
    {
        return Path.GetRelativePath(gtnhRoot, GetManifestPath(snapshotId));
    }

    public void CleanupStaleTemps()
    {
        if (!Directory.Exists(_storeRoot)) return;
        foreach (var dir in new[] { _storeRoot, _snapshotsDir, _objectsDir })
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir, ".tmp_*", SearchOption.AllDirectories))
                {
                    TryDeleteFile(file);
                }
            }
            catch { }
        }
    }

    public CasSnapshotManifest CreateSnapshot(
        string worldName,
        string? note,
        string kind,
        List<(string FullPath, string ArchiveRelPath, long Length)> items,
        long totalBytes,
        BackupModules modules,
        string? consistencyWarning,
        Action<int, string>? onProgress,
        Action<string>? onLog)
    {
        EnsureInitialized();

        var now = DateTimeOffset.Now;
        var prev = ListSnapshots()
            .Where(s => s.WorldName.Equals(worldName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(s => s.CreatedAt)
            .FirstOrDefault();

        var isBase = prev == null;
        var prevByPath = prev != null
            ? prev.Files.ToDictionary(f => f.Path, f => f, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, CasFileEntry>(StringComparer.OrdinalIgnoreCase);

        var fastCache = LoadFastHashCache();
        var updatedCache = new Dictionary<string, CasFastHashRecord>(fastCache, StringComparer.OrdinalIgnoreCase);

        var fileEntries = new List<CasFileEntry>(items.Count);
        var fpEntries = new List<(string NormPath, long Length, uint Crc32)>(items.Count);
        var topPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        long processedBytes = 0;
        long deltaStoredBytes = 0;
        int addedCount = 0;
        int modifiedCount = 0;
        int reusedCount = 0;
        LevelDatInfo? levelInfo = null;
        var levelRelPath = $"saves/{worldName}/level.dat";

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var normPath = item.ArchiveRelPath.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(normPath)) continue;

            var parts = normPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2) topPaths.Add($"{parts[0]}/{parts[1]}");
            else if (parts.Length == 1) topPaths.Add(parts[0]);

            var fi = new FileInfo(item.FullPath);
            var mtimeTicks = fi.LastWriteTimeUtc.Ticks;
            var rawLength = fi.Length;

            string sha256;
            uint crc32;
            long storedSize;

            if (fastCache.TryGetValue(item.FullPath, out var cached) &&
                cached.Length == rawLength &&
                cached.LastWriteUtcTicks == mtimeTicks &&
                IsHealthyBlobPresent(cached.Sha256, out var existingStoredSize))
            {
                sha256 = cached.Sha256;
                crc32 = cached.Crc32;
                storedSize = existingStoredSize;
            }
            else
            {
                (sha256, crc32, var actualLen, storedSize, var wroteNew) = StoreFileBlobWithRetry(item.FullPath);
                rawLength = actualLen;
                updatedCache[item.FullPath] = new CasFastHashRecord(rawLength, mtimeTicks, sha256, crc32);
                if (wroteNew)
                {
                    deltaStoredBytes += storedSize;
                }
            }

            if (prev != null)
            {
                if (!prevByPath.TryGetValue(normPath, out var prevEntry))
                {
                    addedCount++;
                }
                else if (!string.Equals(prevEntry.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
                {
                    modifiedCount++;
                }
                else
                {
                    reusedCount++;
                }
            }
            else
            {
                addedCount++;
            }

            if (normPath.Equals(levelRelPath, StringComparison.OrdinalIgnoreCase))
            {
                var blobPath = GetBlobPath(sha256);
                using var bfs = new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var bgz = new GZipStream(bfs, CompressionMode.Decompress);
                levelInfo = NbtLevelReader.TryReadFromStream(bgz);
                if (levelInfo == null)
                {
                    throw new InvalidOperationException("CAS 写入校验失败：level.dat 无法解析为有效 NBT");
                }
            }

            fileEntries.Add(new CasFileEntry(normPath, sha256, crc32, rawLength, storedSize, mtimeTicks));
            if (!ShouldIgnoreForFingerprint(normPath))
            {
                fpEntries.Add((normPath, rawLength, crc32));
            }

            processedBytes += rawLength;
            if (i % 40 == 0 || i == items.Count - 1)
            {
                var pct = 10 + (int)(Math.Min(1.0, totalBytes > 0 ? (double)processedBytes / totalBytes : 1.0) * 76);
                onProgress?.Invoke(pct, $"正在进行 CAS 增量去重写入 ({i + 1}/{items.Count})...");
            }
        }

        if (levelInfo == null)
        {
            throw new InvalidOperationException($"CAS 校验失败：缺少 {levelRelPath}");
        }

        var currentPathSet = new HashSet<string>(fileEntries.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
        var deletedCount = prev == null
            ? 0
            : prev.Files.Count(f => !currentPathSet.Contains(f.Path));

        var contentFp = HashCanonicalEntries(fpEntries) ?? string.Empty;
        var snapshotId = $"{now:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        var manifest = new CasSnapshotManifest(
            Version: 1,
            SnapshotId: snapshotId,
            WorldName: worldName,
            Kind: kind,
            Note: string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedAt: now,
            IsBase: isBase,
            ParentSnapshotId: prev?.SnapshotId,
            Layout: "full",
            TotalRawBytes: fileEntries.Sum(f => f.RawSize),
            DeltaStoredBytes: deltaStoredBytes,
            AddedFiles: addedCount,
            ModifiedFiles: modifiedCount,
            DeletedFiles: deletedCount,
            ReusedFiles: reusedCount,
            ContentFingerprint: contentFp,
            ConsistencyWarning: consistencyWarning,
            LevelInfo: levelInfo,
            Modules: modules,
            IncludedPaths: topPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Take(16).ToList(),
            Files: fileEntries.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList()
        );

        var manifestPath = GetManifestPath(snapshotId);
        WriteFileAtomic(manifestPath, JsonSerializer.Serialize(manifest, JsonOpts));
        SaveFastHashCache(updatedCache);

        onLog?.Invoke(isBase
            ? $"CAS 完整基线快照写入完成：{snapshotId}（共 {fileEntries.Count} 个文件，物理占用 {FormatBytes(deltaStoredBytes)}）"
            : $"CAS 增量快照写入完成：{snapshotId}（新增 {addedCount} / 修改 {modifiedCount} / 删除 {deletedCount} / 复用 {reusedCount}，新增物理写入 {FormatBytes(deltaStoredBytes)}）");

        return manifest;
    }

    public List<CasSnapshotManifest> ListSnapshots()
    {
        var list = new List<CasSnapshotManifest>();
        if (!Directory.Exists(_snapshotsDir)) return list;

        foreach (var file in Directory.EnumerateFiles(_snapshotsDir, "*.json"))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var json = File.ReadAllText(file, Encoding.UTF8);
                var manifest = JsonSerializer.Deserialize<CasSnapshotManifest>(json, JsonOpts);
                if (manifest != null && !string.IsNullOrWhiteSpace(manifest.SnapshotId))
                {
                    list.Add(manifest);
                }
            }
            catch { }
        }

        return list.OrderByDescending(m => m.CreatedAt).ToList();
    }

    public CasSnapshotManifest? LoadManifest(string snapshotId)
    {
        var path = GetManifestPath(snapshotId);
        if (!File.Exists(path)) return null;
        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<CasSnapshotManifest>(json, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public Stream? OpenEntryStream(string snapshotId, string normalizedRelPath)
    {
        var manifest = LoadManifest(snapshotId);
        if (manifest == null) return null;
        var norm = normalizedRelPath.Replace('\\', '/').TrimStart('/');
        var entry = manifest.Files.FirstOrDefault(f => f.Path.Equals(norm, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return null;

        var blobPath = GetBlobPath(entry.Sha256);
        if (!File.Exists(blobPath)) return null;

        var fs = new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return new GZipStream(fs, CompressionMode.Decompress, leaveOpen: false);
    }

    public void ExtractSnapshotToStage(string snapshotId, string stageDir, Action<int>? onPercent)
    {
        var manifest = LoadManifest(snapshotId)
            ?? throw new InvalidOperationException($"未找到增量快照清单：{snapshotId}");

        var stageRootFull = Path.GetFullPath(stageDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var verifyPrecheck = VerifySnapshot(snapshotId, deepHashCheck: false);
        if (!verifyPrecheck.IsHealthy)
        {
            var first = verifyPrecheck.CorruptedItems.FirstOrDefault();
            var detail = first != null ? $"{first.RelPath} ({first.Reason})" : "存在缺失或损坏的数据块";
            throw new InvalidOperationException($"增量快照依赖校验失败，已中止提取：{detail}");
        }

        var total = Math.Max(1, manifest.Files.Count);
        for (var i = 0; i < manifest.Files.Count; i++)
        {
            var entry = manifest.Files[i];
            var norm = entry.Path.Replace('\\', '/').TrimStart('/');
            if (Path.IsPathRooted(norm) || norm.Contains(':') ||
                norm.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s => s == ".."))
            {
                throw new InvalidOperationException($"增量清单包含非法路径：{entry.Path}");
            }

            var dest = Path.GetFullPath(Path.Combine(stageDir, norm.Replace('/', Path.DirectorySeparatorChar)));
            if (!dest.StartsWith(stageRootFull, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"增量清单路径越界：{entry.Path}");
            }

            var blobPath = GetBlobPath(entry.Sha256);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long written = 0;
            using (var srcFs = new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var gz = new GZipStream(srcFs, CompressionMode.Decompress))
            using (var dst = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[65536];
                int read;
                while ((read = gz.Read(buf, 0, buf.Length)) > 0)
                {
                    sha.AppendData(buf, 0, read);
                    dst.Write(buf, 0, read);
                    written += read;
                }
            }

            var actualHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (written != entry.RawSize || !string.Equals(actualHash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"增量数据块哈希校验失败：{entry.Path}（预期 {entry.Sha256[..12]}，实际 {actualHash[..12]}）");
            }

            if (i % 50 == 0 || i == manifest.Files.Count - 1)
            {
                onPercent?.Invoke(8 + (int)((double)(i + 1) / total * 30));
            }
        }
    }

    public CasDeleteResult DeleteSnapshotWithGc(string snapshotId)
    {
        var manifestPath = GetManifestPath(snapshotId);
        if (!File.Exists(manifestPath))
        {
            return new CasDeleteResult(false, 0, 0, 0, $"增量快照不存在：{snapshotId}");
        }

        File.Delete(manifestPath);
        return RunGarbageCollection();
    }

    public CasDeleteResult RunGarbageCollection()
    {
        if (!Directory.Exists(_snapshotsDir) || !Directory.Exists(_objectsDir))
        {
            return new CasDeleteResult(true, 0, 0, 0, null);
        }

        var referencedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(_snapshotsDir, "*.json"))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var json = File.ReadAllText(file, Encoding.UTF8);
                var manifest = JsonSerializer.Deserialize<CasSnapshotManifest>(json, JsonOpts);
                if (manifest == null || manifest.Files == null)
                {
                    return new CasDeleteResult(true, 0, 0, referencedHashes.Count, $"存在无法解析的快照清单 {name}，为防止误删仍被引用的数据，已跳过对象回收");
                }
                foreach (var entry in manifest.Files)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Sha256))
                    {
                        referencedHashes.Add(entry.Sha256);
                    }
                }
            }
            catch (Exception ex)
            {
                return new CasDeleteResult(true, 0, 0, referencedHashes.Count, $"读取快照清单 {name} 失败 ({ex.Message})，为防止误删已中止对象回收");
            }
        }

        int deletedBlobs = 0;
        long freedBytes = 0;
        int protectedBlobs = 0;

        foreach (var blobFile in Directory.EnumerateFiles(_objectsDir, "*", SearchOption.AllDirectories))
        {
            var fileName = Path.GetFileName(blobFile);
            if (fileName.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(blobFile);
                continue;
            }
            if (!fileName.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) continue;

            var hash = Path.GetFileNameWithoutExtension(fileName);
            if (referencedHashes.Contains(hash))
            {
                protectedBlobs++;
                continue;
            }

            try
            {
                var len = new FileInfo(blobFile).Length;
                File.Delete(blobFile);
                deletedBlobs++;
                freedBytes += len;
            }
            catch { }
        }

        return new CasDeleteResult(true, deletedBlobs, freedBytes, protectedBlobs, null);
    }

    public CasVerifyResult VerifySnapshot(string snapshotId, bool deepHashCheck)
    {
        var manifest = LoadManifest(snapshotId);
        if (manifest == null)
        {
            return new CasVerifyResult(
                false,
                0,
                0,
                1,
                new List<CasCorruptedItem> { new CasCorruptedItem(snapshotId, "manifest.json", "", 0, "快照清单缺失或 JSON 已损坏") },
                new List<string> { $"无法读取快照清单 {snapshotId}" }
            );
        }

        return VerifyManifestsInternal(new[] { manifest }, deepHashCheck);
    }

    public CasVerifyResult VerifyAllSnapshots(bool deepHashCheck)
    {
        var manifests = new List<CasSnapshotManifest>();
        var warnings = new List<string>();
        var corrupted = new List<CasCorruptedItem>();

        if (Directory.Exists(_snapshotsDir))
        {
            foreach (var file in Directory.EnumerateFiles(_snapshotsDir, "*.json"))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var manifest = JsonSerializer.Deserialize<CasSnapshotManifest>(File.ReadAllText(file, Encoding.UTF8), JsonOpts);
                    if (manifest == null)
                    {
                        corrupted.Add(new CasCorruptedItem(Path.GetFileNameWithoutExtension(name), name, "", 0, "清单为空或损坏"));
                        warnings.Add($"清单损坏：{name}");
                    }
                    else
                    {
                        manifests.Add(manifest);
                    }
                }
                catch (Exception ex)
                {
                    corrupted.Add(new CasCorruptedItem(Path.GetFileNameWithoutExtension(name), name, "", 0, $"清单解析失败：{ex.Message}"));
                    warnings.Add($"清单解析失败：{name}");
                }
            }
        }

        var inner = VerifyManifestsInternal(manifests, deepHashCheck);
        corrupted.AddRange(inner.CorruptedItems);
        warnings.AddRange(inner.Warnings);
        return new CasVerifyResult(
            corrupted.Count == 0,
            manifests.Count,
            inner.CheckedFileRefs,
            corrupted.Count,
            corrupted,
            warnings
        );
    }

    private CasVerifyResult VerifyManifestsInternal(IEnumerable<CasSnapshotManifest> manifests, bool deepHashCheck)
    {
        var corrupted = new List<CasCorruptedItem>();
        var warnings = new List<string>();
        var checkedBlobs = new Dictionary<string, (bool Ok, string? Reason)>(StringComparer.OrdinalIgnoreCase);
        int snapCount = 0;
        int checkedRefs = 0;

        foreach (var m in manifests)
        {
            snapCount++;
            foreach (var f in m.Files)
            {
                checkedRefs++;
                var blobKey = $"{f.Sha256}:{f.RawSize}";
                if (!checkedBlobs.TryGetValue(blobKey, out var state))
                {
                    state = VerifySingleBlob(f.Sha256, f.RawSize, deepHashCheck);
                    checkedBlobs[blobKey] = state;
                }

                if (!state.Ok)
                {
                    corrupted.Add(new CasCorruptedItem(m.SnapshotId, f.Path, f.Sha256, f.RawSize, state.Reason ?? "对象损坏"));
                }
            }
        }

        return new CasVerifyResult(
            corrupted.Count == 0,
            snapCount,
            checkedRefs,
            corrupted.Count,
            corrupted,
            warnings
        );
    }

    private (bool Ok, string? Reason) VerifySingleBlob(string sha256, long expectedRawSize, bool deepHashCheck)
    {
        string blobPath;
        try
        {
            blobPath = GetBlobPath(sha256);
        }
        catch
        {
            return (false, "无效的 SHA-256 哈希");
        }

        if (!File.Exists(blobPath))
        {
            return (false, "缺失 CAS 内容块文件");
        }

        var fi = new FileInfo(blobPath);
        if (fi.Length == 0)
        {
            return (false, "CAS 内容块文件为空");
        }

        if (!deepHashCheck) return (true, null);

        try
        {
            using var fs = new FileStream(blobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[65536];
            long total = 0;
            int read;
            while ((read = gz.Read(buf, 0, buf.Length)) > 0)
            {
                sha.AppendData(buf, 0, read);
                total += read;
            }
            if (total != expectedRawSize)
            {
                return (false, $"解压体积不匹配（预期 {expectedRawSize}，实际 {total}）");
            }
            var actual = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
            {
                return (false, "SHA-256 内容校验不匹配（数据可能已损坏）");
            }
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"读取或解压失败：{ex.Message}");
        }
    }

    public CasRepairResponse TryRepairMissingBlobs(
        List<CasCorruptedItem> corrupted,
        IEnumerable<BackupEntryInfo> otherBackups,
        string liveRoot)
    {
        EnsureInitialized();
        var neededByHash = new Dictionary<string, CasCorruptedItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in corrupted)
        {
            if (!string.IsNullOrWhiteSpace(item.ExpectedSha256))
            {
                neededByHash[item.ExpectedSha256] = item;
            }
        }

        if (neededByHash.Count == 0)
        {
            return new CasRepairResponse(false, 0, corrupted.Count, new List<string> { "没有可按哈希修复的损坏条目（可能是快照清单本身损坏）" });
        }

        var messages = new List<string>();
        var repairedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryImportCandidateStream(Stream rawStream, long? knownLength, string sourceDesc)
        {
            if (repairedHashes.Count == neededByHash.Count) return;

            // Compute hash & write into temp gz simultaneously in case it matches one of the needed hashes
            var tmpPath = Path.Combine(_objectsDir, $".tmp_repair_{Guid.NewGuid():N}.gz");
            try
            {
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long rawLen = 0;
                using (var dstFs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using (var gz = new GZipStream(dstFs, CompressionLevel.Fastest, leaveOpen: true))
                    {
                        var buf = new byte[65536];
                        int read;
                        while ((read = rawStream.Read(buf, 0, buf.Length)) > 0)
                        {
                            sha.AppendData(buf, 0, read);
                            gz.Write(buf, 0, read);
                            rawLen += read;
                        }
                    }
                    if (dstFs.Length == 0 && rawLen == 0)
                    {
                        dstFs.Write(EmptyGzipBytes, 0, EmptyGzipBytes.Length);
                    }
                }

                var actualHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                if (neededByHash.ContainsKey(actualHash) && !repairedHashes.Contains(actualHash))
                {
                    var destBlob = GetBlobPath(actualHash);
                    Directory.CreateDirectory(Path.GetDirectoryName(destBlob)!);
                    File.Move(tmpPath, destBlob, overwrite: true);
                    repairedHashes.Add(actualHash);
                    messages.Add($"已从 {sourceDesc} 修复数据块 {actualHash[..12]}");
                }
                else
                {
                    TryDeleteFile(tmpPath);
                }
            }
            catch
            {
                TryDeleteFile(tmpPath);
            }
        }

        // Source 1: Search live worlds / mod directories
        var neededSizes = new HashSet<long>(neededByHash.Values.Select(v => v.ExpectedRawSize));
        if (Directory.Exists(liveRoot))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(liveRoot, "*", SearchOption.AllDirectories))
                {
                    if (repairedHashes.Count == neededByHash.Count) break;
                    try
                    {
                        var fi = new FileInfo(file);
                        if (!neededSizes.Contains(fi.Length)) continue;
                        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        TryImportCandidateStream(fs, fi.Length, $"当前游戏目录/{Path.GetRelativePath(liveRoot, file)}");
                    }
                    catch { }
                }
            }
            catch { }
        }

        // Source 2: Search existing healthy ZIP / folder backups
        foreach (var bk in otherBackups)
        {
            if (repairedHashes.Count == neededByHash.Count) break;
            if (bk.Format == "incremental") continue;

            try
            {
                if (bk.Format == "folder" && Directory.Exists(bk.FullPath))
                {
                    foreach (var file in Directory.EnumerateFiles(bk.FullPath, "*", SearchOption.AllDirectories))
                    {
                        if (repairedHashes.Count == neededByHash.Count) break;
                        var fi = new FileInfo(file);
                        if (!neededSizes.Contains(fi.Length)) continue;
                        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                        TryImportCandidateStream(fs, fi.Length, $"文件夹备份 {bk.Name}");
                    }
                }
                else if (bk.Format == "zip" && File.Exists(bk.FullPath))
                {
                    using var zfs = new FileStream(bk.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var zip = new ZipArchive(zfs, ZipArchiveMode.Read);
                    foreach (var entry in zip.Entries)
                    {
                        if (repairedHashes.Count == neededByHash.Count) break;
                        if (string.IsNullOrEmpty(entry.Name) && entry.FullName.EndsWith('/')) continue;
                        if (!neededSizes.Contains(entry.Length)) continue;
                        using var es = entry.Open();
                        TryImportCandidateStream(es, entry.Length, $"ZIP 备份 {bk.Name}/{entry.FullName}");
                    }
                }
            }
            catch { }
        }

        int repairedCount = corrupted.Count(c => repairedHashes.Contains(c.ExpectedSha256));
        int remaining = corrupted.Count - repairedCount;
        if (remaining > 0)
        {
            messages.Add($"仍有 {remaining} 处引用在其他备份与当前存档中均未找到匹配文件，无法自动修复");
        }

        return new CasRepairResponse(remaining == 0, repairedCount, remaining, messages);
    }

    public StorageComparisonInfo GetStorageComparison(List<BackupEntryInfo> allBackups)
    {
        var snapshots = ListSnapshots();
        long casPhysicalBytes = 0;
        int uniqueBlobCount = 0;

        if (Directory.Exists(_storeRoot))
        {
            foreach (var dir in new[] { _objectsDir, _snapshotsDir })
            {
                if (!Directory.Exists(dir)) continue;
                try
                {
                    foreach (var fi in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
                    {
                        if (fi.Name.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase)) continue;
                        casPhysicalBytes += fi.Length;
                        if (dir == _objectsDir && fi.Extension.Equals(".gz", StringComparison.OrdinalIgnoreCase))
                        {
                            uniqueBlobCount++;
                        }
                    }
                }
                catch { }
            }
        }

        long casLogicalBytes = snapshots.Sum(s => s.TotalRawBytes);
        int totalRefs = snapshots.Sum(s => s.Files.Count);

        // Estimate equivalent full ZIP bytes using actual observed compression ratio of stored objects
        long sumRawUnique = 0;
        long sumStoredUnique = 0;
        var seenUnique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in snapshots)
        {
            foreach (var f in s.Files)
            {
                if (seenUnique.Add(f.Sha256))
                {
                    sumRawUnique += f.RawSize;
                    sumStoredUnique += f.StoredSize;
                }
            }
        }

        double ratio = sumRawUnique > 0 ? Math.Clamp((double)sumStoredUnique / sumRawUnique, 0.10, 1.05) : 0.55;
        long estFullZipBytes = snapshots.Count == 0 ? 0 : (long)Math.Round(casLogicalBytes * ratio);
        long savedBytes = Math.Max(0, estFullZipBytes - casPhysicalBytes);
        double savingsPct = estFullZipBytes > 0 ? Math.Round(savedBytes * 100.0 / estFullZipBytes, 1) : 0;

        var traditional = allBackups.Where(b => b.Format != "incremental").ToList();
        long tradBytes = traditional.Sum(b => b.SizeBytes);

        return new StorageComparisonInfo(
            CasSnapshotCount: snapshots.Count,
            CasUniqueBlobCount: uniqueBlobCount,
            CasTotalFileReferences: totalRefs,
            CasPhysicalBytes: casPhysicalBytes,
            CasLogicalTotalBytes: casLogicalBytes,
            CasEstimatedFullZipBytes: estFullZipBytes,
            CasSavedBytes: savedBytes,
            CasSavingsPercent: savingsPct,
            TraditionalBackupCount: traditional.Count,
            TraditionalBackupBytes: tradBytes,
            TotalActualDiskBytes: tradBytes + casPhysicalBytes
        );
    }

    private bool IsHealthyBlobPresent(string sha256, out long storedSize)
    {
        storedSize = 0;
        try
        {
            var path = GetBlobPath(sha256);
            if (!File.Exists(path)) return false;
            var fi = new FileInfo(path);
            if (fi.Length <= 0) return false;
            storedSize = fi.Length;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private (string Sha256, uint Crc32, long RawLength, long StoredSize, bool WroteNew) StoreFileBlobWithRetry(string sourcePath)
    {
        for (var attempt = 0; ; attempt++)
        {
            var tmpBlob = Path.Combine(_objectsDir, $".tmp_blob_{Guid.NewGuid():N}.gz");
            try
            {
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                uint crc = 0xFFFFFFFFu;
                long rawLen = 0;

                using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var dst = new FileStream(tmpBlob, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    using (var gz = new GZipStream(dst, CompressionLevel.Fastest, leaveOpen: true))
                    {
                        var buf = new byte[65536];
                        int read;
                        while ((read = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            sha.AppendData(buf, 0, read);
                            for (var i = 0; i < read; i++)
                            {
                                crc = (crc >> 8) ^ Crc32Table[(crc ^ buf[i]) & 0xFF];
                            }
                            gz.Write(buf, 0, read);
                            rawLen += read;
                        }
                    }
                    if (dst.Length == 0 && rawLen == 0)
                    {
                        dst.Write(EmptyGzipBytes, 0, EmptyGzipBytes.Length);
                    }
                }

                crc ^= 0xFFFFFFFFu;
                var hashHex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                var finalBlob = GetBlobPath(hashHex);
                Directory.CreateDirectory(Path.GetDirectoryName(finalBlob)!);

                if (File.Exists(finalBlob) && new FileInfo(finalBlob).Length > 0)
                {
                    var existingLen = new FileInfo(finalBlob).Length;
                    TryDeleteFile(tmpBlob);
                    return (hashHex, crc, rawLen, existingLen, false);
                }

                try
                {
                    File.Move(tmpBlob, finalBlob, overwrite: true);
                }
                catch
                {
                    TryDeleteFile(tmpBlob);
                    if (!File.Exists(finalBlob)) throw;
                }

                var storedSize = new FileInfo(finalBlob).Length;
                return (hashHex, crc, rawLen, storedSize, true);
            }
            catch (IOException) when (attempt < 3)
            {
                TryDeleteFile(tmpBlob);
                Thread.Sleep(200);
            }
            catch
            {
                TryDeleteFile(tmpBlob);
                throw;
            }
        }
    }

    private Dictionary<string, CasFastHashRecord> LoadFastHashCache()
    {
        if (!File.Exists(_fastHashCachePath))
        {
            return new Dictionary<string, CasFastHashRecord>(StringComparer.OrdinalIgnoreCase);
        }
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, CasFastHashRecord>>(
                File.ReadAllText(_fastHashCachePath, Encoding.UTF8),
                CompactJsonOpts);
            return parsed != null
                ? new Dictionary<string, CasFastHashRecord>(parsed, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, CasFastHashRecord>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, CasFastHashRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveFastHashCache(Dictionary<string, CasFastHashRecord> cache)
    {
        try
        {
            WriteFileAtomic(_fastHashCachePath, JsonSerializer.Serialize(cache, CompactJsonOpts));
        }
        catch { }
    }

    private static void WriteFileAtomic(string targetPath, string content)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = targetPath + $".tmp_{Guid.NewGuid():N}";
        File.WriteAllText(tmp, content, Encoding.UTF8);
        File.Move(tmp, targetPath, overwrite: true);
    }

    private static bool ShouldIgnoreForFingerprint(string normPath)
    {
        if (string.IsNullOrEmpty(normPath) || normPath.EndsWith('/')) return true;
        if (normPath.Equals(".gtnh-backup-meta.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (normPath.Equals(".serverutilities-backup.properties", StringComparison.OrdinalIgnoreCase)) return true;
        return Path.GetFileName(normPath).Equals("session.lock", StringComparison.OrdinalIgnoreCase);
    }

    private static string? HashCanonicalEntries(List<(string NormPath, long Length, uint Crc32)> entries)
    {
        if (entries.Count == 0) return null;
        entries.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.NormPath, b.NormPath));
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (normPath, len, crc) in entries)
        {
            var line = $"{normPath.ToLowerInvariant()}|{len}|{crc:x8}\n";
            sha.AppendData(Encoding.UTF8.GetBytes(line));
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static uint[] BuildCrc32Table()
    {
        const uint poly = 0xEDB88320u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var crc = i;
            for (var j = 0; j < 8; j++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ poly : (crc >> 1);
            }
            table[i] = crc;
        }
        return table;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double val = bytes;
        int i = 0;
        while (val >= 1024 && i < units.Length - 1)
        {
            val /= 1024;
            i++;
        }
        return $"{val:F1} {units[i]}";
    }
}
