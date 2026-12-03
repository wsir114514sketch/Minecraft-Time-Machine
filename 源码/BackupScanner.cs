using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GtnhBackupManager;

public sealed class BackupScanner
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Regex TimestampDashRegex = new(
        @"(?<!\d)(\d{4})-(\d{2})-(\d{2})[-_](\d{2})[-_](\d{2})(?:[-_](\d{2}))?(?!\d)",
        RegexOptions.Compiled);

    private static readonly Regex TimestampCompactRegex = new(
        @"(?<!\d)(\d{4})-(\d{2})-(\d{2})_(\d{2})(\d{2})(?!\d)",
        RegexOptions.Compiled);

    private readonly string _gtnhRoot;
    private readonly string _primaryBackupDir;
    private readonly string _autoBackupDir;
    private readonly string _simpleBackupsDir;
    private readonly string _altBackupDir;
    private readonly string _legacyManualDir;
    private readonly string _legacyChineseBackupDir;
    private readonly string _notesFilePath;
    private readonly CasBackupStore _casStore;
    private readonly object _notesLock = new();

    private readonly ConcurrentDictionary<string, CachedZipInfo> _zipCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedFingerprint> _fpCache = new(StringComparer.OrdinalIgnoreCase);
    private volatile Dictionary<string, BackupEntryInfo> _byId = new(StringComparer.Ordinal);

    private sealed record CachedFingerprint(DateTime LastWriteUtc, long Length, string Fingerprint);

    private sealed record CachedZipInfo(
        DateTime LastWriteUtc,
        long Length,
        string Layout,
        string? DetectedWorldName,
        string Kind,
        string? MetaNote,
        DateTimeOffset? CreatedAt,
        bool HasServerUtilsProps,
        LevelDatInfo? LevelInfo,
        BackupModules Modules,
        List<string> IncludedPaths,
        int FileCount
    );

    public BackupScanner(string gtnhRoot, string? primaryBackupDir = null)
    {
        _gtnhRoot = Path.GetFullPath(gtnhRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _primaryBackupDir = ResolvePrimaryBackupDir(_gtnhRoot, primaryBackupDir);
        _autoBackupDir = Path.Combine(_gtnhRoot, "backups");
        _simpleBackupsDir = Path.Combine(_gtnhRoot, "simplebackups");
        _altBackupDir = Path.Combine(_gtnhRoot, "backup");
        _legacyManualDir = Path.Combine(_gtnhRoot, "backups_manual");
        _legacyChineseBackupDir = Path.Combine(_gtnhRoot, "备份存档");
        _notesFilePath = Path.Combine(_primaryBackupDir, ".gtnh-manager-notes.json");
        _casStore = new CasBackupStore(_primaryBackupDir);
    }

    public static string ResolvePrimaryBackupDir(string gtnhRoot, string? primaryBackupDir)
    {
        if (string.IsNullOrWhiteSpace(primaryBackupDir))
        {
            return Path.Combine(gtnhRoot, "MinecraftBackups");
        }
        var trimmed = primaryBackupDir.Trim();
        var combined = Path.IsPathRooted(trimmed) ? trimmed : Path.Combine(gtnhRoot, trimmed);
        return Path.GetFullPath(combined).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public string GtnhRoot => _gtnhRoot;
    public string PrimaryBackupDir => _primaryBackupDir;
    public CasBackupStore CasStore => _casStore;

    public void InvalidateCache()
    {
        _zipCache.Clear();
        _fpCache.Clear();
    }

    public BackupEntryInfo? TryGetBackup(string id)
    {
        return _byId.TryGetValue(id, out var entry) ? entry : null;
    }

    public List<LiveWorldInfo> ScanLiveWorlds()
    {
        var results = new List<LiveWorldInfo>();
        var savesDir = Path.Combine(_gtnhRoot, "saves");
        if (!Directory.Exists(savesDir)) return results;

        foreach (var dir in Directory.EnumerateDirectories(savesDir))
        {
            var folderName = Path.GetFileName(dir);
            if (folderName.Equals("NEI", StringComparison.OrdinalIgnoreCase) || folderName.StartsWith('.'))
                continue;

            var levelDatPath = Path.Combine(dir, "level.dat");
            if (!File.Exists(levelDatPath)) continue;

            var (sizeBytes, fileCount, latestWrite) = MeasureDirectory(dir);
            var levelInfo = NbtLevelReader.TryReadFromFile(levelDatPath);
            var lastMod = levelInfo?.LastPlayedAt ?? (latestWrite > DateTimeOffset.MinValue ? latestWrite : new DateTimeOffset(Directory.GetLastWriteTime(dir)));

            var modules = DetectLiveModules(folderName);
            results.Add(new LiveWorldInfo(
                folderName,
                dir,
                sizeBytes,
                fileCount,
                lastMod,
                levelInfo,
                modules
            ));
        }

        return results.OrderByDescending(w => w.LastModifiedAt).ToList();
    }

    public List<BackupEntryInfo> ScanBackups()
    {
        var notes = LoadNotes();
        var entries = new List<BackupEntryInfo>();
        var liveWorldNames = GetLiveWorldFolderNames();
        var scannedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ScanIfNew(string dir, string source, bool scanNestedAutoZips)
        {
            var norm = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!scannedRoots.Add(norm)) return;
            ScanBackupRoot(norm, source, scanNestedAutoZips, liveWorldNames, entries, notes);
        }

        ScanIfNew(_primaryBackupDir, "primary", scanNestedAutoZips: false);
        ScanIfNew(_autoBackupDir, "auto", scanNestedAutoZips: true);
        ScanIfNew(_simpleBackupsDir, "auto", scanNestedAutoZips: true);
        ScanIfNew(_altBackupDir, "auto", scanNestedAutoZips: true);
        ScanIfNew(_legacyManualDir, "legacy_manual", scanNestedAutoZips: false);
        ScanIfNew(_legacyChineseBackupDir, "legacy_manual", scanNestedAutoZips: false);
        ScanCasSnapshots(entries, notes);

        var sorted = entries.OrderByDescending(e => e.CreatedAt).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var map = new Dictionary<string, BackupEntryInfo>(StringComparer.Ordinal);
        foreach (var item in sorted)
        {
            map[item.Id] = item;
        }
        _byId = map;
        return sorted;
    }

    private void ScanCasSnapshots(List<BackupEntryInfo> output, Dictionary<string, string> notes)
    {
        foreach (var m in _casStore.ListSnapshots())
        {
            try
            {
                var manifestPath = _casStore.GetManifestPath(m.SnapshotId);
                var relPath = Path.GetRelativePath(_gtnhRoot, manifestPath);
                var id = ComputeId(relPath);
                var noteKey = relPath.Replace('/', '\\').ToLowerInvariant();
                var note = notes.TryGetValue(noteKey, out var customNote)
                    ? customNote
                    : (m.Note ?? string.Empty);

                var kind = string.IsNullOrWhiteSpace(m.Kind) ? "manual" : m.Kind;
                var sourceLabel = kind switch
                {
                    "pre_rollback" => "回档前快照 (CAS)",
                    "auto_tool" => m.IsBase ? "工具自动备份 (增量基线)" : "工具自动备份 (增量)",
                    _ => m.IsBase ? "增量基线 (CAS)" : "增量备份 (CAS)"
                };

                var storageMode = m.IsBase ? "cas_full" : "cas_incremental";
                var displayName = $"[CAS] {m.WorldName} ({m.CreatedAt:yyyy-MM-dd HH:mm:ss})";

                output.Add(new BackupEntryInfo(
                    Id: id,
                    Name: displayName,
                    Note: note,
                    Source: "primary",
                    SourceLabel: sourceLabel,
                    Kind: kind,
                    Format: "incremental",
                    Layout: m.Layout,
                    FullPath: manifestPath,
                    RelativePath: relPath,
                    WorldName: m.WorldName,
                    SizeBytes: m.DeltaStoredBytes,
                    FileCount: m.Files.Count,
                    CreatedAt: m.CreatedAt.ToLocalTime(),
                    LevelInfo: m.LevelInfo,
                    Modules: m.Modules,
                    IncludedPaths: m.IncludedPaths,
                    StorageMode: storageMode,
                    LogicalSizeBytes: m.TotalRawBytes,
                    DeltaSizeBytes: m.DeltaStoredBytes,
                    AddedFiles: m.AddedFiles,
                    ModifiedFiles: m.ModifiedFiles,
                    DeletedFiles: m.DeletedFiles,
                    ReusedFiles: m.ReusedFiles,
                    SnapshotId: m.SnapshotId,
                    ParentSnapshotId: m.ParentSnapshotId,
                    ConsistencyWarning: m.ConsistencyWarning
                ));
            }
            catch { }
        }
    }

    public bool UpdateNote(string backupId, string note)
    {
        var entry = TryGetBackup(backupId);
        if (entry == null) return false;

        var normalizedKey = entry.RelativePath.Replace('/', '\\').ToLowerInvariant();
        var trimmed = note.Trim();

        lock (_notesLock)
        {
            Directory.CreateDirectory(_primaryBackupDir);
            var dict = LoadNotesInternal();
            if (string.IsNullOrEmpty(trimmed))
            {
                dict.Remove(normalizedKey);
            }
            else
            {
                dict[normalizedKey] = trimmed;
            }
            SaveNotesInternal(dict);
        }

        return true;
    }

    public void RemoveNoteForRelativePath(string relativePath)
    {
        var normalizedKey = relativePath.Replace('/', '\\').ToLowerInvariant();
        lock (_notesLock)
        {
            if (!File.Exists(_notesFilePath)) return;
            var dict = LoadNotesInternal();
            if (dict.Remove(normalizedKey))
            {
                SaveNotesInternal(dict);
            }
        }
    }

    private List<string> GetLiveWorldFolderNames()
    {
        var list = new List<string>();
        var savesDir = Path.Combine(_gtnhRoot, "saves");
        if (!Directory.Exists(savesDir)) return list;

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(savesDir))
            {
                var name = Path.GetFileName(dir);
                if (name.Equals("NEI", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.')) continue;
                if (File.Exists(Path.Combine(dir, "level.dat")))
                {
                    list.Add(name);
                }
            }
        }
        catch { }

        return list;
    }

    public BackupModules DetectLiveModules(string worldName)
    {
        var hasNei = Directory.Exists(Path.Combine(_gtnhRoot, "saves", "NEI", "global")) ||
                     Directory.Exists(Path.Combine(_gtnhRoot, "saves", "NEI", "local", worldName));
        var hasJm = Directory.Exists(Path.Combine(_gtnhRoot, "journeymap", "data", "sp", worldName));
        var hasXaero = Directory.Exists(Path.Combine(_gtnhRoot, "xaero", "world-map", worldName)) ||
                       Directory.Exists(Path.Combine(_gtnhRoot, "xaero", "minimap", worldName)) ||
                       Directory.Exists(Path.Combine(_gtnhRoot, "XaeroWorldMap", worldName)) ||
                       Directory.Exists(Path.Combine(_gtnhRoot, "XaeroWaypoints", worldName));
        var hasTc = Directory.Exists(Path.Combine(_gtnhRoot, "TCNodeTracker", worldName));
        var hasSu = Directory.Exists(Path.Combine(_gtnhRoot, "serverutilities", "server"));
        var hasVp = HasMatchingSubdir(Path.Combine(_gtnhRoot, "visualprospecting", "server"), worldName) ||
                    HasClientVpSubdir(Path.Combine(_gtnhRoot, "visualprospecting", "client"), worldName);

        return new BackupModules(true, hasNei, hasJm, hasXaero, hasVp, hasTc, hasSu);
    }

    private static bool HasMatchingSubdir(string parent, string worldName)
    {
        if (!Directory.Exists(parent)) return false;
        foreach (var dir in Directory.EnumerateDirectories(parent))
        {
            var name = Path.GetFileName(dir);
            if (IsWorldPrefixMatch(name, worldName)) return true;
        }
        return false;
    }

    private static bool HasClientVpSubdir(string clientRoot, string worldName)
    {
        if (!Directory.Exists(clientRoot)) return false;
        foreach (var uuidDir in Directory.EnumerateDirectories(clientRoot))
        {
            if (HasMatchingSubdir(uuidDir, worldName)) return true;
        }
        return false;
    }

    public static bool IsWorldPrefixMatch(string folderName, string worldName)
    {
        return folderName.Equals(worldName, StringComparison.OrdinalIgnoreCase) ||
               folderName.StartsWith(worldName + "_", StringComparison.OrdinalIgnoreCase);
    }

    private void ScanBackupRoot(
        string rootDir,
        string source,
        bool scanNestedAutoZips,
        List<string> liveWorldNames,
        List<BackupEntryInfo> output,
        Dictionary<string, string> notes)
    {
        if (!Directory.Exists(rootDir)) return;

        var rootFolderName = Path.GetFileName(rootDir);

        foreach (var file in Directory.EnumerateFiles(rootDir, "*.zip"))
        {
            var name = Path.GetFileName(file);
            if (name.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase)) continue;
            var entry = InspectZipBackup(file, source, rootFolderName, parentWorldHint: null, liveWorldNames, notes);
            if (entry != null) output.Add(entry);
        }

        foreach (var dir in Directory.EnumerateDirectories(rootDir))
        {
            var name = Path.GetFileName(dir);
            if (name.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.')) continue;

            if (scanNestedAutoZips)
            {
                // Support FTB Backups 1/2, AromaBackup, Simple Backups: <root>/<WorldName>/*.zip
                foreach (var nestedZip in Directory.EnumerateFiles(dir, "*.zip"))
                {
                    var zName = Path.GetFileName(nestedZip);
                    if (zName.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase)) continue;
                    var entry = InspectZipBackup(nestedZip, source, rootFolderName, parentWorldHint: name, liveWorldNames, notes);
                    if (entry != null) output.Add(entry);
                }
            }

            var dirEntry = InspectDirectoryBackup(dir, source, notes);
            if (dirEntry != null) output.Add(dirEntry);
        }
    }

    private BackupEntryInfo? InspectZipBackup(
        string zipPath,
        string source,
        string rootFolderName,
        string? parentWorldHint,
        List<string> liveWorldNames,
        Dictionary<string, string> notes)
    {
        try
        {
            var fi = new FileInfo(zipPath);
            if (!fi.Exists || fi.Length < 22) return null;

            if (!_zipCache.TryGetValue(zipPath, out var cached) ||
                cached.LastWriteUtc != fi.LastWriteTimeUtc ||
                cached.Length != fi.Length)
            {
                cached = ParseZipMetadata(fi, source);
                if (cached == null) return null;
                _zipCache[zipPath] = cached;
            }

            var worldName = ResolveZipWorldName(fi, cached, parentWorldHint, liveWorldNames);
            var relPath = Path.GetRelativePath(_gtnhRoot, zipPath);
            var id = ComputeId(relPath);
            var (kind, sourceLabel) = ClassifyKindAndLabel(
                source,
                fi.Name,
                cached.Kind,
                rootFolderName,
                cached.HasServerUtilsProps,
                parentWorldHint);

            var noteKey = relPath.Replace('/', '\\').ToLowerInvariant();
            var note = notes.TryGetValue(noteKey, out var customNote)
                ? customNote
                : (cached.MetaNote ?? ExtractNoteFromFileName(fi.Name, worldName));

            var createdAt = cached.CreatedAt
                            ?? ParseTimestampFromName(fi.Name)
                            ?? new DateTimeOffset(fi.LastWriteTime);

            return new BackupEntryInfo(
                id,
                fi.Name,
                note,
                source,
                sourceLabel,
                kind,
                "zip",
                cached.Layout,
                zipPath,
                relPath,
                worldName,
                fi.Length,
                cached.FileCount,
                createdAt,
                cached.LevelInfo,
                cached.Modules,
                cached.IncludedPaths
            );
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveZipWorldName(
        FileInfo fi,
        CachedZipInfo cached,
        string? parentWorldHint,
        List<string> liveWorldNames)
    {
        if (!string.IsNullOrWhiteSpace(cached.DetectedWorldName))
        {
            return cached.DetectedWorldName;
        }

        // world_only_dir layout (e.g., Simple Backups / Textile Backup where level.dat is at zip root)
        if (!string.IsNullOrWhiteSpace(parentWorldHint))
        {
            var matchedLive = liveWorldNames.FirstOrDefault(w => w.Equals(parentWorldHint, StringComparison.OrdinalIgnoreCase));
            return matchedLive ?? parentWorldHint;
        }

        if (!string.IsNullOrWhiteSpace(cached.LevelInfo?.LevelName))
        {
            var lvlName = cached.LevelInfo.LevelName;
            var matchedLive = liveWorldNames.FirstOrDefault(w => w.Equals(lvlName, StringComparison.OrdinalIgnoreCase));
            return matchedLive ?? lvlName;
        }

        return Path.GetFileNameWithoutExtension(fi.Name);
    }

    private static CachedZipInfo? ParseZipMetadata(FileInfo fi, string source)
    {
        using var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        var fileCount = 0;
        ZipArchiveEntry? propsEntry = null;
        ZipArchiveEntry? metaEntry = null;
        ZipArchiveEntry? fullLevelEntry = null;
        string? fullWorldName = null;
        ZipArchiveEntry? nestedLevelEntry = null;
        string? nestedWorldName = null;
        ZipArchiveEntry? rootLevelEntry = null;

        var hasNei = false;
        var hasJm = false;
        var hasXaero = false;
        var hasVp = false;
        var hasTc = false;
        var hasSu = false;
        var topPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name) && entry.FullName.EndsWith('/')) continue;
            fileCount++;

            var norm = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (norm.Equals(".serverutilities-backup.properties", StringComparison.OrdinalIgnoreCase))
            {
                propsEntry = entry;
                continue;
            }
            if (norm.Equals(".gtnh-backup-meta.json", StringComparison.OrdinalIgnoreCase))
            {
                metaEntry = entry;
                continue;
            }

            var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                topPaths.Add($"{parts[0]}/{parts[1]}");
            }
            else if (parts.Length == 1)
            {
                topPaths.Add(parts[0]);
            }

            if (parts.Length == 3 &&
                parts[0].Equals("saves", StringComparison.OrdinalIgnoreCase) &&
                !parts[1].Equals("NEI", StringComparison.OrdinalIgnoreCase) &&
                parts[2].Equals("level.dat", StringComparison.OrdinalIgnoreCase))
            {
                fullLevelEntry ??= entry;
                fullWorldName ??= parts[1];
            }
            else if (parts.Length == 2 &&
                     !parts[0].Equals("saves", StringComparison.OrdinalIgnoreCase) &&
                     !parts[0].Equals("NEI", StringComparison.OrdinalIgnoreCase) &&
                     parts[1].Equals("level.dat", StringComparison.OrdinalIgnoreCase))
            {
                nestedLevelEntry ??= entry;
                nestedWorldName ??= parts[0];
            }
            else if (parts.Length == 1 && parts[0].Equals("level.dat", StringComparison.OrdinalIgnoreCase))
            {
                rootLevelEntry ??= entry;
            }

            if (norm.StartsWith("saves/NEI/", StringComparison.OrdinalIgnoreCase)) hasNei = true;
            else if (norm.StartsWith("journeymap/data/", StringComparison.OrdinalIgnoreCase)) hasJm = true;
            else if (norm.StartsWith("xaero/", StringComparison.OrdinalIgnoreCase) ||
                     norm.StartsWith("XaeroWorldMap/", StringComparison.OrdinalIgnoreCase) ||
                     norm.StartsWith("XaeroWaypoints/", StringComparison.OrdinalIgnoreCase)) hasXaero = true;
            else if (norm.StartsWith("visualprospecting/", StringComparison.OrdinalIgnoreCase)) hasVp = true;
            else if (norm.StartsWith("TCNodeTracker/", StringComparison.OrdinalIgnoreCase)) hasTc = true;
            else if (norm.StartsWith("serverutilities/server/", StringComparison.OrdinalIgnoreCase)) hasSu = true;
        }

        string layout;
        string? detectedWorldName;
        ZipArchiveEntry? levelEntry;

        if (fullLevelEntry != null && fullWorldName != null)
        {
            layout = "full";
            detectedWorldName = fullWorldName;
            levelEntry = fullLevelEntry;
        }
        else if (nestedLevelEntry != null && nestedWorldName != null)
        {
            layout = "world_only_nested";
            detectedWorldName = nestedWorldName;
            levelEntry = nestedLevelEntry;
        }
        else if (rootLevelEntry != null)
        {
            layout = "world_only_dir";
            detectedWorldName = null;
            levelEntry = rootLevelEntry;
        }
        else
        {
            return null;
        }

        LevelDatInfo? levelInfo = null;
        using (var ls = levelEntry.Open())
        {
            levelInfo = NbtLevelReader.TryReadFromStream(ls);
        }

        DateTimeOffset? createdAt = null;
        string kind = source == "auto" ? "auto" : "manual";
        string? metaNote = null;

        if (metaEntry != null)
        {
            try
            {
                using var ms = metaEntry.Open();
                var meta = JsonSerializer.Deserialize<BackupSidecarMeta>(ms, JsonOpts);
                if (meta != null)
                {
                    if (!string.IsNullOrWhiteSpace(meta.Kind)) kind = meta.Kind;
                    if (!string.IsNullOrWhiteSpace(meta.Note)) metaNote = meta.Note;
                    if (meta.CreatedAt != default) createdAt = meta.CreatedAt.ToLocalTime();
                }
            }
            catch { }
        }

        if (createdAt == null && propsEntry != null)
        {
            try
            {
                using var sr = new StreamReader(propsEntry.Open(), Encoding.UTF8);
                while (sr.ReadLine() is { } line)
                {
                    if (line.StartsWith("createdAt=", StringComparison.OrdinalIgnoreCase) &&
                        long.TryParse(line["createdAt=".Length..].Trim(), out var ms))
                    {
                        createdAt = DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime();
                        break;
                    }
                }
            }
            catch { }
        }

        var modules = new BackupModules(true, hasNei, hasJm, hasXaero, hasVp, hasTc, hasSu);
        var included = topPaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).Take(16).ToList();

        return new CachedZipInfo(
            fi.LastWriteTimeUtc,
            fi.Length,
            layout,
            detectedWorldName,
            kind,
            metaNote,
            createdAt,
            propsEntry != null,
            levelInfo,
            modules,
            included,
            fileCount
        );
    }

    private BackupEntryInfo? InspectDirectoryBackup(string dirPath, string source, Dictionary<string, string> notes)
    {
        try
        {
            var dirInfo = new DirectoryInfo(dirPath);
            if (!dirInfo.Exists) return null;

            var directLevel = Path.Combine(dirPath, "level.dat");
            var savesSubdir = Path.Combine(dirPath, "saves");

            string layout;
            string worldName;
            string levelDatPath;
            bool hasNei = false, hasJm = false, hasXaero = false, hasVp = false, hasTc = false, hasSu = false;
            var included = new List<string>();

            if (File.Exists(directLevel))
            {
                layout = "world_only_dir";
                worldName = dirInfo.Name;
                levelDatPath = directLevel;
                included.Add($"[世界目录] {dirInfo.Name}/");
            }
            else if (Directory.Exists(savesSubdir))
            {
                string? foundWorld = null;
                string? foundLevel = null;
                foreach (var wDir in Directory.EnumerateDirectories(savesSubdir))
                {
                    var name = Path.GetFileName(wDir);
                    if (name.Equals("NEI", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.')) continue;
                    var ld = Path.Combine(wDir, "level.dat");
                    if (File.Exists(ld))
                    {
                        foundWorld = name;
                        foundLevel = ld;
                        break;
                    }
                }

                if (foundWorld == null || foundLevel == null) return null;

                layout = "full";
                worldName = foundWorld;
                levelDatPath = foundLevel;

                included.Add($"saves/{worldName}");
                if (Directory.Exists(Path.Combine(dirPath, "saves", "NEI"))) { hasNei = true; included.Add("saves/NEI"); }
                if (Directory.Exists(Path.Combine(dirPath, "journeymap", "data"))) { hasJm = true; included.Add("journeymap/data"); }
                if (Directory.Exists(Path.Combine(dirPath, "xaero")) ||
                    Directory.Exists(Path.Combine(dirPath, "XaeroWorldMap")) ||
                    Directory.Exists(Path.Combine(dirPath, "XaeroWaypoints")))
                {
                    hasXaero = true;
                    included.Add("xaero");
                }
                if (Directory.Exists(Path.Combine(dirPath, "visualprospecting"))) { hasVp = true; included.Add("visualprospecting"); }
                if (Directory.Exists(Path.Combine(dirPath, "TCNodeTracker"))) { hasTc = true; included.Add("TCNodeTracker"); }
                if (Directory.Exists(Path.Combine(dirPath, "serverutilities", "server"))) { hasSu = true; included.Add("serverutilities/server"); }
            }
            else
            {
                string? nestedWorld = null;
                string? nestedLevel = null;
                foreach (var sub in Directory.EnumerateDirectories(dirPath))
                {
                    var ld = Path.Combine(sub, "level.dat");
                    if (File.Exists(ld))
                    {
                        nestedWorld = Path.GetFileName(sub);
                        nestedLevel = ld;
                        break;
                    }
                }

                if (nestedWorld == null || nestedLevel == null) return null;
                layout = "world_only_nested";
                worldName = nestedWorld;
                levelDatPath = nestedLevel;
                included.Add($"{nestedWorld}/");
            }

            var levelInfo = NbtLevelReader.TryReadFromFile(levelDatPath);
            var (sizeBytes, fileCount, latestWrite) = MeasureDirectory(dirPath);

            string? metaKind = null;
            string? metaNote = null;
            DateTimeOffset? metaCreated = null;
            var metaFile = Path.Combine(dirPath, ".gtnh-backup-meta.json");
            if (File.Exists(metaFile))
            {
                try
                {
                    var meta = JsonSerializer.Deserialize<BackupSidecarMeta>(File.ReadAllText(metaFile), JsonOpts);
                    if (meta != null)
                    {
                        metaKind = meta.Kind;
                        metaNote = meta.Note;
                        if (meta.CreatedAt != default) metaCreated = meta.CreatedAt.ToLocalTime();
                    }
                }
                catch { }
            }

            var relPath = Path.GetRelativePath(_gtnhRoot, dirPath);
            var id = ComputeId(relPath);
            var rootFolderName = Path.GetFileName(Path.GetDirectoryName(dirPath) ?? string.Empty);
            var (kind, sourceLabel) = ClassifyKindAndLabel(
                source,
                dirInfo.Name,
                metaKind,
                rootFolderName,
                hasServerUtilsProps: false,
                parentWorldHint: null);

            var noteKey = relPath.Replace('/', '\\').ToLowerInvariant();
            var note = notes.TryGetValue(noteKey, out var customNote)
                ? customNote
                : (metaNote ?? ExtractNoteFromFileName(dirInfo.Name, worldName));

            var createdAt = metaCreated
                            ?? ParseTimestampFromName(dirInfo.Name)
                            ?? (latestWrite > DateTimeOffset.MinValue ? latestWrite : new DateTimeOffset(dirInfo.LastWriteTime));

            return new BackupEntryInfo(
                id,
                dirInfo.Name,
                note,
                source,
                sourceLabel,
                kind,
                "folder",
                layout,
                dirPath,
                relPath,
                worldName,
                sizeBytes,
                fileCount,
                createdAt,
                levelInfo,
                new BackupModules(true, hasNei, hasJm, hasXaero, hasVp, hasTc, hasSu),
                included
            );
        }
        catch
        {
            return null;
        }
    }

    private static (string Kind, string Label) ClassifyKindAndLabel(
        string source,
        string name,
        string? metaKind,
        string rootFolderName,
        bool hasServerUtilsProps,
        string? parentWorldHint)
    {
        if (string.Equals(metaKind, "pre_rollback", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("回档前自动备份_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("before_rollback_", StringComparison.OrdinalIgnoreCase))
        {
            return ("pre_rollback", "回档前快照");
        }

        if (string.Equals(metaKind, "auto_tool", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("定时自动备份_", StringComparison.OrdinalIgnoreCase))
        {
            return ("auto_tool", "工具自动备份");
        }

        if (source == "auto")
        {
            if (hasServerUtilsProps) return ("auto", "自动备份 (ServerUtilities)");
            if (rootFolderName.Equals("simplebackups", StringComparison.OrdinalIgnoreCase)) return ("auto", "自动备份 (SimpleBackups)");
            if (!string.IsNullOrWhiteSpace(parentWorldHint)) return ("auto", "自动备份 (Mod)");
            return ("auto", "游戏/Mod备份");
        }

        return source switch
        {
            "legacy_manual" => ("manual", "历史手动"),
            _ => ("manual", "MinecraftBackups")
        };
    }

    private static DateTimeOffset? ParseTimestampFromName(string name)
    {
        var m = TimestampDashRegex.Match(name);
        if (m.Success)
        {
            var y = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var mo = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var d = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            var h = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            var mi = int.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
            var s = m.Groups[6].Success ? int.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture) : 0;
            try
            {
                return new DateTimeOffset(new DateTime(y, mo, d, h, mi, s, DateTimeKind.Local));
            }
            catch { }
        }

        var mc = TimestampCompactRegex.Match(name);
        if (mc.Success)
        {
            var y = int.Parse(mc.Groups[1].Value, CultureInfo.InvariantCulture);
            var mo = int.Parse(mc.Groups[2].Value, CultureInfo.InvariantCulture);
            var d = int.Parse(mc.Groups[3].Value, CultureInfo.InvariantCulture);
            var h = int.Parse(mc.Groups[4].Value, CultureInfo.InvariantCulture);
            var mi = int.Parse(mc.Groups[5].Value, CultureInfo.InvariantCulture);
            try
            {
                return new DateTimeOffset(new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Local));
            }
            catch { }
        }

        return null;
    }

    private static string ExtractNoteFromFileName(string name, string worldName)
    {
        var baseName = Path.GetFileNameWithoutExtension(name);
        if (baseName.StartsWith("before_rollback_", StringComparison.OrdinalIgnoreCase))
        {
            return "回档前自动快照";
        }
        if (baseName.StartsWith("回档前自动备份_", StringComparison.OrdinalIgnoreCase))
        {
            return "回档前自动快照";
        }
        if (baseName.StartsWith("定时自动备份_", StringComparison.OrdinalIgnoreCase))
        {
            return "工具定时自动备份";
        }

        var m = TimestampDashRegex.Match(baseName);
        if (m.Success)
        {
            var after = baseName[(m.Index + m.Length)..].TrimStart('_', '-', ' ');
            if (after.StartsWith(worldName, StringComparison.OrdinalIgnoreCase))
            {
                var rest = after[worldName.Length..].TrimStart('_', '-', ' ');
                if (!string.IsNullOrWhiteSpace(rest)) return rest;
            }
        }
        return string.Empty;
    }

    private static (long SizeBytes, int FileCount, DateTimeOffset LatestWrite) MeasureDirectory(string dir)
    {
        long size = 0;
        int count = 0;
        DateTime latest = DateTime.MinValue;

        try
        {
            var di = new DirectoryInfo(dir);
            foreach (var fi in di.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                count++;
                size += fi.Length;
                if (fi.LastWriteTime > latest) latest = fi.LastWriteTime;
            }
        }
        catch { }

        return (size, count, latest > DateTime.MinValue ? new DateTimeOffset(latest) : DateTimeOffset.MinValue);
    }

    private static string ComputeId(string relativePath)
    {
        var norm = relativePath.Replace('/', '\\').ToLowerInvariant();
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(norm));
        return Convert.ToHexString(bytes[..10]).ToLowerInvariant();
    }

    private Dictionary<string, string> LoadNotes()
    {
        lock (_notesLock)
        {
            return LoadNotesInternal();
        }
    }

    private Dictionary<string, string> LoadNotesInternal()
    {
        if (!File.Exists(_notesFilePath)) return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var json = File.ReadAllText(_notesFilePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOpts);
            return parsed != null
                ? new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveNotesInternal(Dictionary<string, string> dict)
    {
        var json = JsonSerializer.Serialize(dict, JsonOpts);
        var tmp = _notesFilePath + ".tmp";
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, _notesFilePath, overwrite: true);
    }

    public DuplicateScanResponse ScanDuplicates()
    {
        var all = ScanBackups();
        var byFp = new Dictionary<string, List<BackupEntryInfo>>(StringComparer.Ordinal);

        foreach (var entry in all)
        {
            var fp = GetOrComputeFingerprint(entry);
            if (string.IsNullOrEmpty(fp)) continue;
            if (!byFp.TryGetValue(fp, out var list))
            {
                list = new List<BackupEntryInfo>();
                byFp[fp] = list;
            }
            list.Add(entry);
        }

        var groups = new List<DuplicateGroupInfo>();
        long totalReclaim = 0;
        int dupCount = 0;

        foreach (var kv in byFp)
        {
            if (kv.Value.Count < 2) continue;

            var ordered = kv.Value
                .OrderByDescending(e => HasCustomUserNote(e))
                .ThenByDescending(e => GetKeepPriority(e))
                .ThenByDescending(e => e.CreatedAt)
                .ToList();

            var keep = ordered[0];
            var dups = ordered.Skip(1).ToList();
            var reclaim = dups.Sum(d => d.SizeBytes);

            totalReclaim += reclaim;
            dupCount += dups.Count;
            groups.Add(new DuplicateGroupInfo(kv.Key, keep, dups, reclaim));
        }

        var sortedGroups = groups
            .OrderByDescending(g => g.ReclaimableBytes)
            .ThenByDescending(g => g.Keep.CreatedAt)
            .ToList();

        return new DuplicateScanResponse(sortedGroups.Count, dupCount, totalReclaim, sortedGroups);
    }

    private static bool HasCustomUserNote(BackupEntryInfo e)
    {
        if (string.IsNullOrWhiteSpace(e.Note)) return false;
        return !e.Note.Equals("回档前自动快照", StringComparison.Ordinal) &&
               !e.Note.Equals("工具定时自动备份", StringComparison.Ordinal) &&
               !e.Note.Equals("游戏退出自动备份", StringComparison.Ordinal);
    }

    private static int GetKeepPriority(BackupEntryInfo e)
    {
        if (e.Source == "primary" && e.Kind == "manual") return 5;
        if (e.Source == "legacy_manual" && e.Kind == "manual") return 4;
        if (e.Source == "auto") return 3;
        if (e.Kind == "auto_tool") return 2;
        return 1; // pre_rollback
    }

    public string? GetOrComputeFingerprint(BackupEntryInfo entry)
    {
        try
        {
            if (entry.Format == "incremental" && !string.IsNullOrWhiteSpace(entry.SnapshotId))
            {
                return _casStore.LoadManifest(entry.SnapshotId)?.ContentFingerprint;
            }
            if (entry.Format == "zip")
            {
                var fi = new FileInfo(entry.FullPath);
                if (!fi.Exists) return null;
                if (_fpCache.TryGetValue(entry.FullPath, out var cached) &&
                    cached.LastWriteUtc == fi.LastWriteTimeUtc &&
                    cached.Length == fi.Length)
                {
                    return cached.Fingerprint;
                }

                var fp = ComputeZipFingerprint(entry.FullPath);
                if (fp != null)
                {
                    _fpCache[entry.FullPath] = new CachedFingerprint(fi.LastWriteTimeUtc, fi.Length, fp);
                }
                return fp;
            }
            else
            {
                return ComputeFolderFingerprint(entry.FullPath);
            }
        }
        catch
        {
            return null;
        }
    }

    public static bool TryGetZipEntryChecksums(string zipPath, out List<(string NormPath, long Length, uint Crc32)> entries)
    {
        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return TryReadZipCentralDirectory(fs, out entries);
        }
        catch
        {
            entries = new List<(string NormPath, long Length, uint Crc32)>();
            return false;
        }
    }

    public static uint ComputeStreamCrc32Public(Stream stream) => ComputeStreamCrc32(stream);

    public static string? ComputeZipFingerprint(string zipPath)
    {
        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (!TryReadZipCentralDirectory(fs, out var entries))
            {
                return ComputeZipFingerprintFallback(fs);
            }

            return HashCanonicalEntries(entries);
        }
        catch
        {
            return null;
        }
    }

    public static string? ComputeFolderFingerprint(string dirPath)
    {
        try
        {
            if (!Directory.Exists(dirPath)) return null;
            var entries = new List<(string NormPath, long Length, uint Crc32)>();

            foreach (var file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(dirPath, file).Replace('\\', '/').TrimStart('/');
                if (ShouldIgnoreForFingerprint(rel)) continue;

                var fi = new FileInfo(file);
                var crc = ComputeFileCrc32(file);
                entries.Add((rel, fi.Length, crc));
            }

            return HashCanonicalEntries(entries);
        }
        catch
        {
            return null;
        }
    }

    private static bool ShouldIgnoreForFingerprint(string normPath)
    {
        if (string.IsNullOrEmpty(normPath) || normPath.EndsWith('/')) return true;
        if (normPath.Equals(".gtnh-backup-meta.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (normPath.Equals(".serverutilities-backup.properties", StringComparison.OrdinalIgnoreCase)) return true;
        var fileName = Path.GetFileName(normPath);
        return fileName.Equals("session.lock", StringComparison.OrdinalIgnoreCase);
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

    private static string? ComputeZipFingerprintFallback(FileStream fs)
    {
        fs.Position = 0;
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true);
        var entries = new List<(string NormPath, long Length, uint Crc32)>();
        foreach (var e in zip.Entries)
        {
            var norm = e.FullName.Replace('\\', '/').TrimStart('/');
            if (ShouldIgnoreForFingerprint(norm)) continue;
            using var s = e.Open();
            var crc = ComputeStreamCrc32(s);
            entries.Add((norm, e.Length, crc));
        }
        return HashCanonicalEntries(entries);
    }

    private static bool TryReadZipCentralDirectory(FileStream fs, out List<(string NormPath, long Length, uint Crc32)> entries)
    {
        entries = new List<(string NormPath, long Length, uint Crc32)>();
        var fileLen = fs.Length;
        if (fileLen < 22) return false;

        var tailLen = (int)Math.Min(fileLen, 65557);
        var tail = new byte[tailLen];
        fs.Position = fileLen - tailLen;
        ReadExactStream(fs, tail);

        int eocdIdx = -1;
        for (int i = tailLen - 22; i >= 0; i--)
        {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
            {
                var commentLen = BitConverter.ToUInt16(tail, i + 20);
                if (i + 22 + commentLen == tailLen)
                {
                    eocdIdx = i;
                    break;
                }
            }
        }
        if (eocdIdx < 0) return false;

        ulong totalEntries = BitConverter.ToUInt16(tail, eocdIdx + 10);
        ulong cdOffset = BitConverter.ToUInt32(tail, eocdIdx + 16);

        if (totalEntries == 0xFFFF || cdOffset == 0xFFFFFFFF)
        {
            var locatorPos = (fileLen - tailLen + eocdIdx) - 20;
            if (locatorPos < 0) return false;
            var locBuf = new byte[20];
            fs.Position = locatorPos;
            ReadExactStream(fs, locBuf);
            if (BitConverter.ToUInt32(locBuf, 0) != 0x07064B50) return false;
            var zip64EocdOffset = (long)BitConverter.ToUInt64(locBuf, 8);
            if (zip64EocdOffset < 0 || zip64EocdOffset + 56 > fileLen) return false;

            var z64Buf = new byte[56];
            fs.Position = zip64EocdOffset;
            ReadExactStream(fs, z64Buf);
            if (BitConverter.ToUInt32(z64Buf, 0) != 0x06064B50) return false;
            totalEntries = BitConverter.ToUInt64(z64Buf, 32);
            cdOffset = BitConverter.ToUInt64(z64Buf, 48);
        }

        if (cdOffset > (ulong)fileLen || totalEntries > 5_000_000) return false;

        fs.Position = (long)cdOffset;
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

        for (ulong i = 0; i < totalEntries; i++)
        {
            if (br.ReadUInt32() != 0x02014B50) return false;
            br.ReadUInt16(); // versionMadeBy
            br.ReadUInt16(); // versionNeeded
            var flags = br.ReadUInt16();
            br.ReadUInt16(); // compression
            br.ReadUInt16(); // modTime
            br.ReadUInt16(); // modDate
            var crc32 = br.ReadUInt32();
            var compSize32 = br.ReadUInt32();
            var uncompSize32 = br.ReadUInt32();
            var nameLen = br.ReadUInt16();
            var extraLen = br.ReadUInt16();
            var commentLen = br.ReadUInt16();
            br.ReadUInt16(); // diskStart
            br.ReadUInt16(); // internalAttr
            br.ReadUInt32(); // externalAttr
            br.ReadUInt32(); // localHeaderOffset

            var nameBytes = br.ReadBytes(nameLen);
            var extraBytes = extraLen > 0 ? br.ReadBytes(extraLen) : Array.Empty<byte>();
            if (commentLen > 0) fs.Position += commentLen;

            var name = Encoding.UTF8.GetString(nameBytes);
            var norm = name.Replace('\\', '/').TrimStart('/');
            if (ShouldIgnoreForFingerprint(norm)) continue;

            long uncompSize = uncompSize32;
            if (uncompSize32 == 0xFFFFFFFF && extraBytes.Length >= 4)
            {
                uncompSize = TryReadZip64UncompressedSize(extraBytes, compSize32);
                if (uncompSize < 0) return false;
            }

            entries.Add((norm, uncompSize, crc32));
        }

        return true;
    }

    private static long TryReadZip64UncompressedSize(byte[] extra, uint compSize32)
    {
        var pos = 0;
        while (pos + 4 <= extra.Length)
        {
            var tag = BitConverter.ToUInt16(extra, pos);
            var size = BitConverter.ToUInt16(extra, pos + 2);
            pos += 4;
            if (tag == 0x0001 && pos + size <= extra.Length && size >= 8)
            {
                return (long)BitConverter.ToUInt64(extra, pos);
            }
            pos += size;
        }
        return -1;
    }

    private static void ReadExactStream(Stream s, byte[] buf)
    {
        var off = 0;
        while (off < buf.Length)
        {
            var n = s.Read(buf, off, buf.Length - off);
            if (n <= 0) throw new EndOfStreamException();
            off += n;
        }
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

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

    private static uint ComputeFileCrc32(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return ComputeStreamCrc32(fs);
    }

    private static uint ComputeStreamCrc32(Stream stream)
    {
        var buf = new byte[65536];
        uint crc = 0xFFFFFFFFu;
        int read;
        while ((read = stream.Read(buf, 0, buf.Length)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                crc = (crc >> 8) ^ Crc32Table[(crc ^ buf[i]) & 0xFF];
            }
        }
        return crc ^ 0xFFFFFFFFu;
    }
}
