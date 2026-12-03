using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace GtnhBackupManager;

public sealed class BackupService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly char[] InvalidFileChars = Path.GetInvalidFileNameChars()
        .Concat(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' })
        .Distinct()
        .ToArray();

    private readonly string _gtnhRoot;
    private readonly string _primaryBackupDir;
    private readonly string _autoBackupDir;
    private readonly string _simpleBackupsDir;
    private readonly string _altBackupDir;
    private readonly string _legacyManualDir;
    private readonly string _legacyChineseBackupDir;
    private readonly string _restoreTmpRoot;
    private readonly GameGuard _gameGuard;
    private readonly BackupScanner _scanner;

    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly ConcurrentDictionary<string, JobState> _jobs = new(StringComparer.Ordinal);
    private volatile string? _activeJobId;
    private IntegrityCheckService? _integrityService;
    private volatile string? _lastRecoveryNotice;

    public sealed record FileConsistencyStamp(long Length, long LastWriteUtcTicks);

    public sealed record RestoreJournalMove(string LiveDir, string TempDir);

    public sealed class RestoreJournal
    {
        public int JournalVersion { get; set; } = 1;
        public string JobId { get; set; } = string.Empty;
        public string WorldName { get; set; } = string.Empty;
        public string State { get; set; } = "staging"; // staging | swapping | committed
        public string StageDir { get; set; } = string.Empty;
        public string SwapDir { get; set; } = string.Empty;
        public List<RestoreJournalMove> MovedOld { get; set; } = new();
        public List<RestoreJournalMove> MovedNew { get; set; } = new();
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    }

    public string? LastRecoveryNotice => _lastRecoveryNotice;

    public void SetIntegrityService(IntegrityCheckService integrityService)
    {
        _integrityService = integrityService;
    }

    private string RestoreJournalPath => Path.Combine(_restoreTmpRoot, "restore-journal.json");

    public BackupService(string gtnhRoot, GameGuard gameGuard, BackupScanner scanner, string? primaryBackupDir = null)
    {
        _gtnhRoot = Path.GetFullPath(gtnhRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _primaryBackupDir = BackupScanner.ResolvePrimaryBackupDir(_gtnhRoot, primaryBackupDir);
        _autoBackupDir = Path.Combine(_gtnhRoot, "backups");
        _simpleBackupsDir = Path.Combine(_gtnhRoot, "simplebackups");
        _altBackupDir = Path.Combine(_gtnhRoot, "backup");
        _legacyManualDir = Path.Combine(_gtnhRoot, "backups_manual");
        _legacyChineseBackupDir = Path.Combine(_gtnhRoot, "备份存档");
        _restoreTmpRoot = Path.Combine(_gtnhRoot, ".mc_restore_tmp");
        _gameGuard = gameGuard;
        _scanner = scanner;
    }

    public (bool Recovered, string? Notice) RecoverIncompleteRestoreIfAny()
    {
        var journalPath = RestoreJournalPath;
        if (!File.Exists(journalPath))
        {
            return (false, null);
        }

        try
        {
            var json = File.ReadAllText(journalPath, Encoding.UTF8);
            var journal = JsonSerializer.Deserialize<RestoreJournal>(json, JsonOpts);
            if (journal == null)
            {
                return (false, null);
            }

            if (string.Equals(journal.State, "committed", StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(journalPath);
                return (false, null);
            }

            if (!string.Equals(journal.State, "swapping", StringComparison.OrdinalIgnoreCase))
            {
                // Failed before live directories were touched (staging only)
                TryDeleteFile(journalPath);
                return (false, null);
            }

            var logs = new List<string>();
            var movedNew = journal.MovedNew.Select(m => (m.LiveDir, m.TempDir)).ToList();
            var movedOld = journal.MovedOld.Select(m => (m.LiveDir, m.TempDir)).ToList();
            RollbackSwap(movedNew, movedOld, msg => logs.Add(msg));

            var restoredLevelDat = Path.Combine(_gtnhRoot, "saves", journal.WorldName, "level.dat");
            var levelValid = NbtLevelReader.IsValidLevelDat(restoredLevelDat);
            var hasRollbackFailure = logs.Any(l => l.Contains("失败", StringComparison.Ordinal));

            if (!hasRollbackFailure && (movedOld.Count == 0 || levelValid))
            {
                TryDeleteFile(journalPath);
                if (!string.IsNullOrEmpty(journal.StageDir)) TryDeleteDirectory(journal.StageDir);
                if (!string.IsNullOrEmpty(journal.SwapDir)) TryDeleteDirectory(journal.SwapDir);
                TryDeleteEmptyDirectory(_restoreTmpRoot);

                var notice = $"检测到上次对「{journal.WorldName}」的回档在切换中途意外中断，已自动从安全日志还原原始存档目录。";
                _lastRecoveryNotice = notice;
                return (true, notice);
            }

            var warn = $"检测到上次对「{journal.WorldName}」的回档异常中断，已尝试自动恢复但存在未完成项，原始备份保留在 {journal.SwapDir}（{string.Join("；", logs)}）";
            _lastRecoveryNotice = warn;
            return (false, warn);
        }
        catch (Exception ex)
        {
            var err = $"读取上次中断的回档恢复日志失败：{ex.Message}，已保留 {_restoreTmpRoot} 防止数据丢失";
            _lastRecoveryNotice = err;
            return (false, err);
        }
    }

    public void CleanupStaleTemps()
    {
        RecoverIncompleteRestoreIfAny();

        if (Directory.Exists(_primaryBackupDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(_primaryBackupDir))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectory(dir);
                }
            }

            foreach (var file in Directory.EnumerateFiles(_primaryBackupDir))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith(".tmp_", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(file);
                }
            }
        }

        // Never delete _restoreTmpRoot if an uncommitted restore-journal.json still exists!
        if (!File.Exists(RestoreJournalPath))
        {
            foreach (var staleDir in new[] { _restoreTmpRoot, Path.Combine(_gtnhRoot, ".gtnh_restore_tmp") })
            {
                if (Directory.Exists(staleDir))
                {
                    TryDeleteDirectory(staleDir);
                }
            }
        }

        _scanner.CasStore.CleanupStaleTemps();
    }

    public JobState? GetActiveJob()
    {
        var id = _activeJobId;
        if (id == null) return null;
        return _jobs.TryGetValue(id, out var job) ? job.Clone() : null;
    }

    public JobState? GetJob(string id)
    {
        return _jobs.TryGetValue(id, out var job) ? job.Clone() : null;
    }

    public bool HasActiveJob() => _activeJobId != null;

    public (bool Started, string? JobId, string? Error) StartBackup(CreateBackupRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.WorldName) ||
            req.WorldName.IndexOfAny(InvalidFileChars) >= 0 ||
            req.WorldName.Equals("NEI", StringComparison.OrdinalIgnoreCase) ||
            req.WorldName.StartsWith('.'))
        {
            return (false, null, "无效的存档名称");
        }

        var status = _gameGuard.Check(forceRefresh: true);
        if (status.IsRunning)
        {
            return (false, null, status.Summary);
        }

        var worldDir = Path.Combine(_gtnhRoot, "saves", req.WorldName);
        var levelDat = Path.Combine(worldDir, "level.dat");
        if (!Directory.Exists(worldDir) || !NbtLevelReader.IsValidLevelDat(levelDat))
        {
            return (false, null, $"存档 saves/{req.WorldName}/level.dat 不存在或已损坏");
        }

        if (!_opLock.Wait(0))
        {
            return (false, null, "当前有正在执行的备份或回档任务，请稍候");
        }

        var format = req.Format?.ToLowerInvariant() switch
        {
            "folder" => "folder",
            "incremental" => "incremental",
            _ => "zip"
        };
        var dupPolicy = string.Equals(req.DuplicatePolicy, "keep_both", StringComparison.OrdinalIgnoreCase) ? "keep_both" : "overwrite";
        var job = CreateJob("backup", "准备备份", $"正在准备备份存档「{req.WorldName}」...");

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteBackupJobAsync(job, req.WorldName, req.Note, format, dupPolicy);
            }
            finally
            {
                _activeJobId = null;
                _opLock.Release();
            }
        });

        return (true, job.Id, null);
    }

    public (bool Started, string? JobId, string? Error) StartRestore(RestoreBackupRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.BackupId))
        {
            return (false, null, "未指定备份 ID");
        }

        var status = _gameGuard.Check(forceRefresh: true);
        if (status.IsRunning && !req.AutoCloseGame)
        {
            return (false, null, status.Summary);
        }

        var backup = _scanner.TryGetBackup(req.BackupId);
        if (backup == null)
        {
            _scanner.ScanBackups();
            backup = _scanner.TryGetBackup(req.BackupId);
        }
        if (backup == null || (!File.Exists(backup.FullPath) && !Directory.Exists(backup.FullPath)))
        {
            return (false, null, "找不到指定的备份，请刷新列表后重试");
        }

        if (string.IsNullOrWhiteSpace(backup.WorldName) ||
            backup.WorldName.IndexOfAny(InvalidFileChars) >= 0 ||
            backup.WorldName.Equals("NEI", StringComparison.OrdinalIgnoreCase) ||
            backup.WorldName.StartsWith('.'))
        {
            return (false, null, "备份中的世界名称非法，已中止");
        }

        if (!_opLock.Wait(0))
        {
            return (false, null, "当前有正在执行的备份或回档任务，请稍候");
        }

        var effectiveMode = string.Equals(req.Mode, "world_only", StringComparison.OrdinalIgnoreCase) || backup.Layout != "full"
            ? "world_only"
            : "full";

        var autoCloseGame = req.AutoCloseGame;
        var allowForceKill = req.AllowForceKill;
        var job = CreateJob("restore", "准备回档", $"正在准备回档到「{backup.Name}」...");

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteRestoreJobAsync(job, backup, effectiveMode, autoCloseGame, allowForceKill);
            }
            finally
            {
                _activeJobId = null;
                _opLock.Release();
            }
        });

        return (true, job.Id, null);
    }

    public (bool Ok, string? Error) DeleteBackup(string backupId)
    {
        var status = _gameGuard.Check(forceRefresh: true);
        if (status.IsRunning)
        {
            return (false, status.Summary);
        }

        if (!_opLock.Wait(0))
        {
            return (false, "当前有正在执行的任务，请稍后再试");
        }

        try
        {
            var entry = _scanner.TryGetBackup(backupId);
            if (entry == null)
            {
                _scanner.ScanBackups();
                entry = _scanner.TryGetBackup(backupId);
            }
            if (entry == null)
            {
                return (false, "未找到要删除的备份");
            }

            if (entry.Format == "incremental" && !string.IsNullOrWhiteSpace(entry.SnapshotId))
            {
                var gcRes = _scanner.CasStore.DeleteSnapshotWithGc(entry.SnapshotId);
                if (!gcRes.Ok)
                {
                    return (false, gcRes.Warning ?? "删除增量快照失败");
                }
            }
            else
            {
                var full = Path.GetFullPath(entry.FullPath);
                if (!IsSafeDeletableBackupPath(full))
                {
                    return (false, "安全校验失败：只能删除备份目录内的备份条目");
                }

                if (File.Exists(full))
                {
                    File.Delete(full);
                }
                else if (Directory.Exists(full))
                {
                    Directory.Delete(full, recursive: true);
                }
            }

            _scanner.RemoveNoteForRelativePath(entry.RelativePath);
            _scanner.InvalidateCache();
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, $"删除失败：{ex.Message}");
        }
        finally
        {
            _opLock.Release();
        }
    }

    private bool IsSafeDeletableBackupPath(string fullPath)
    {
        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(parent)) return false;

        if (string.Equals(parent, _primaryBackupDir, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parent, _autoBackupDir, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parent, _simpleBackupsDir, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parent, _altBackupDir, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parent, _legacyManualDir, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parent, _legacyChineseBackupDir, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Allow depth-2 .zip files inside backups/<world>/*.zip, simplebackups/<world>/*.zip, backup/<world>/*.zip
        if (File.Exists(fullPath) && fullPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var grandParent = Path.GetDirectoryName(parent);
            if (!string.IsNullOrEmpty(grandParent) &&
                (string.Equals(grandParent, _autoBackupDir, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(grandParent, _simpleBackupsDir, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(grandParent, _altBackupDir, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    private JobState CreateJob(string type, string stage, string message)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var job = new JobState
        {
            Id = id,
            Type = type,
            Status = "running",
            Percent = 2,
            Stage = stage,
            Message = message,
            StartedAt = DateTimeOffset.Now
        };
        AppendLog(job, message);
        _jobs[id] = job;
        _activeJobId = id;
        return job;
    }

    private async Task ExecuteBackupJobAsync(JobState job, string worldName, string? note, string format, string duplicatePolicy)
    {
        try
        {
            Directory.CreateDirectory(_primaryBackupDir);

            // Re-verify game is still closed under lock.
            var status = _gameGuard.Check(forceRefresh: true);
            if (status.IsRunning)
            {
                FailJob(job, status.Summary);
                return;
            }

            UpdateProgress(job, 5, "收集文件", "正在扫描存档及相关联数据...");
            var items = CollectLiveFilesForWorld(worldName);
            if (items.Count == 0)
            {
                FailJob(job, $"未在 saves/{worldName} 中找到可备份的文件");
                return;
            }

            var totalBytes = items.Sum(i => i.Length);
            EnsureEnoughDiskSpace(_primaryBackupDir, (long)(totalBytes * 1.5) + 512L * 1024 * 1024);

            var resultPath = await Task.Run(() => CreateBackupArtifact(
                worldName,
                note,
                "manual",
                format,
                items,
                totalBytes,
                (pct, msg) => UpdateProgress(job, pct, "写入备份", msg),
                log => AppendLog(job, log)
            ));

            UpdateProgress(job, 92, "校验索引", "正在验证并刷新备份列表...");
            if (duplicatePolicy == "overwrite")
            {
                var newFp = format switch
                {
                    "folder" => BackupScanner.ComputeFolderFingerprint(resultPath),
                    "incremental" => _scanner.CasStore.LoadManifest(Path.GetFileNameWithoutExtension(resultPath))?.ContentFingerprint,
                    _ => BackupScanner.ComputeZipFingerprint(resultPath)
                };
                if (!string.IsNullOrEmpty(newFp))
                {
                    _scanner.InvalidateCache();
                    var existing = _scanner.ScanBackups();
                    foreach (var old in existing)
                    {
                        if (old.Source != "primary" || old.Kind == "pre_rollback") continue;
                        if (string.Equals(old.FullPath, resultPath, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!old.WorldName.Equals(worldName, StringComparison.OrdinalIgnoreCase)) continue;
                        var oldFp = _scanner.GetOrComputeFingerprint(old);
                        if (string.Equals(oldFp, newFp, StringComparison.Ordinal))
                        {
                            if (DeleteBackupEntryInternal(old))
                            {
                                _scanner.RemoveNoteForRelativePath(old.RelativePath);
                                AppendLog(job, $"检测到相同内容备份，已按「覆盖」策略替换旧备份：{old.Name}");
                            }
                        }
                    }
                }
            }

            _scanner.InvalidateCache();
            var entries = _scanner.ScanBackups();
            var matched = entries.FirstOrDefault(e => string.Equals(e.FullPath, resultPath, StringComparison.OrdinalIgnoreCase));
            job.ResultBackupId = matched?.Id;

            if (matched != null && !string.IsNullOrWhiteSpace(note))
            {
                _scanner.UpdateNote(matched.Id, note.Trim());
            }

            job.Status = "completed";
            job.Percent = 100;
            job.Stage = "备份完成";
            job.Message = $"备份成功：{Path.GetFileName(resultPath)}";
            job.FinishedAt = DateTimeOffset.Now;
            AppendLog(job, job.Message);
        }
        catch (Exception ex)
        {
            FailJob(job, $"备份失败：{ex.Message}");
        }
    }

    public RestorePreflightResponse EstimateRestorePreflight(string backupId, string mode = "full")
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        var backup = _scanner.TryGetBackup(backupId);
        if (backup == null)
        {
            _scanner.ScanBackups();
            backup = _scanner.TryGetBackup(backupId);
        }

        if (backup == null || (!File.Exists(backup.FullPath) && !Directory.Exists(backup.FullPath)))
        {
            errors.Add("找不到指定的备份文件或快照清单");
            return new RestorePreflightResponse(false, false, false, 0, 0, new List<RestorePreflightDriveInfo>(), errors, warnings);
        }

        bool depsOk = true;
        long uncompressedStageBytes = 0;

        try
        {
            if (backup.Format == "incremental" && !string.IsNullOrWhiteSpace(backup.SnapshotId))
            {
                var manifest = _scanner.CasStore.LoadManifest(backup.SnapshotId);
                if (manifest == null)
                {
                    depsOk = false;
                    errors.Add("增量快照清单无法读取或已损坏");
                }
                else
                {
                    uncompressedStageBytes = manifest.TotalRawBytes;
                    var verify = _scanner.CasStore.VerifySnapshot(backup.SnapshotId, deepHashCheck: false);
                    if (!verify.IsHealthy)
                    {
                        depsOk = false;
                        errors.Add($"增量快照缺失 {verify.MissingOrCorruptedCount} 个依赖内容块，请先执行完整性检查与修复");
                    }
                }
            }
            else if (backup.Format == "zip")
            {
                using var fs = new FileStream(backup.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name) && entry.FullName.EndsWith('/')) continue;
                    uncompressedStageBytes += Math.Max(0, entry.Length);
                }
            }
            else
            {
                uncompressedStageBytes = backup.SizeBytes;
            }
        }
        catch (Exception ex)
        {
            depsOk = false;
            errors.Add($"备份文件结构异常，无法读取：{ex.Message}");
        }

        long liveWorldBytes = 0;
        var liveWorldDir = Path.Combine(_gtnhRoot, "saves", backup.WorldName);
        if (Directory.Exists(liveWorldDir))
        {
            var liveItems = CollectLiveFilesForWorld(backup.WorldName);
            liveWorldBytes = liveItems.Sum(i => i.Length);
        }

        // Group required space by physical drive root so same-drive staging + pre-rollback are summed accurately!
        var reqByDrive = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var gameDrive = (Path.GetPathRoot(Path.GetFullPath(_gtnhRoot)) ?? "C:\\").ToUpperInvariant();
        var backupDrive = (Path.GetPathRoot(Path.GetFullPath(_primaryBackupDir)) ?? gameDrive).ToUpperInvariant();

        var stageRequired = uncompressedStageBytes + 256L * 1024 * 1024;
        var preRollbackRequired = liveWorldBytes > 0 ? (long)(liveWorldBytes * 1.1) + 128L * 1024 * 1024 : 0;

        reqByDrive[gameDrive] = stageRequired;
        reqByDrive[backupDrive] = reqByDrive.GetValueOrDefault(backupDrive) + preRollbackRequired;

        var driveChecks = new List<RestorePreflightDriveInfo>();
        bool diskOk = true;
        foreach (var kv in reqByDrive)
        {
            long free = 0;
            bool ok = true;
            try
            {
                var di = new DriveInfo(kv.Key);
                if (di.IsReady)
                {
                    free = di.AvailableFreeSpace;
                    ok = free >= kv.Value;
                }
            }
            catch { }

            if (!ok)
            {
                diskOk = false;
                errors.Add($"磁盘 {kv.Key.TrimEnd('\\')} 空间不足：可用 {free / (1024 * 1024)} MB，预估至少需要 {kv.Value / (1024 * 1024)} MB");
            }
            driveChecks.Add(new RestorePreflightDriveInfo(kv.Key.TrimEnd('\\'), kv.Value, free, ok));
        }

        if (!string.IsNullOrWhiteSpace(backup.ConsistencyWarning))
        {
            warnings.Add($"该备份存在运行中写入警告：{backup.ConsistencyWarning}");
        }

        return new RestorePreflightResponse(
            Ready: depsOk && diskOk && errors.Count == 0,
            DependenciesOk: depsOk,
            DiskSpaceOk: diskOk,
            BackupUncompressedBytes: uncompressedStageBytes,
            LiveWorldBytes: liveWorldBytes,
            DriveChecks: driveChecks,
            Errors: errors,
            Warnings: warnings
        );
    }

    private async Task ExecuteRestoreJobAsync(JobState job, BackupEntryInfo backup, string mode, bool autoCloseGame, bool allowForceKill = false)
    {
        string? stageDir = null;
        string? swapDir = null;
        var movedOld = new List<(string LiveDir, string SwapSlot)>();
        var movedNew = new List<(string LiveDir, string StagedDir)>();
        RestoreJournal? journal = null;

        try
        {
            Directory.CreateDirectory(_primaryBackupDir);

            // Step 0: Preflight dependency + accurate drive-grouped disk space check BEFORE closing game or touching files.
            UpdateProgress(job, 3, "回档前预检", "正在检查目标备份依赖数据并预估磁盘空间...");
            var preflight = EstimateRestorePreflight(backup.Id, mode);
            if (!preflight.DependenciesOk || !preflight.DiskSpaceOk)
            {
                FailJob(job, string.Join("；", preflight.Errors));
                return;
            }
            AppendLog(job, $"预检通过：待恢复未压缩体积 {preflight.BackupUncompressedBytes / (1024.0 * 1024.0):F1} MB，当前存档体积 {preflight.LiveWorldBytes / (1024.0 * 1024.0):F1} MB");

            // Full integrity verification of target backup BEFORE modifying anything live
            UpdateProgress(job, 5, "完整性校验", "正在对目标备份执行完整校验（CRC32 / SHA-256）...");
            await Task.Run(() =>
            {
                if (_integrityService != null)
                {
                    var check = _integrityService.VerifySingleBackup(backup);
                    if (check.Status != "ok")
                    {
                        throw new InvalidOperationException($"目标备份完整性校验未通过：{check.Error ?? "备份文件已损坏"}");
                    }
                }
                else if (backup.Format == "zip")
                {
                    IntegrityCheckService.VerifyZipEntriesAndLevelDat(backup.FullPath, backup.WorldName);
                }
                else if (backup.Format == "incremental" && !string.IsNullOrWhiteSpace(backup.SnapshotId))
                {
                    var casCheck = _scanner.CasStore.VerifySnapshot(backup.SnapshotId, deepHashCheck: true);
                    if (!casCheck.IsHealthy)
                    {
                        var first = casCheck.CorruptedItems.FirstOrDefault();
                        throw new InvalidOperationException($"增量快照完整性校验未通过：{first?.RelPath} ({first?.Reason})");
                    }
                }
            });
            AppendLog(job, "目标备份完整性与依赖数据校验通过");

            var status = _gameGuard.Check(forceRefresh: true);
            if (status.IsRunning)
            {
                if (!autoCloseGame)
                {
                    FailJob(job, status.Summary);
                    return;
                }

                UpdateProgress(job, 7, "关闭游戏", allowForceKill
                    ? "检测到游戏运行中，正在尝试正常关闭（超时后按授权强制结束）..."
                    : "检测到游戏运行中，正在尝试正常关闭游戏窗口...");
                var (stopped, stopMsg, stopLogs) = await _gameGuard.StopGameAsync(allowForceKill: allowForceKill, gracefulWaitSeconds: 10);
                foreach (var entry in stopLogs)
                {
                    AppendLog(job, entry);
                }
                if (!stopped)
                {
                    FailJob(job, stopMsg);
                    return;
                }
            }

            var guid = Guid.NewGuid().ToString("N")[..10];
            Directory.CreateDirectory(_restoreTmpRoot);
            stageDir = Path.Combine(_restoreTmpRoot, $".tmp_stage_{guid}");
            swapDir = Path.Combine(_restoreTmpRoot, $".tmp_swap_{guid}");
            Directory.CreateDirectory(stageDir);

            // Step 1: Extract / copy backup into staging directory and validate BEFORE touching anything live.
            UpdateProgress(job, 10, "解包校验", $"正在提取备份到临时校验区（模式：{(mode == "full" ? "完整回档" : "仅回档主世界")}）...");
            await Task.Run(() => StageBackup(backup, stageDir, _scanner.CasStore, pct => UpdateProgress(job, pct, "解包校验", $"正在提取并校验备份文件 ({pct}%)...")));

            var stagedWorldDir = ResolveStagedWorldDir(stageDir, backup.Layout, backup.WorldName);
            if (stagedWorldDir == null || !NbtLevelReader.IsValidLevelDat(Path.Combine(stagedWorldDir, "level.dat")))
            {
                throw new InvalidOperationException("备份中的 level.dat 校验未通过，已终止回档，游戏当前存档未被修改");
            }
            AppendLog(job, "临时校验区 level.dat 完整性校验通过");

            // Step 2: Mandatory pre-rollback backup of current live world into MinecraftBackups/
            var liveWorldDir = Path.Combine(_gtnhRoot, "saves", backup.WorldName);
            if (Directory.Exists(liveWorldDir))
            {
                UpdateProgress(job, 42, "创建回档前快照", "正在自动备份当前存档到「MinecraftBackups」文件夹...");
                var liveItems = CollectLiveFilesForWorld(backup.WorldName);
                var liveBytes = liveItems.Sum(i => i.Length);
                var prePath = await Task.Run(() => CreateBackupArtifact(
                    backup.WorldName,
                    $"回档至 {backup.Name} 前的自动快照",
                    "pre_rollback",
                    "zip",
                    liveItems,
                    liveBytes,
                    (pct, msg) =>
                    {
                        var mapped = 42 + (int)(pct * 0.30);
                        UpdateProgress(job, mapped, "创建回档前快照", msg);
                    },
                    log => AppendLog(job, log)
                ));
                AppendLog(job, $"已生成回档前安全快照：{Path.GetFileName(prePath)}");
                _scanner.InvalidateCache();
                var scannedAfterPre = _scanner.ScanBackups();
                job.PreRollbackBackupId = scannedAfterPre.FirstOrDefault(e => string.Equals(e.FullPath, prePath, StringComparison.OrdinalIgnoreCase))?.Id;
            }
            else
            {
                AppendLog(job, $"当前 saves/{backup.WorldName} 不存在，将直接恢复备份");
            }

            // Re-check game status right before touching live directories.
            status = _gameGuard.Check(forceRefresh: true);
            if (status.IsRunning)
            {
                throw new InvalidOperationException("在切换文件前检测到游戏已启动，已安全中止（回档前快照已保留）");
            }

            // Step 3: Build strict replacement plan and execute transactional move/swap with persistent crash-recovery journal.
            UpdateProgress(job, 76, "安全替换", "正在按白名单清理旧数据并切换新存档...");
            Directory.CreateDirectory(swapDir);

            journal = new RestoreJournal
            {
                JobId = job.Id,
                WorldName = backup.WorldName,
                State = "swapping",
                StageDir = stageDir,
                SwapDir = swapDir
            };
            SaveRestoreJournal(journal);

            var swapPlan = BuildSwapPlan(stageDir, stagedWorldDir, backup.WorldName, backup.Layout, mode);
            var swapIndex = 0;

            try
            {
                if (mode == "full" && backup.Layout == "full")
                {
                    foreach (var extraLive in FindExtraLiveVisualProspectingDirs(backup.WorldName, swapPlan))
                    {
                        AssertSafeToMutate(extraLive);
                        var slot = Path.Combine(swapDir, $"old_{swapIndex++}");
                        journal.MovedOld.Add(new RestoreJournalMove(extraLive, slot));
                        SaveRestoreJournal(journal);
                        Directory.Move(extraLive, slot);
                        movedOld.Add((extraLive, slot));
                    }
                }

                foreach (var (liveDir, srcStagedDir) in swapPlan)
                {
                    AssertSafeToMutate(liveDir);
                    if (Directory.Exists(liveDir))
                    {
                        var slot = Path.Combine(swapDir, $"old_{swapIndex++}");
                        journal.MovedOld.Add(new RestoreJournalMove(liveDir, slot));
                        SaveRestoreJournal(journal);
                        Directory.Move(liveDir, slot);
                        movedOld.Add((liveDir, slot));
                    }

                    var liveParent = Path.GetDirectoryName(liveDir)!;
                    Directory.CreateDirectory(liveParent);
                    journal.MovedNew.Add(new RestoreJournalMove(liveDir, srcStagedDir));
                    SaveRestoreJournal(journal);
                    Directory.Move(srcStagedDir, liveDir);
                    movedNew.Add((liveDir, srcStagedDir));
                }

                // Post-swap integrity check
                var restoredLevelDat = Path.Combine(_gtnhRoot, "saves", backup.WorldName, "level.dat");
                if (!NbtLevelReader.IsValidLevelDat(restoredLevelDat))
                {
                    throw new InvalidOperationException("替换后校验 level.dat 失败，正在自动撤销回档...");
                }

                journal.State = "committed";
                SaveRestoreJournal(journal);
            }
            catch (Exception swapEx)
            {
                AppendLog(job, $"切换过程中出现异常：{swapEx.Message}，正在自动恢复原文件...");
                RollbackSwap(movedNew, movedOld, log => AppendLog(job, log));
                journal.State = "committed";
                SaveRestoreJournal(journal);
                throw;
            }

            UpdateProgress(job, 96, "清理临时文件", "正在清理临时工作区...");
            TryDeleteFile(RestoreJournalPath);
            TryDeleteDirectory(swapDir);
            TryDeleteDirectory(stageDir);
            TryDeleteEmptyDirectory(_restoreTmpRoot);

            _scanner.InvalidateCache();
            _scanner.ScanBackups();

            job.Status = "completed";
            job.Percent = 100;
            job.Stage = "回档完成";
            job.Message = $"已成功将「{backup.WorldName}」回档至 {backup.CreatedAt:yyyy-MM-dd HH:mm:ss}";
            job.FinishedAt = DateTimeOffset.Now;
            AppendLog(job, job.Message);
        }
        catch (Exception ex)
        {
            if (journal != null && string.Equals(journal.State, "committed", StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(RestoreJournalPath);
            }
            if (stageDir != null) TryDeleteDirectory(stageDir);
            if (swapDir != null && movedOld.Count == 0 && movedNew.Count == 0) TryDeleteDirectory(swapDir);
            TryDeleteEmptyDirectory(_restoreTmpRoot);
            FailJob(job, $"回档未成功：{ex.Message}");
        }
    }

    private void SaveRestoreJournal(RestoreJournal journal)
    {
        Directory.CreateDirectory(_restoreTmpRoot);
        var tmp = RestoreJournalPath + ".tmp";
        var json = JsonSerializer.Serialize(journal, JsonOpts);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        using (var sw = new StreamWriter(fs, Encoding.UTF8))
        {
            sw.Write(json);
            sw.Flush();
        }
        File.Move(tmp, RestoreJournalPath, overwrite: true);
    }

    private string CreateBackupArtifact(
        string worldName,
        string? note,
        string kind,
        string format,
        List<(string FullPath, string ArchiveRelPath, long Length)> items,
        long totalBytes,
        Action<int, string> onProgress,
        Action<string> onLog)
    {
        var now = DateTimeOffset.Now;
        var stamp = now.ToString("yyyy-MM-dd_HH-mm-ss");
        var safeWorld = SanitizeFileName(worldName);

        string baseName;
        if (kind == "pre_rollback")
        {
            baseName = $"回档前自动备份_{stamp}_{safeWorld}";
        }
        else if (kind == "auto_tool")
        {
            baseName = $"定时自动备份_{stamp}_{safeWorld}";
        }
        else
        {
            var cleanNote = string.IsNullOrWhiteSpace(note) ? string.Empty : "_" + SanitizeFileName(note.Trim(), 36);
            baseName = $"{stamp}_{safeWorld}{cleanNote}";
        }

        var meta = new BackupSidecarMeta(1, kind, worldName, note, now);
        var metaJson = JsonSerializer.Serialize(meta, JsonOpts);

        if (format == "incremental")
        {
            var modules = _scanner.DetectLiveModules(worldName);
            var manifest = _scanner.CasStore.CreateSnapshot(
                worldName,
                note,
                kind,
                items,
                totalBytes,
                modules,
                consistencyWarning: null,
                onProgress,
                onLog);
            return _scanner.CasStore.GetManifestPath(manifest.SnapshotId);
        }

        if (format == "folder")
        {
            var finalDir = EnsureUniquePath(Path.Combine(_primaryBackupDir, baseName), isDir: true);
            var tmpDir = Path.Combine(_primaryBackupDir, $".tmp_backup_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);

            try
            {
                long copied = 0;
                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    var dest = Path.Combine(tmpDir, item.ArchiveRelPath.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    CopyFileWithRetry(item.FullPath, dest);
                    copied += item.Length;

                    if (i % 40 == 0 || i == items.Count - 1)
                    {
                        var pct = 10 + (int)(Math.Min(1.0, totalBytes > 0 ? (double)copied / totalBytes : 1.0) * 76);
                        onProgress(pct, $"正在复制文件 ({i + 1}/{items.Count})...");
                    }
                }

                File.WriteAllText(Path.Combine(tmpDir, ".gtnh-backup-meta.json"), metaJson, Encoding.UTF8);

                var verifyLevel = Path.Combine(tmpDir, "saves", worldName, "level.dat");
                if (!NbtLevelReader.IsValidLevelDat(verifyLevel))
                {
                    throw new InvalidOperationException("写入后校验备份文件夹 level.dat 失败");
                }

                Directory.Move(tmpDir, finalDir);
                onLog($"备份文件夹写入并校验完成：{Path.GetFileName(finalDir)}");
                return finalDir;
            }
            catch
            {
                TryDeleteDirectory(tmpDir);
                throw;
            }
        }
        else
        {
            var finalZip = EnsureUniquePath(Path.Combine(_primaryBackupDir, baseName + ".zip"), isDir: false);
            var tmpZip = Path.Combine(_primaryBackupDir, $".tmp_backup_{Guid.NewGuid():N}.zip");

            try
            {
                using (var fs = new FileStream(tmpZip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
                {
                    var metaEntry = archive.CreateEntry(".gtnh-backup-meta.json", CompressionLevel.Fastest);
                    using (var mw = new StreamWriter(metaEntry.Open(), Encoding.UTF8))
                    {
                        mw.Write(metaJson);
                    }

                    long processed = 0;
                    for (var i = 0; i < items.Count; i++)
                    {
                        var item = items[i];
                        var entry = archive.CreateEntry(item.ArchiveRelPath, CompressionLevel.Fastest);
                        entry.LastWriteTime = new DateTimeOffset(File.GetLastWriteTime(item.FullPath));
                        using (var dst = entry.Open())
                        {
                            CopyFileToStreamWithRetry(item.FullPath, dst);
                        }
                        processed += item.Length;

                        if (i % 40 == 0 || i == items.Count - 1)
                        {
                            var pct = 10 + (int)(Math.Min(1.0, totalBytes > 0 ? (double)processed / totalBytes : 1.0) * 76);
                            onProgress(pct, $"正在压缩写入 ({i + 1}/{items.Count})...");
                        }
                    }
                }

                // Full verification of written zip archive (all entries CRC32/Deflate + level.dat NBT)
                IntegrityCheckService.VerifyZipEntriesAndLevelDat(tmpZip, worldName);

                File.Move(tmpZip, finalZip, overwrite: false);
                var sha = _integrityService?.RecordZipSha256(finalZip, Path.GetRelativePath(_gtnhRoot, finalZip));
                onLog(sha != null
                    ? $"ZIP 全量校验与 SHA-256 记录完成：{Path.GetFileName(finalZip)} ({sha[..12]}...)"
                    : $"ZIP 全量压缩校验完成：{Path.GetFileName(finalZip)}");
                return finalZip;
            }
            catch
            {
                TryDeleteFile(tmpZip);
                throw;
            }
        }
    }

    private List<(string FullPath, string ArchiveRelPath, long Length)> CollectLiveFilesForWorld(string worldName)
    {
        var dirs = new List<string>
        {
            Path.Combine(_gtnhRoot, "saves", worldName),
            Path.Combine(_gtnhRoot, "saves", "NEI", "global"),
            Path.Combine(_gtnhRoot, "saves", "NEI", "local", worldName),
            Path.Combine(_gtnhRoot, "journeymap", "data", "sp", worldName),
            Path.Combine(_gtnhRoot, "xaero", "world-map", worldName),
            Path.Combine(_gtnhRoot, "xaero", "minimap", worldName),
            Path.Combine(_gtnhRoot, "XaeroWorldMap", worldName),
            Path.Combine(_gtnhRoot, "XaeroWaypoints", worldName),
            Path.Combine(_gtnhRoot, "TCNodeTracker", worldName),
            Path.Combine(_gtnhRoot, "serverutilities", "server")
        };

        var vpServer = Path.Combine(_gtnhRoot, "visualprospecting", "server");
        if (Directory.Exists(vpServer))
        {
            foreach (var sub in Directory.EnumerateDirectories(vpServer))
            {
                if (BackupScanner.IsWorldPrefixMatch(Path.GetFileName(sub), worldName))
                {
                    dirs.Add(sub);
                }
            }
        }

        var vpClient = Path.Combine(_gtnhRoot, "visualprospecting", "client");
        if (Directory.Exists(vpClient))
        {
            foreach (var uuidDir in Directory.EnumerateDirectories(vpClient))
            {
                foreach (var sub in Directory.EnumerateDirectories(uuidDir))
                {
                    if (BackupScanner.IsWorldPrefixMatch(Path.GetFileName(sub), worldName))
                    {
                        dirs.Add(sub);
                    }
                }
            }
        }

        var result = new List<(string FullPath, string ArchiveRelPath, long Length)>();
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (Path.GetFileName(file).Equals("session.lock", StringComparison.OrdinalIgnoreCase))
                    continue;
                var fi = new FileInfo(file);
                var rel = Path.GetRelativePath(_gtnhRoot, file).Replace('\\', '/');
                result.Add((file, rel, fi.Length));
            }
        }

        return result;
    }

    private static void StageBackup(BackupEntryInfo backup, string stageDir, CasBackupStore casStore, Action<int> onPercent)
    {
        var stageRootFull = Path.GetFullPath(stageDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        if (backup.Format == "incremental" && !string.IsNullOrWhiteSpace(backup.SnapshotId))
        {
            casStore.ExtractSnapshotToStage(backup.SnapshotId, stageDir, onPercent);
        }
        else if (backup.Format == "zip")
        {
            using var fs = new FileStream(backup.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
            var total = Math.Max(1, zip.Entries.Count);

            for (var i = 0; i < zip.Entries.Count; i++)
            {
                var entry = zip.Entries[i];
                var norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrEmpty(norm) || norm.EndsWith('/')) continue;

                // Zip Slip protection
                if (Path.IsPathRooted(norm) || norm.Contains(':'))
                {
                    throw new InvalidOperationException($"压缩包内发现非法路径：{entry.FullName}");
                }
                var segments = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Any(s => s == ".."))
                {
                    throw new InvalidOperationException($"压缩包内发现越权路径：{entry.FullName}");
                }

                var dest = Path.GetFullPath(Path.Combine(stageDir, norm.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(stageRootFull, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"压缩包路径越界：{entry.FullName}");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using (var src = entry.Open())
                using (var dst = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    src.CopyTo(dst);
                }

                if (i % 50 == 0 || i == zip.Entries.Count - 1)
                {
                    onPercent(8 + (int)((double)(i + 1) / total * 30));
                }
            }
        }
        else
        {
            var files = Directory.GetFiles(backup.FullPath, "*", SearchOption.AllDirectories);
            var total = Math.Max(1, files.Length);
            for (var i = 0; i < files.Length; i++)
            {
                var srcFile = files[i];
                var rel = Path.GetRelativePath(backup.FullPath, srcFile);
                var dest = Path.GetFullPath(Path.Combine(stageDir, rel));
                if (!dest.StartsWith(stageRootFull, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"备份目录路径越界：{rel}");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(srcFile, dest, overwrite: true);

                if (i % 50 == 0 || i == files.Length - 1)
                {
                    onPercent(8 + (int)((double)(i + 1) / total * 30));
                }
            }
        }
    }

    private static string? ResolveStagedWorldDir(string stageDir, string layout, string worldName)
    {
        return layout switch
        {
            "full" => Path.Combine(stageDir, "saves", worldName),
            "world_only_nested" => Path.Combine(stageDir, worldName),
            "world_only_dir" => stageDir,
            _ => null
        };
    }

    private List<(string LiveDir, string StagedDir)> BuildSwapPlan(
        string stageDir,
        string stagedWorldDir,
        string worldName,
        string layout,
        string mode)
    {
        var plan = new List<(string LiveDir, string StagedDir)>
        {
            (Path.Combine(_gtnhRoot, "saves", worldName), stagedWorldDir)
        };

        if (mode != "full" || layout != "full")
        {
            return plan;
        }

        AddIfStagedExists(plan, Path.Combine(_gtnhRoot, "saves", "NEI", "global"), Path.Combine(stageDir, "saves", "NEI", "global"));
        AddIfStagedExists(plan, Path.Combine(_gtnhRoot, "saves", "NEI", "local", worldName), Path.Combine(stageDir, "saves", "NEI", "local", worldName));
        AddIfStagedExists(plan, Path.Combine(_gtnhRoot, "journeymap", "data", "sp", worldName), Path.Combine(stageDir, "journeymap", "data", "sp", worldName));
        AddIfStagedExists(plan, Path.Combine(_gtnhRoot, "xaero", "world-map", worldName), Path.Combine(stageDir, "xaero", "world-map", worldName));
        AddIfStagedExists(plan, Path.Combine(_gtnhRoot, "xaero", "minimap", worldName), Path.Combine(stageDir, "xaero", "minimap", worldName));
        AddIfStagedExists(plan, Path.Combine(_gtnhRoot, "XaeroWorldMap", worldName), Path.Combine(stageDir, "XaeroWorldMap", worldName));
        AddIfStagedExists(plan, Path.Combine(_gtnhRoot, "XaeroWaypoints", worldName), Path.Combine(stageDir, "XaeroWaypoints", worldName));
        AddIfStagedExists(plan, Path.Combine(_gtnhRoot, "TCNodeTracker", worldName), Path.Combine(stageDir, "TCNodeTracker", worldName));
        AddIfStagedExists(plan, Path.Combine(_gtnhRoot, "serverutilities", "server"), Path.Combine(stageDir, "serverutilities", "server"));

        var stagedVpServer = Path.Combine(stageDir, "visualprospecting", "server");
        if (Directory.Exists(stagedVpServer))
        {
            foreach (var sub in Directory.EnumerateDirectories(stagedVpServer))
            {
                var name = Path.GetFileName(sub);
                if (BackupScanner.IsWorldPrefixMatch(name, worldName))
                {
                    plan.Add((Path.Combine(_gtnhRoot, "visualprospecting", "server", name), sub));
                }
            }
        }

        var stagedVpClient = Path.Combine(stageDir, "visualprospecting", "client");
        if (Directory.Exists(stagedVpClient))
        {
            foreach (var uuidDir in Directory.EnumerateDirectories(stagedVpClient))
            {
                var uuid = Path.GetFileName(uuidDir);
                foreach (var sub in Directory.EnumerateDirectories(uuidDir))
                {
                    var name = Path.GetFileName(sub);
                    if (BackupScanner.IsWorldPrefixMatch(name, worldName))
                    {
                        plan.Add((Path.Combine(_gtnhRoot, "visualprospecting", "client", uuid, name), sub));
                    }
                }
            }
        }

        return plan;
    }

    private List<string> FindExtraLiveVisualProspectingDirs(
        string worldName,
        List<(string LiveDir, string StagedDir)> plannedSwaps)
    {
        var plannedSet = new HashSet<string>(plannedSwaps.Select(p => Path.GetFullPath(p.LiveDir)), StringComparer.OrdinalIgnoreCase);
        var extras = new List<string>();

        var liveVpServer = Path.Combine(_gtnhRoot, "visualprospecting", "server");
        if (Directory.Exists(liveVpServer))
        {
            foreach (var sub in Directory.EnumerateDirectories(liveVpServer))
            {
                if (BackupScanner.IsWorldPrefixMatch(Path.GetFileName(sub), worldName) &&
                    !plannedSet.Contains(Path.GetFullPath(sub)))
                {
                    extras.Add(sub);
                }
            }
        }

        var liveVpClient = Path.Combine(_gtnhRoot, "visualprospecting", "client");
        if (Directory.Exists(liveVpClient))
        {
            foreach (var uuidDir in Directory.EnumerateDirectories(liveVpClient))
            {
                foreach (var sub in Directory.EnumerateDirectories(uuidDir))
                {
                    if (BackupScanner.IsWorldPrefixMatch(Path.GetFileName(sub), worldName) &&
                        !plannedSet.Contains(Path.GetFullPath(sub)))
                    {
                        extras.Add(sub);
                    }
                }
            }
        }

        return extras;
    }

    private static void AddIfStagedExists(List<(string LiveDir, string StagedDir)> plan, string liveDir, string stagedDir)
    {
        if (Directory.Exists(stagedDir))
        {
            plan.Add((liveDir, stagedDir));
        }
    }

    private void AssertSafeToMutate(string targetPath)
    {
        var rootFull = _gtnhRoot + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(targetPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"拒绝操作游戏目录之外的路径：{targetPath}");
        }

        var rel = Path.GetRelativePath(_gtnhRoot, full).Replace('\\', '/');

        string[] forbiddenExact =
        {
            "saves",
            "saves/NEI",
            "saves/NEI/local",
            "saves/NEI/client.dat",
            "journeymap",
            "journeymap/config",
            "journeymap/icon",
            "journeymap/data",
            "journeymap/data/sp",
            "xaero",
            "xaero/world-map",
            "xaero/minimap",
            "XaeroWorldMap",
            "XaeroWaypoints",
            "serverutilities",
            "serverutilities/client",
            "serverutilities/serverutilities.cfg",
            "serverutilities/aurora.cfg",
            "TCNodeTracker",
            "visualprospecting",
            "visualprospecting/client",
            "visualprospecting/server"
        };

        foreach (var f in forbiddenExact)
        {
            if (rel.Equals(f, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"安全保护拦截：禁止修改受保护路径 {rel}");
            }
        }
    }

    private static void RollbackSwap(
        List<(string LiveDir, string StagedDir)> movedNew,
        List<(string LiveDir, string SwapSlot)> movedOld,
        Action<string> log)
    {
        for (var i = movedNew.Count - 1; i >= 0; i--)
        {
            var (liveDir, stagedDir) = movedNew[i];
            try
            {
                if (Directory.Exists(liveDir) && !Directory.Exists(stagedDir))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(stagedDir)!);
                    Directory.Move(liveDir, stagedDir);
                }
            }
            catch (Exception ex)
            {
                log($"撤回新目录失败 ({liveDir}): {ex.Message}");
            }
        }

        for (var i = movedOld.Count - 1; i >= 0; i--)
        {
            var (liveDir, swapSlot) = movedOld[i];
            try
            {
                if (Directory.Exists(swapSlot) && !Directory.Exists(liveDir))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(liveDir)!);
                    Directory.Move(swapSlot, liveDir);
                }
            }
            catch (Exception ex)
            {
                log($"恢复原目录失败 ({liveDir}): {ex.Message}，原文件保留在 {swapSlot}");
            }
        }
    }

    private static void EnsureEnoughDiskSpace(string pathOnDrive, long requiredBytes)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(pathOnDrive));
        if (string.IsNullOrEmpty(root)) return;
        var drive = new DriveInfo(root);
        if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes)
        {
            var needMb = requiredBytes / (1024 * 1024);
            var freeMb = drive.AvailableFreeSpace / (1024 * 1024);
            throw new IOException($"磁盘剩余空间不足（可用 {freeMb} MB，安全操作至少需要 {needMb} MB）");
        }
    }

    private static string EnsureUniquePath(string basePath, bool isDir)
    {
        if (isDir ? !Directory.Exists(basePath) : !File.Exists(basePath))
        {
            return basePath;
        }

        var dir = Path.GetDirectoryName(basePath)!;
        var name = isDir ? Path.GetFileName(basePath) : Path.GetFileNameWithoutExtension(basePath);
        var ext = isDir ? string.Empty : Path.GetExtension(basePath);

        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(dir, $"{name}_{i}{ext}");
            if (isDir ? !Directory.Exists(candidate) : !File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(dir, $"{name}_{Guid.NewGuid():N}{ext}");
    }

    private static string SanitizeFileName(string input, int maxLen = 48)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (Array.IndexOf(InvalidFileChars, ch) >= 0 || char.IsControl(ch))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }
        var cleaned = sb.ToString().Trim(' ', '.', '_');
        if (string.IsNullOrEmpty(cleaned)) cleaned = "backup";
        return cleaned.Length > maxLen ? cleaned[..maxLen] : cleaned;
    }

    private static void UpdateProgress(JobState job, int percent, string stage, string message)
    {
        job.Percent = Math.Clamp(percent, 0, 100);
        job.Stage = stage;
        job.Message = message;
    }

    private static void AppendLog(JobState job, string message)
    {
        lock (job.Logs)
        {
            job.Logs.Add($"[{DateTime.Now:HH:mm:ss}] {message}");
        }
    }

    private static void FailJob(JobState job, string error)
    {
        job.Status = "failed";
        job.Error = error;
        job.Stage = "操作失败";
        job.Message = error;
        job.FinishedAt = DateTimeOffset.Now;
        AppendLog(job, $"错误：{error}");
    }

    private static void CopyFileToStreamWithRetry(string path, Stream dst)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var src = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                src.CopyTo(dst);
                return;
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(200);
            }
        }
    }

    private static void CopyFileWithRetry(string srcPath, string destPath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
                src.CopyTo(dst);
                return;
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(200);
            }
        }
    }

    public static Dictionary<string, FileConsistencyStamp> CaptureFileSnapshot(
        IEnumerable<(string FullPath, string ArchiveRelPath, long Length)> items)
    {
        var map = new Dictionary<string, FileConsistencyStamp>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            try
            {
                var fi = new FileInfo(item.FullPath);
                if (fi.Exists)
                {
                    map[item.ArchiveRelPath] = new FileConsistencyStamp(fi.Length, fi.LastWriteTimeUtc.Ticks);
                }
            }
            catch { }
        }
        return map;
    }

    public static (bool Consistent, List<string> ChangedPaths) CheckFileSnapshotConsistency(
        Dictionary<string, FileConsistencyStamp> before,
        IEnumerable<(string FullPath, string ArchiveRelPath, long Length)> afterItems)
    {
        var changed = new List<string>();
        var afterMap = CaptureFileSnapshot(afterItems);

        foreach (var kv in before)
        {
            if (!afterMap.TryGetValue(kv.Key, out var afterStamp))
            {
                changed.Add($"已删除: {kv.Key}");
            }
            else if (afterStamp.Length != kv.Value.Length || afterStamp.LastWriteUtcTicks != kv.Value.LastWriteUtcTicks)
            {
                changed.Add($"写入变动: {kv.Key}");
            }
        }

        foreach (var kv in afterMap)
        {
            if (!before.ContainsKey(kv.Key))
            {
                changed.Add($"新增: {kv.Key}");
            }
        }

        return (changed.Count == 0, changed);
    }

    public async Task<(bool Created, bool SkippedDuplicate, string? BackupPath, string Message)> RunAutoBackupAsync(
        string worldName,
        string reason,
        int maxKeepCount,
        string duplicatePolicy,
        string storageFormat = "zip")
    {
        if (!_opLock.Wait(0))
        {
            return (false, false, null, "已有手动任务进行中，跳过本次自动备份");
        }

        try
        {
            var worldDir = Path.Combine(_gtnhRoot, "saves", worldName);
            if (!Directory.Exists(worldDir) || !File.Exists(Path.Combine(worldDir, "level.dat")))
            {
                return (false, false, null, $"存档 {worldName} 不存在");
            }

            Directory.CreateDirectory(_primaryBackupDir);

            const int maxConsistencyAttempts = 3;
            string? resultPath = null;
            List<string> lastConsistencyDiffs = new();

            for (var attempt = 1; attempt <= maxConsistencyAttempts; attempt++)
            {
                await WaitForQuietWindowAsync(worldDir);
                var items = CollectLiveFilesForWorld(worldName);
                if (items.Count == 0)
                {
                    return (false, false, null, $"存档 {worldName} 无可备份文件");
                }

                var preSnap = CaptureFileSnapshot(items);
                var totalBytes = items.Sum(i => i.Length);
                EnsureEnoughDiskSpace(_primaryBackupDir, (long)(totalBytes * 1.5) + 512L * 1024 * 1024);

                if (string.Equals(storageFormat, "incremental", StringComparison.OrdinalIgnoreCase))
                {
                    var modules = _scanner.DetectLiveModules(worldName);
                    var manifest = await Task.Run(() => _scanner.CasStore.CreateSnapshot(
                        worldName,
                        reason,
                        "auto_tool",
                        items,
                        totalBytes,
                        modules,
                        consistencyWarning: null,
                        onProgress: null,
                        onLog: null));

                    var postItems = CollectLiveFilesForWorld(worldName);
                    var (consistent, changedPaths) = CheckFileSnapshotConsistency(preSnap, postItems);
                    if (!consistent)
                    {
                        _scanner.CasStore.DeleteSnapshotWithGc(manifest.SnapshotId);
                        lastConsistencyDiffs = changedPaths;
                        if (attempt < maxConsistencyAttempts)
                        {
                            await Task.Delay(1200);
                            continue;
                        }
                        return (false, false, null, $"检测到游戏正在高频写入存档（{string.Join("，", changedPaths.Take(3))}），为避免混合时间点数据已跳过本次自动备份");
                    }

                    var newFp = manifest.ContentFingerprint;
                    _scanner.InvalidateCache();
                    var existing = _scanner.ScanBackups();

                    var matchingInPrimary = string.IsNullOrEmpty(newFp)
                        ? new List<BackupEntryInfo>()
                        : existing.Where(e =>
                            e.Source == "primary" &&
                            !string.Equals(e.SnapshotId, manifest.SnapshotId, StringComparison.OrdinalIgnoreCase) &&
                            e.WorldName.Equals(worldName, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(_scanner.GetOrComputeFingerprint(e), newFp, StringComparison.Ordinal)).ToList();

                    if (duplicatePolicy == "skip" && matchingInPrimary.Count > 0)
                    {
                        _scanner.CasStore.DeleteSnapshotWithGc(manifest.SnapshotId);
                        return (false, true, null, $"「{worldName}」存档内容与已有备份一致，已自动跳过");
                    }

                    resultPath = _scanner.CasStore.GetManifestPath(manifest.SnapshotId);

                    if (duplicatePolicy == "overwrite" && matchingInPrimary.Count > 0)
                    {
                        foreach (var dup in matchingInPrimary)
                        {
                            if (dup.Kind != "auto_tool") continue;
                            if (DeleteBackupEntryInternal(dup))
                            {
                                _scanner.RemoveNoteForRelativePath(dup.RelativePath);
                            }
                        }
                    }
                    break;
                }
                else
                {
                    var now = DateTimeOffset.Now;
                    var stamp = now.ToString("yyyy-MM-dd_HH-mm-ss");
                    var safeWorld = SanitizeFileName(worldName);
                    var finalZip = EnsureUniquePath(Path.Combine(_primaryBackupDir, $"定时自动备份_{stamp}_{safeWorld}.zip"), isDir: false);
                    var tmpZip = Path.Combine(_primaryBackupDir, $".tmp_backup_{Guid.NewGuid():N}.zip");

                    var meta = new BackupSidecarMeta(1, "auto_tool", worldName, reason, now);
                    var metaJson = JsonSerializer.Serialize(meta, JsonOpts);

                    try
                    {
                        await Task.Run(() =>
                        {
                            using (var fs = new FileStream(tmpZip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
                            {
                                var metaEntry = archive.CreateEntry(".gtnh-backup-meta.json", CompressionLevel.Fastest);
                                using (var mw = new StreamWriter(metaEntry.Open(), Encoding.UTF8))
                                {
                                    mw.Write(metaJson);
                                }

                                foreach (var item in items)
                                {
                                    var entry = archive.CreateEntry(item.ArchiveRelPath, CompressionLevel.Fastest);
                                    entry.LastWriteTime = new DateTimeOffset(File.GetLastWriteTime(item.FullPath));
                                    using var dst = entry.Open();
                                    CopyFileToStreamWithRetry(item.FullPath, dst);
                                }
                            }

                            IntegrityCheckService.VerifyZipEntriesAndLevelDat(tmpZip, worldName);
                        });

                        var postItems = CollectLiveFilesForWorld(worldName);
                        var (consistent, changedPaths) = CheckFileSnapshotConsistency(preSnap, postItems);
                        if (!consistent)
                        {
                            TryDeleteFile(tmpZip);
                            lastConsistencyDiffs = changedPaths;
                            if (attempt < maxConsistencyAttempts)
                            {
                                await Task.Delay(1200);
                                continue;
                            }
                            return (false, false, null, $"检测到游戏正在高频写入存档（{string.Join("，", changedPaths.Take(3))}），为避免混合时间点数据已跳过本次自动备份");
                        }

                        var newFp = BackupScanner.ComputeZipFingerprint(tmpZip);
                        _scanner.InvalidateCache();
                        var existing = _scanner.ScanBackups();

                        var matchingInPrimary = newFp == null
                            ? new List<BackupEntryInfo>()
                            : existing.Where(e =>
                                e.Source == "primary" &&
                                e.WorldName.Equals(worldName, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(_scanner.GetOrComputeFingerprint(e), newFp, StringComparison.Ordinal)).ToList();

                        if (duplicatePolicy == "skip" && matchingInPrimary.Count > 0)
                        {
                            TryDeleteFile(tmpZip);
                            return (false, true, null, $"「{worldName}」存档内容与已有备份一致，已自动跳过");
                        }

                        File.Move(tmpZip, finalZip, overwrite: false);
                        _integrityService?.RecordZipSha256(finalZip, Path.GetRelativePath(_gtnhRoot, finalZip));
                        resultPath = finalZip;

                        if (duplicatePolicy == "overwrite" && matchingInPrimary.Count > 0)
                        {
                            foreach (var dup in matchingInPrimary)
                            {
                                if (dup.Kind != "auto_tool") continue;
                                if (DeleteBackupEntryInternal(dup))
                                {
                                    _scanner.RemoveNoteForRelativePath(dup.RelativePath);
                                }
                            }
                        }
                        break;
                    }
                    catch
                    {
                        TryDeleteFile(tmpZip);
                        throw;
                    }
                }
            }

            if (resultPath == null)
            {
                return (false, false, null, $"一致性检查未通过（{string.Join("，", lastConsistencyDiffs.Take(3))}），已取消自动备份");
            }

            if (maxKeepCount > 0)
            {
                _scanner.InvalidateCache();
                var refreshed = _scanner.ScanBackups();
                var autoToolEntries = refreshed
                    .Where(e => e.Source == "primary" &&
                                e.Kind == "auto_tool" &&
                                e.WorldName.Equals(worldName, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(e => e.CreatedAt)
                    .ToList();

                foreach (var excess in autoToolEntries.Skip(maxKeepCount))
                {
                    if (DeleteBackupEntryInternal(excess))
                    {
                        _scanner.RemoveNoteForRelativePath(excess.RelativePath);
                    }
                }
            }

            _scanner.InvalidateCache();
            _scanner.ScanBackups();
            return (true, false, resultPath, $"已自动备份「{worldName}」：{Path.GetFileName(resultPath)}");
        }
        catch (Exception ex)
        {
            return (false, false, null, $"自动备份失败：{ex.Message}");
        }
        finally
        {
            _opLock.Release();
        }
    }

    private bool DeleteBackupEntryInternal(BackupEntryInfo entry)
    {
        if (entry.Format == "incremental" && !string.IsNullOrWhiteSpace(entry.SnapshotId))
        {
            return _scanner.CasStore.DeleteSnapshotWithGc(entry.SnapshotId).Ok;
        }
        var full = Path.GetFullPath(entry.FullPath);
        if (!IsSafeDeletableBackupPath(full)) return false;
        if (File.Exists(full))
        {
            File.Delete(full);
            return true;
        }
        if (Directory.Exists(full))
        {
            Directory.Delete(full, recursive: true);
            return true;
        }
        return false;
    }

    public (bool Ok, int DeletedCount, long FreedBytes, string? Error) DedupeDeleteBackups(List<string> backupIds)
    {
        if (backupIds == null || backupIds.Count == 0)
        {
            return (false, 0, 0, "未选择要清理的重复备份");
        }

        var status = _gameGuard.Check(forceRefresh: true);
        if (status.IsRunning)
        {
            return (false, 0, 0, status.Summary);
        }

        if (!_opLock.Wait(0))
        {
            return (false, 0, 0, "当前有正在执行的任务，请稍后再试");
        }

        try
        {
            var dupScan = _scanner.ScanDuplicates();
            var allowedDupById = new Dictionary<string, BackupEntryInfo>(StringComparer.Ordinal);
            foreach (var group in dupScan.Groups)
            {
                foreach (var dup in group.Duplicates)
                {
                    allowedDupById[dup.Id] = dup;
                }
            }

            int deleted = 0;
            long freed = 0;
            foreach (var id in backupIds.Distinct(StringComparer.Ordinal))
            {
                if (!allowedDupById.TryGetValue(id, out var target)) continue;
                if (target.Format == "incremental" && !string.IsNullOrWhiteSpace(target.SnapshotId))
                {
                    var gc = _scanner.CasStore.DeleteSnapshotWithGc(target.SnapshotId);
                    if (gc.Ok)
                    {
                        deleted++;
                        freed += gc.FreedBytes;
                        _scanner.RemoveNoteForRelativePath(target.RelativePath);
                    }
                }
                else
                {
                    var full = Path.GetFullPath(target.FullPath);
                    if (!IsSafeDeletableBackupPath(full)) continue;

                    if (File.Exists(full))
                    {
                        File.Delete(full);
                        deleted++;
                        freed += target.SizeBytes;
                        _scanner.RemoveNoteForRelativePath(target.RelativePath);
                    }
                    else if (Directory.Exists(full))
                    {
                        Directory.Delete(full, recursive: true);
                        deleted++;
                        freed += target.SizeBytes;
                        _scanner.RemoveNoteForRelativePath(target.RelativePath);
                    }
                }
            }

            _scanner.InvalidateCache();
            _scanner.ScanBackups();
            return (true, deleted, freed, null);
        }
        catch (Exception ex)
        {
            return (false, 0, 0, $"清理重复备份失败：{ex.Message}");
        }
        finally
        {
            _opLock.Release();
        }
    }

    private static async Task WaitForQuietWindowAsync(string worldDir)
    {
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (DateTime.UtcNow < deadline)
        {
            var latestWrite = GetNewestWriteUtc(worldDir);
            if ((DateTime.UtcNow - latestWrite) >= TimeSpan.FromSeconds(2.5))
            {
                return;
            }
            await Task.Delay(500);
        }
    }

    private static DateTime GetNewestWriteUtc(string dir)
    {
        DateTime newest = DateTime.MinValue;
        try
        {
            foreach (var fi in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (fi.Name.Equals("session.lock", StringComparison.OrdinalIgnoreCase)) continue;
                if (fi.LastWriteTimeUtc > newest) newest = fi.LastWriteTimeUtc;
            }
        }
        catch { }
        return newest;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
            {
                Directory.Delete(path, recursive: false);
            }
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }
}
