using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GtnhBackupManager;

public sealed record ChecksumRecord(
    string Sha256,
    long Length,
    long LastWriteUtcTicks,
    DateTimeOffset VerifiedAt,
    string Status,
    string? Error
);

public sealed record BackupIntegrityItem(
    string BackupId,
    string Name,
    string RelativePath,
    string Format,
    string Status,
    string? Sha256,
    string? Error,
    bool CanAutoRepair,
    DateTimeOffset CheckedAt
);

public sealed record IntegrityReport(
    DateTimeOffset? LastCheckedAt,
    int TotalBackups,
    int HealthyCount,
    int CorruptedCount,
    int RepairableCount,
    List<BackupIntegrityItem> Items
);

public sealed record IntegrityStatusResponse(
    IntegrityCheckConfig Config,
    bool IsRunning,
    IntegrityReport? LastReport
);

/// <summary>
/// Provides full ZIP CRC32/SHA-256 verification, CAS deep verification,
/// auto-repair coordination, and periodic background integrity checks.
/// </summary>
public sealed class IntegrityCheckService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _gtnhRoot;
    private readonly BackupScanner _scanner;
    private readonly Func<bool> _hasActiveBackupJob;
    private readonly string _checksumsPath;
    private readonly string _reportPath;
    private readonly object _fileLock = new();
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _cts = new();

    private IntegrityCheckConfig _config;
    private IntegrityReport? _lastReport;
    private volatile bool _isRunning;
    private Action<IntegrityCheckConfig>? _onConfigPersisted;

    public IntegrityCheckService(
        string gtnhRoot,
        BackupScanner scanner,
        Func<bool> hasActiveBackupJob,
        IntegrityCheckConfig? initialConfig = null,
        Action<IntegrityCheckConfig>? onConfigPersisted = null)
    {
        _gtnhRoot = Path.GetFullPath(gtnhRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _scanner = scanner;
        _hasActiveBackupJob = hasActiveBackupJob;
        _onConfigPersisted = onConfigPersisted;

        var storeDir = _scanner.CasStore.StoreRoot;
        _checksumsPath = Path.Combine(storeDir, "checksums.json");
        _reportPath = Path.Combine(storeDir, "integrity-report.json");
        _config = SanitizeConfig(initialConfig ?? new IntegrityCheckConfig(true, 24, null));
        _lastReport = LoadReport();

        StartPeriodicLoop();
    }

    public IntegrityStatusResponse GetStatus()
    {
        lock (_stateLock)
        {
            return new IntegrityStatusResponse(_config, _isRunning, _lastReport);
        }
    }

    public IntegrityCheckConfig UpdateConfig(IntegrityCheckConfig incoming)
    {
        var clean = SanitizeConfig(incoming);
        lock (_stateLock)
        {
            _config = clean with { LastCheckAt = _config.LastCheckAt ?? clean.LastCheckAt };
            clean = _config;
        }
        _onConfigPersisted?.Invoke(clean);
        return clean;
    }

    public List<BackupEntryInfo> EnrichWithIntegrityStatus(List<BackupEntryInfo> backups)
    {
        var checksums = LoadChecksums();
        var reportById = new Dictionary<string, BackupIntegrityItem>(StringComparer.Ordinal);
        lock (_stateLock)
        {
            if (_lastReport?.Items != null)
            {
                foreach (var item in _lastReport.Items)
                {
                    reportById[item.BackupId] = item;
                }
            }
        }

        var result = new List<BackupEntryInfo>(backups.Count);
        foreach (var b in backups)
        {
            string? status = null;
            if (reportById.TryGetValue(b.Id, out var repItem))
            {
                status = repItem.Status;
            }
            else
            {
                var key = NormalizeKey(b.RelativePath);
                if (checksums.TryGetValue(key, out var rec))
                {
                    status = rec.Status;
                }
            }
            result.Add(status != null ? b with { IntegrityStatus = status } : b);
        }
        return result;
    }

    public string RecordZipSha256(string zipFullPath, string relativePath)
    {
        var fi = new FileInfo(zipFullPath);
        var sha = ComputeFileSha256(zipFullPath);
        var key = NormalizeKey(relativePath);
        lock (_fileLock)
        {
            var dict = LoadChecksumsInternal();
            dict[key] = new ChecksumRecord(sha, fi.Length, fi.LastWriteTimeUtc.Ticks, DateTimeOffset.Now, "ok", null);
            SaveChecksumsInternal(dict);
        }
        return sha;
    }

    public static void VerifyZipEntriesAndLevelDat(string zipPath, string? expectedWorldName = null)
    {
        var expectedByPath = new Dictionary<string, (long Length, uint Crc32)>(StringComparer.OrdinalIgnoreCase);
        if (BackupScanner.TryGetZipEntryChecksums(zipPath, out var cdEntries))
        {
            foreach (var (normPath, len, crc) in cdEntries)
            {
                expectedByPath[normPath] = (len, crc);
            }
        }

        using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        bool foundValidLevel = false;

        foreach (var entry in zip.Entries)
        {
            var norm = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(norm) || norm.EndsWith('/')) continue;

            bool isLevelDat = norm.Equals("level.dat", StringComparison.OrdinalIgnoreCase) ||
                              norm.EndsWith("/level.dat", StringComparison.OrdinalIgnoreCase);

            uint actualCrc;
            long actualLen;

            if (isLevelDat && !norm.StartsWith("saves/NEI/", StringComparison.OrdinalIgnoreCase))
            {
                using var ms = new MemoryStream();
                using (var es = entry.Open())
                {
                    es.CopyTo(ms);
                }
                actualLen = ms.Length;
                ms.Position = 0;
                actualCrc = BackupScanner.ComputeStreamCrc32Public(ms);
                ms.Position = 0;

                if (NbtLevelReader.IsValidLevelDat(ms))
                {
                    if (expectedWorldName == null ||
                        norm.Equals($"saves/{expectedWorldName}/level.dat", StringComparison.OrdinalIgnoreCase) ||
                        norm.Equals($"{expectedWorldName}/level.dat", StringComparison.OrdinalIgnoreCase) ||
                        norm.Equals("level.dat", StringComparison.OrdinalIgnoreCase))
                    {
                        foundValidLevel = true;
                    }
                }
            }
            else
            {
                using var es = entry.Open();
                (actualLen, actualCrc) = MeasureAndCrc32Stream(es);
            }

            if (actualLen != entry.Length)
            {
                throw new InvalidDataException($"ZIP 条目体积不匹配：{norm}（预期 {entry.Length}，实际 {actualLen}）");
            }

            if (expectedByPath.TryGetValue(norm, out var expected) && expected.Crc32 != actualCrc)
            {
                throw new InvalidDataException($"ZIP 条目 CRC32 校验失败（文件已损坏）：{norm}（预期 {expected.Crc32:x8}，实际 {actualCrc:x8}）");
            }
        }

        if (!foundValidLevel)
        {
            throw new InvalidDataException("ZIP 校验失败：未找到有效的 level.dat");
        }
    }

    private static (long Length, uint Crc32) MeasureAndCrc32Stream(Stream stream)
    {
        var table = Crc32Table;
        var buf = new byte[65536];
        uint crc = 0xFFFFFFFFu;
        long total = 0;
        int read;
        while ((read = stream.Read(buf, 0, buf.Length)) > 0)
        {
            total += read;
            for (var i = 0; i < read; i++)
            {
                crc = (crc >> 8) ^ table[(crc ^ buf[i]) & 0xFF];
            }
        }
        return (total, crc ^ 0xFFFFFFFFu);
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

    public BackupIntegrityItem VerifySingleBackup(BackupEntryInfo entry)
    {
        var now = DateTimeOffset.Now;
        var key = NormalizeKey(entry.RelativePath);

        if (entry.Format == "incremental" && !string.IsNullOrWhiteSpace(entry.SnapshotId))
        {
            var res = _scanner.CasStore.VerifySnapshot(entry.SnapshotId, deepHashCheck: true);
            if (res.IsHealthy)
            {
                SaveChecksumStatus(key, new ChecksumRecord(entry.SnapshotId, entry.SizeBytes, entry.CreatedAt.UtcTicks, now, "ok", null));
                return new BackupIntegrityItem(entry.Id, entry.Name, entry.RelativePath, entry.Format, "ok", null, null, false, now);
            }

            var firstErr = res.CorruptedItems.FirstOrDefault();
            var errMsg = firstErr != null
                ? $"发现 {res.MissingOrCorruptedCount} 处损坏/缺失（如 {firstErr.RelPath}: {firstErr.Reason}）"
                : "增量快照校验失败";
            var canRepair = res.CorruptedItems.Any(c => !string.IsNullOrWhiteSpace(c.ExpectedSha256));
            SaveChecksumStatus(key, new ChecksumRecord(entry.SnapshotId, entry.SizeBytes, entry.CreatedAt.UtcTicks, now, "corrupted", errMsg));
            return new BackupIntegrityItem(entry.Id, entry.Name, entry.RelativePath, entry.Format, "corrupted", null, errMsg, canRepair, now);
        }

        if (entry.Format == "zip")
        {
            if (!File.Exists(entry.FullPath))
            {
                return new BackupIntegrityItem(entry.Id, entry.Name, entry.RelativePath, entry.Format, "corrupted", null, "ZIP 文件不存在", false, now);
            }

            try
            {
                var fi = new FileInfo(entry.FullPath);
                var actualSha = ComputeFileSha256(entry.FullPath);
                var recorded = TryGetChecksum(key);
                if (recorded != null &&
                    !string.IsNullOrWhiteSpace(recorded.Sha256) &&
                    !string.Equals(recorded.Sha256, actualSha, StringComparison.OrdinalIgnoreCase))
                {
                    var err = $"SHA-256 校验不匹配（预期 {recorded.Sha256[..12]}，实际 {actualSha[..12]}）";
                    SaveChecksumStatus(key, new ChecksumRecord(recorded.Sha256, fi.Length, fi.LastWriteTimeUtc.Ticks, now, "corrupted", err));
                    return new BackupIntegrityItem(entry.Id, entry.Name, entry.RelativePath, entry.Format, "corrupted", actualSha, err, false, now);
                }

                VerifyZipEntriesAndLevelDat(entry.FullPath, entry.WorldName);

                SaveChecksumStatus(key, new ChecksumRecord(actualSha, fi.Length, fi.LastWriteTimeUtc.Ticks, now, "ok", null));
                return new BackupIntegrityItem(entry.Id, entry.Name, entry.RelativePath, entry.Format, "ok", actualSha, null, false, now);
            }
            catch (Exception ex)
            {
                var err = $"ZIP 完整性校验失败：{ex.Message}";
                SaveChecksumStatus(key, new ChecksumRecord(string.Empty, entry.SizeBytes, 0, now, "corrupted", err));
                return new BackupIntegrityItem(entry.Id, entry.Name, entry.RelativePath, entry.Format, "corrupted", null, err, false, now);
            }
        }

        // Folder backup
        if (!Directory.Exists(entry.FullPath))
        {
            return new BackupIntegrityItem(entry.Id, entry.Name, entry.RelativePath, entry.Format, "corrupted", null, "备份文件夹不存在", false, now);
        }

        try
        {
            var levelPath = entry.Layout switch
            {
                "full" => Path.Combine(entry.FullPath, "saves", entry.WorldName, "level.dat"),
                "world_only_nested" => Path.Combine(entry.FullPath, entry.WorldName, "level.dat"),
                _ => Path.Combine(entry.FullPath, "level.dat")
            };
            if (!NbtLevelReader.IsValidLevelDat(levelPath))
            {
                var err = "文件夹备份中的 level.dat 缺失或损坏";
                SaveChecksumStatus(key, new ChecksumRecord(string.Empty, entry.SizeBytes, 0, now, "corrupted", err));
                return new BackupIntegrityItem(entry.Id, entry.Name, entry.RelativePath, entry.Format, "corrupted", null, err, false, now);
            }
            SaveChecksumStatus(key, new ChecksumRecord(string.Empty, entry.SizeBytes, 0, now, "ok", null));
            return new BackupIntegrityItem(entry.Id, entry.Name, entry.RelativePath, entry.Format, "ok", null, null, false, now);
        }
        catch (Exception ex)
        {
            var err = $"文件夹校验异常：{ex.Message}";
            SaveChecksumStatus(key, new ChecksumRecord(string.Empty, entry.SizeBytes, 0, now, "corrupted", err));
            return new BackupIntegrityItem(entry.Id, entry.Name, entry.RelativePath, entry.Format, "corrupted", null, err, false, now);
        }
    }

    public Task<IntegrityReport> VerifyAllBackupsAsync()
    {
        return Task.Run(() =>
        {
            _isRunning = true;
            try
            {
                var backups = _scanner.ScanBackups();
                var items = new List<BackupIntegrityItem>(backups.Count);
                foreach (var b in backups)
                {
                    if (_cts.IsCancellationRequested) break;
                    items.Add(VerifySingleBackup(b));
                }

                var now = DateTimeOffset.Now;
                var report = new IntegrityReport(
                    LastCheckedAt: now,
                    TotalBackups: items.Count,
                    HealthyCount: items.Count(i => i.Status == "ok"),
                    CorruptedCount: items.Count(i => i.Status != "ok"),
                    RepairableCount: items.Count(i => i.CanAutoRepair),
                    Items: items
                );

                lock (_stateLock)
                {
                    _lastReport = report;
                    _config = _config with { LastCheckAt = now };
                }
                SaveReport(report);
                _onConfigPersisted?.Invoke(_config);
                return report;
            }
            finally
            {
                _isRunning = false;
            }
        });
    }

    public CasRepairResponse TryAutoRepair(string backupId)
    {
        var backups = _scanner.ScanBackups();
        var target = backups.FirstOrDefault(b => b.Id == backupId);
        if (target == null)
        {
            return new CasRepairResponse(false, 0, 1, new List<string> { "未找到指定备份" });
        }
        if (target.Format != "incremental" || string.IsNullOrWhiteSpace(target.SnapshotId))
        {
            return new CasRepairResponse(false, 0, 1, new List<string> { "当前仅支持对 CAS 增量快照缺失/损坏的数据块进行自动修复" });
        }

        var verify = _scanner.CasStore.VerifySnapshot(target.SnapshotId, deepHashCheck: true);
        if (verify.IsHealthy)
        {
            VerifySingleBackup(target);
            return new CasRepairResponse(true, 0, 0, new List<string> { "该增量快照完整无损，无需修复" });
        }

        var repair = _scanner.CasStore.TryRepairMissingBlobs(verify.CorruptedItems, backups, _gtnhRoot);
        VerifySingleBackup(target);
        return repair;
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    private void StartPeriodicLoop()
    {
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(10), _cts.Token);
                    IntegrityCheckConfig cfg;
                    lock (_stateLock) cfg = _config;
                    if (!cfg.Enabled || _isRunning || _hasActiveBackupJob()) continue;

                    var due = !cfg.LastCheckAt.HasValue ||
                              (DateTimeOffset.Now - cfg.LastCheckAt.Value) >= TimeSpan.FromHours(cfg.IntervalHours);
                    if (due)
                    {
                        await VerifyAllBackupsAsync();
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch { }
            }
        });
    }

    private ChecksumRecord? TryGetChecksum(string key)
    {
        lock (_fileLock)
        {
            var dict = LoadChecksumsInternal();
            return dict.TryGetValue(key, out var rec) ? rec : null;
        }
    }

    private void SaveChecksumStatus(string key, ChecksumRecord rec)
    {
        lock (_fileLock)
        {
            var dict = LoadChecksumsInternal();
            dict[key] = rec;
            SaveChecksumsInternal(dict);
        }
    }

    private Dictionary<string, ChecksumRecord> LoadChecksums()
    {
        lock (_fileLock) return LoadChecksumsInternal();
    }

    private Dictionary<string, ChecksumRecord> LoadChecksumsInternal()
    {
        if (!File.Exists(_checksumsPath)) return new Dictionary<string, ChecksumRecord>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, ChecksumRecord>>(File.ReadAllText(_checksumsPath, Encoding.UTF8), JsonOpts);
            return parsed != null
                ? new Dictionary<string, ChecksumRecord>(parsed, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, ChecksumRecord>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, ChecksumRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveChecksumsInternal(Dictionary<string, ChecksumRecord> dict)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_checksumsPath)!);
            var tmp = _checksumsPath + $".tmp_{Guid.NewGuid():N}";
            File.WriteAllText(tmp, JsonSerializer.Serialize(dict, JsonOpts), Encoding.UTF8);
            File.Move(tmp, _checksumsPath, overwrite: true);
        }
        catch { }
    }

    private IntegrityReport? LoadReport()
    {
        if (!File.Exists(_reportPath)) return null;
        try
        {
            return JsonSerializer.Deserialize<IntegrityReport>(File.ReadAllText(_reportPath, Encoding.UTF8), JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private void SaveReport(IntegrityReport report)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_reportPath)!);
            var tmp = _reportPath + $".tmp_{Guid.NewGuid():N}";
            File.WriteAllText(tmp, JsonSerializer.Serialize(report, JsonOpts), Encoding.UTF8);
            File.Move(tmp, _reportPath, overwrite: true);
        }
        catch { }
    }

    private static string NormalizeKey(string relativePath) =>
        relativePath.Replace('/', '\\').ToLowerInvariant();

    private static IntegrityCheckConfig SanitizeConfig(IntegrityCheckConfig cfg)
    {
        var hours = Math.Clamp(cfg.IntervalHours <= 0 ? 24 : cfg.IntervalHours, 1, 720);
        return new IntegrityCheckConfig(cfg.Enabled, hours, cfg.LastCheckAt);
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
    }
}
