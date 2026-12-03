using System.Text.RegularExpressions;

namespace GtnhBackupManager;

public sealed record DiffTargetMeta(
    string TargetId,
    string Label,
    string Format,
    string WorldName,
    DateTimeOffset? CreatedAt,
    int FileCount
);

public sealed record DiffFileChange(
    string Path,
    string ChangeType, // "added" | "modified" | "deleted"
    string Category,   // "region" | "player" | "mod" | "world_config" | "other"
    string CategoryLabel,
    long? BaseSize,
    long? TargetSize,
    long SizeDelta,
    string? Detail
);

public sealed record DiffCategorySummary(
    string Category,
    string Label,
    int Added,
    int Modified,
    int Deleted,
    long SizeDeltaBytes
);

public sealed record BackupDiffResponse(
    bool Ok,
    DiffTargetMeta Base,
    DiffTargetMeta Target,
    int AddedCount,
    int ModifiedCount,
    int DeletedCount,
    int UnchangedCount,
    long TotalSizeDeltaBytes,
    List<DiffCategorySummary> Categories,
    List<string> NbtHighlights,
    List<DiffFileChange> Changes,
    bool Truncated,
    int TotalChangeCount
);

/// <summary>
/// Strictly read-only archive diff engine comparing any two backups (ZIP / Folder / CAS incremental)
/// or comparing a backup against a live world, categorizing changes into region, player, mod, world_config, and other.
/// </summary>
public sealed class BackupDiffService
{
    private static readonly Regex RegionFileRegex = new(
        @"(?:^|/)r\.(-?\d+)\.(-?\d+)\.(mca|mcr)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _gtnhRoot;
    private readonly BackupScanner _scanner;
    private readonly WorldPreviewService _previewService;

    private sealed record IndexedFile(long Length, uint Crc32, string? Sha256);

    public BackupDiffService(string gtnhRoot, BackupScanner scanner, WorldPreviewService previewService)
    {
        _gtnhRoot = Path.GetFullPath(gtnhRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _scanner = scanner;
        _previewService = previewService;
    }

    public BackupDiffResponse Compare(string baseId, string targetId, int maxChanges = 1000)
    {
        var (baseMeta, baseFiles, basePreview) = ResolveTarget(baseId);
        var (targetMeta, targetFiles, targetPreview) = ResolveTarget(targetId);

        var allKeys = new HashSet<string>(baseFiles.Keys, StringComparer.OrdinalIgnoreCase);
        allKeys.UnionWith(targetFiles.Keys);

        var changes = new List<DiffFileChange>();
        int unchanged = 0;

        foreach (var path in allKeys)
        {
            var hasBase = baseFiles.TryGetValue(path, out var bf);
            var hasTarget = targetFiles.TryGetValue(path, out var tf);

            if (!hasBase && hasTarget && tf != null)
            {
                var (cat, catLabel, detail) = ClassifyPath(path);
                changes.Add(new DiffFileChange(path, "added", cat, catLabel, null, tf.Length, tf.Length, detail));
            }
            else if (hasBase && !hasTarget && bf != null)
            {
                var (cat, catLabel, detail) = ClassifyPath(path);
                changes.Add(new DiffFileChange(path, "deleted", cat, catLabel, bf.Length, null, -bf.Length, detail));
            }
            else if (hasBase && hasTarget && bf != null && tf != null)
            {
                bool same = bf.Length == tf.Length &&
                            (bf.Sha256 != null && tf.Sha256 != null
                                ? string.Equals(bf.Sha256, tf.Sha256, StringComparison.OrdinalIgnoreCase)
                                : bf.Crc32 == tf.Crc32);
                if (same)
                {
                    unchanged++;
                }
                else
                {
                    var (cat, catLabel, detail) = ClassifyPath(path);
                    changes.Add(new DiffFileChange(path, "modified", cat, catLabel, bf.Length, tf.Length, tf.Length - bf.Length, detail));
                }
            }
        }

        var categoryOrder = new (string Key, string Label)[]
        {
            ("region", "区块文件 (Region)"),
            ("player", "玩家数据"),
            ("mod", "模组数据"),
            ("world_config", "世界配置"),
            ("other", "其他文件")
        };

        var catSummaries = categoryOrder.Select(c =>
        {
            var group = changes.Where(x => x.Category == c.Key).ToList();
            return new DiffCategorySummary(
                c.Key,
                c.Label,
                group.Count(x => x.ChangeType == "added"),
                group.Count(x => x.ChangeType == "modified"),
                group.Count(x => x.ChangeType == "deleted"),
                group.Sum(x => x.SizeDelta)
            );
        }).ToList();

        var nbtHighlights = BuildNbtHighlights(basePreview, targetPreview);

        var sortedChanges = changes
            .OrderBy(c => CategorySortIndex(c.Category))
            .ThenBy(c => c.ChangeType switch { "modified" => 0, "added" => 1, _ => 2 })
            .ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var truncated = sortedChanges.Count > maxChanges;
        var limited = truncated ? sortedChanges.Take(maxChanges).ToList() : sortedChanges;

        return new BackupDiffResponse(
            Ok: true,
            Base: baseMeta,
            Target: targetMeta,
            AddedCount: changes.Count(c => c.ChangeType == "added"),
            ModifiedCount: changes.Count(c => c.ChangeType == "modified"),
            DeletedCount: changes.Count(c => c.ChangeType == "deleted"),
            UnchangedCount: unchanged,
            TotalSizeDeltaBytes: changes.Sum(c => c.SizeDelta),
            Categories: catSummaries,
            NbtHighlights: nbtHighlights,
            Changes: limited,
            Truncated: truncated,
            TotalChangeCount: changes.Count
        );
    }

    private (DiffTargetMeta Meta, Dictionary<string, IndexedFile> Files, WorldPreviewResponse? Preview) ResolveTarget(string id)
    {
        if (id.StartsWith("live:", StringComparison.OrdinalIgnoreCase))
        {
            var worldName = id["live:".Length..].Trim();
            var worldDir = Path.Combine(_gtnhRoot, "saves", worldName);
            if (!Directory.Exists(worldDir))
            {
                throw new InvalidOperationException($"未找到当前存档 saves/{worldName}");
            }

            var files = IndexLiveWorld(worldName);
            WorldPreviewResponse? preview = null;
            try { preview = _previewService.PreviewLiveWorld(worldName); } catch { }
            return (new DiffTargetMeta(id, $"当前存档 · {worldName}", "live", worldName, DateTimeOffset.Now, files.Count), files, preview);
        }

        var entry = _scanner.TryGetBackup(id) ?? _scanner.ScanBackups().FirstOrDefault(b => b.Id == id);
        if (entry == null)
        {
            throw new InvalidOperationException($"未找到备份：{id}");
        }

        Dictionary<string, IndexedFile> map;
        if (entry.Format == "incremental" && !string.IsNullOrWhiteSpace(entry.SnapshotId))
        {
            map = IndexCasSnapshot(entry.SnapshotId, entry.WorldName);
        }
        else if (entry.Format == "zip")
        {
            map = IndexZipBackup(entry);
        }
        else
        {
            map = IndexFolderBackup(entry);
        }

        WorldPreviewResponse? bkPreview = null;
        try { bkPreview = _previewService.PreviewBackup(entry); } catch { }

        return (new DiffTargetMeta(entry.Id, entry.Name, entry.Format, entry.WorldName, entry.CreatedAt, map.Count), map, bkPreview);
    }

    private Dictionary<string, IndexedFile> IndexCasSnapshot(string snapshotId, string worldName)
    {
        var manifest = _scanner.CasStore.LoadManifest(snapshotId)
            ?? throw new InvalidOperationException($"无法读取增量快照清单：{snapshotId}");
        var map = new Dictionary<string, IndexedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in manifest.Files)
        {
            var norm = NormalizeArchivePath(f.Path, "full", worldName);
            if (norm == null) continue;
            map[norm] = new IndexedFile(f.RawSize, f.Crc32, f.Sha256);
        }
        return map;
    }

    private static Dictionary<string, IndexedFile> IndexZipBackup(BackupEntryInfo entry)
    {
        if (!File.Exists(entry.FullPath))
        {
            throw new FileNotFoundException($"ZIP 备份不存在：{entry.FullPath}");
        }

        var map = new Dictionary<string, IndexedFile>(StringComparer.OrdinalIgnoreCase);
        if (BackupScanner.TryGetZipEntryChecksums(entry.FullPath, out var cdEntries))
        {
            foreach (var (rawPath, len, crc) in cdEntries)
            {
                var norm = NormalizeArchivePath(rawPath, entry.Layout, entry.WorldName);
                if (norm == null) continue;
                map[norm] = new IndexedFile(len, crc, null);
            }
            return map;
        }

        using var fs = new FileStream(entry.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read);
        foreach (var e in zip.Entries)
        {
            var norm = NormalizeArchivePath(e.FullName, entry.Layout, entry.WorldName);
            if (norm == null) continue;
            using var es = e.Open();
            var crc = BackupScanner.ComputeStreamCrc32Public(es);
            map[norm] = new IndexedFile(e.Length, crc, null);
        }
        return map;
    }

    private static Dictionary<string, IndexedFile> IndexFolderBackup(BackupEntryInfo entry)
    {
        var map = new Dictionary<string, IndexedFile>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(entry.FullPath)) return map;

        foreach (var file in Directory.EnumerateFiles(entry.FullPath, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(entry.FullPath, file).Replace('\\', '/');
            var norm = NormalizeArchivePath(rel, entry.Layout, entry.WorldName);
            if (norm == null) continue;
            var fi = new FileInfo(file);
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var crc = BackupScanner.ComputeStreamCrc32Public(fs);
            map[norm] = new IndexedFile(fi.Length, crc, null);
        }
        return map;
    }

    private Dictionary<string, IndexedFile> IndexLiveWorld(string worldName)
    {
        var map = new Dictionary<string, IndexedFile>(StringComparer.OrdinalIgnoreCase);
        var worldDir = Path.Combine(_gtnhRoot, "saves", worldName);
        if (!Directory.Exists(worldDir)) return map;

        foreach (var file in Directory.EnumerateFiles(worldDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(_gtnhRoot, file).Replace('\\', '/');
            var norm = NormalizeArchivePath(rel, "full", worldName);
            if (norm == null) continue;
            var fi = new FileInfo(file);
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var crc = BackupScanner.ComputeStreamCrc32Public(fs);
            map[norm] = new IndexedFile(fi.Length, crc, null);
        }
        return map;
    }

    private static string? NormalizeArchivePath(string rawPath, string layout, string worldName)
    {
        var norm = rawPath.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(norm) || norm.EndsWith('/')) return null;

        var fileName = Path.GetFileName(norm);
        if (fileName.Equals("session.lock", StringComparison.OrdinalIgnoreCase) ||
            norm.Equals(".gtnh-backup-meta.json", StringComparison.OrdinalIgnoreCase) ||
            norm.Equals(".serverutilities-backup.properties", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (layout == "world_only_dir")
        {
            return $"saves/{worldName}/{norm}";
        }
        if (layout == "world_only_nested")
        {
            var prefix = worldName + "/";
            if (norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return $"saves/{worldName}/{norm[prefix.Length..]}";
            }
            return $"saves/{worldName}/{norm}";
        }

        return norm;
    }

    public static (string Category, string CategoryLabel, string? Detail) ClassifyPath(string normPath)
    {
        var lower = normPath.ToLowerInvariant();

        // 1. Region / Chunk files (Anvil .mca & legacy McRegion .mcr, including dimensions/entities/poi)
        var regMatch = RegionFileRegex.Match(normPath);
        if (regMatch.Success || lower.Contains("/region/") || lower.Contains("/entities/") || lower.Contains("/poi/"))
        {
            string? detail = null;
            if (regMatch.Success)
            {
                var rx = regMatch.Groups[1].Value;
                var rz = regMatch.Groups[2].Value;
                var dimHint = InferDimensionFromPath(lower);
                detail = $"{dimHint} 区域坐标 ({rx}, {rz})";
            }
            return ("region", "区块文件 (Region)", detail);
        }

        // 2. Player data (1.7.6+ playerdata/, 1.2.2-1.7.5 players/, advancements/, stats/)
        if (lower.Contains("/playerdata/") || lower.Contains("/players/") ||
            lower.Contains("/advancements/") || lower.Contains("/stats/"))
        {
            return ("player", "玩家数据", null);
        }

        // 3. World configuration files
        var fileName = Path.GetFileName(lower);
        if (fileName is "level.dat" or "level.dat_old" or "icon.png" or "raids.dat" or "scoreboard.dat" ||
            lower.Contains("/datapacks/") || lower.Contains("/serverconfig/"))
        {
            return ("world_config", "世界配置", null);
        }

        // 4. Mod data (external mod folders + world-internal mod data)
        if (lower.StartsWith("saves/nei/") ||
            lower.StartsWith("journeymap/") ||
            lower.StartsWith("xaero/") ||
            lower.StartsWith("xaeroworldmap/") ||
            lower.StartsWith("xaerowaypoints/") ||
            lower.StartsWith("visualprospecting/") ||
            lower.StartsWith("tcnodetracker/") ||
            lower.StartsWith("serverutilities/") ||
            lower.Contains("/data/") ||
            lower.Contains("/ftbquests/") ||
            lower.Contains("/ftbchunks/") ||
            lower.Contains("/ae2/") ||
            lower.Contains("/cofh/") ||
            lower.Contains("/computer/") ||
            lower.Contains("/betterquesting/"))
        {
            return ("mod", "模组数据", null);
        }

        return ("other", "其他文件", null);
    }

    private static string InferDimensionFromPath(string lowerPath)
    {
        if (lowerPath.Contains("/dim-1/") || lowerPath.Contains("/the_nether/")) return "下界";
        if (lowerPath.Contains("/dim1/") || lowerPath.Contains("/the_end/")) return "末地";
        var dimMatch = Regex.Match(lowerPath, @"/dim(-?\d+)/");
        if (dimMatch.Success) return $"维度 {dimMatch.Groups[1].Value}";
        var modernDim = Regex.Match(lowerPath, @"/dimensions/([^/]+)/([^/]+)/");
        if (modernDim.Success) return $"{modernDim.Groups[1].Value}:{modernDim.Groups[2].Value}";
        return "主世界";
    }

    private static List<string> BuildNbtHighlights(WorldPreviewResponse? a, WorldPreviewResponse? b)
    {
        var list = new List<string>();
        if (a == null || b == null || !a.Ok || !b.Ok) return list;

        if (a.InGameDays != b.InGameDays)
        {
            list.Add($"游戏内天数：第 {a.InGameDays?.ToString() ?? "?"} 天 → 第 {b.InGameDays?.ToString() ?? "?"} 天");
        }
        if (!string.Equals(a.GameModeLabel, b.GameModeLabel, StringComparison.Ordinal))
        {
            list.Add($"游戏模式：{a.GameModeLabel ?? "未知"} → {b.GameModeLabel ?? "未知"}");
        }
        if (!string.Equals(a.McVersion, b.McVersion, StringComparison.Ordinal))
        {
            list.Add($"游戏版本：{a.McVersion ?? a.VersionHint ?? "未知"} → {b.McVersion ?? b.VersionHint ?? "未知"}");
        }

        var pa = a.Players.FirstOrDefault();
        var pb = b.Players.FirstOrDefault();
        if (pa != null && pb != null)
        {
            if (pa.X != pb.X || pa.Y != pb.Y || pa.Z != pb.Z)
            {
                list.Add($"玩家坐标：({pa.X}, {pa.Y}, {pa.Z}) → ({pb.X}, {pb.Y}, {pb.Z})");
            }
            if (!string.Equals(pa.DimensionLabel, pb.DimensionLabel, StringComparison.Ordinal))
            {
                list.Add($"玩家维度：{pa.DimensionLabel ?? "未知"} → {pb.DimensionLabel ?? "未知"}");
            }
            if (pa.Health != pb.Health)
            {
                list.Add($"玩家生命值：{pa.Health?.ToString() ?? "?"} HP → {pb.Health?.ToString() ?? "?"} HP");
            }
            if (pa.Inventory.Count != pb.Inventory.Count)
            {
                list.Add($"背包占用格数：{pa.Inventory.Count} → {pb.Inventory.Count}");
            }
        }

        return list;
    }

    private static int CategorySortIndex(string cat) => cat switch
    {
        "world_config" => 0,
        "player" => 1,
        "region" => 2,
        "mod" => 3,
        _ => 4
    };
}
