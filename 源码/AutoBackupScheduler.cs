namespace GtnhBackupManager;

/// <summary>
/// Background scheduler for periodic and game-exit auto-backups, with change-signature skipping.
/// </summary>
public sealed class AutoBackupScheduler : IDisposable
{
    private readonly string _gtnhRoot;
    private readonly GameGuard _gameGuard;
    private readonly BackupScanner _scanner;
    private readonly BackupService _backupService;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _stateLock = new();

    private AutoBackupConfig _config;
    private DateTimeOffset? _lastAutoBackupAt;
    private string _lastMessage = "未开启";
    private DateTimeOffset? _nextCheckAt;
    private bool _wasGameRunning;
    private bool _sessionWatchOverride;
    private bool _pausedByTray;
    private volatile bool _cycleInProgress;
    private int _exitBackupCompletedCount;
    private readonly Dictionary<string, string> _lastWorldSignatures = new(StringComparer.OrdinalIgnoreCase);

    public AutoBackupScheduler(
        string gtnhRoot,
        GameGuard gameGuard,
        BackupScanner scanner,
        BackupService backupService,
        AutoBackupConfig? initialConfig = null)
    {
        _gtnhRoot = gtnhRoot;
        _gameGuard = gameGuard;
        _scanner = scanner;
        _backupService = backupService;
        _config = SanitizeConfig(initialConfig ?? new AutoBackupConfig(false, 15, 12, true, "skip"));
        if (_config.Enabled)
        {
            _nextCheckAt = DateTimeOffset.Now.AddMinutes(_config.IntervalMinutes);
            _lastMessage = "已开启，等待下次检查";
        }
        StartLoop();
    }

    public bool IsCycleRunning => _cycleInProgress;
    public int ExitBackupCompletedCount => Volatile.Read(ref _exitBackupCompletedCount);

    public bool IsPausedByTray
    {
        get { lock (_stateLock) return _pausedByTray; }
    }

    public bool ToggleTrayPause()
    {
        lock (_stateLock)
        {
            _pausedByTray = !_pausedByTray;
            _lastMessage = _pausedByTray ? "已在系统托盘暂停自动备份" : "已从系统托盘恢复自动备份";
            return _pausedByTray;
        }
    }

    public void EnableSessionWatchMode()
    {
        lock (_stateLock)
        {
            _sessionWatchOverride = true;
            _pausedByTray = false;
            if (!_config.Enabled)
            {
                _nextCheckAt = DateTimeOffset.Now.AddMinutes(_config.IntervalMinutes);
                _lastMessage = "启动器随行守护中";
            }
        }
    }

    public AutoBackupStatus GetStatus()
    {
        lock (_stateLock)
        {
            return new AutoBackupStatus(
                _config.Enabled,
                _config.IntervalMinutes,
                _config.MaxKeepCount,
                _config.BackupOnGameExit,
                _config.DuplicatePolicy,
                _lastAutoBackupAt,
                _lastMessage,
                _config.Enabled ? _nextCheckAt : null,
                _config.StorageFormat
            );
        }
    }

    public AutoBackupStatus UpdateConfig(AutoBackupConfig incoming)
    {
        var clean = SanitizeConfig(incoming);
        lock (_stateLock)
        {
            _config = clean;
            if (clean.Enabled)
            {
                _nextCheckAt = DateTimeOffset.Now.AddMinutes(clean.IntervalMinutes);
                _lastMessage = "设置已更新，等待下次定时备份";
            }
            else
            {
                _nextCheckAt = null;
                _lastMessage = "已关闭";
            }
        }
        return GetStatus();
    }

    public async Task<(bool Ok, bool Created, bool SkippedDuplicate, string Message)> TriggerNowAsync()
    {
        AutoBackupConfig cfg;
        lock (_stateLock)
        {
            cfg = _config;
        }

        var worlds = GetLiveWorldFolders();
        if (worlds.Count == 0)
        {
            SetLastMessage("未找到可备份的存档");
            return (false, false, false, "未找到可备份的存档");
        }

        int createdCount = 0;
        int skippedCount = 0;
        string lastMsg = string.Empty;

        foreach (var world in worlds)
        {
            var sig = ComputeWorldSignature(Path.Combine(_gtnhRoot, "saves", world));
            var (created, skippedDup, _, msg) = await _backupService.RunAutoBackupAsync(
                world,
                "工具手动触发自动备份",
                cfg.MaxKeepCount,
                cfg.DuplicatePolicy,
                cfg.StorageFormat);

            lastMsg = msg;
            if (created)
            {
                createdCount++;
                lock (_stateLock)
                {
                    _lastWorldSignatures[world] = sig;
                    _lastAutoBackupAt = DateTimeOffset.Now;
                }
            }
            else if (skippedDup)
            {
                skippedCount++;
                lock (_stateLock)
                {
                    _lastWorldSignatures[world] = sig;
                }
            }
        }

        lock (_stateLock)
        {
            if (cfg.Enabled)
            {
                _nextCheckAt = DateTimeOffset.Now.AddMinutes(cfg.IntervalMinutes);
            }
            _lastMessage = lastMsg;
        }

        return (true, createdCount > 0, skippedCount > 0 && createdCount == 0, lastMsg);
    }

    private void StartLoop()
    {
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(5000, _cts.Token);
                    await TickAsync();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    SetLastMessage($"定时检查异常：{ex.Message}");
                }
            }
        });
    }

    private async Task TickAsync()
    {
        AutoBackupConfig cfg;
        DateTimeOffset? nextAt;
        bool wasRunning;
        bool effectiveEnabled;
        lock (_stateLock)
        {
            cfg = _config;
            nextAt = _nextCheckAt;
            wasRunning = _wasGameRunning;
            effectiveEnabled = (cfg.Enabled || _sessionWatchOverride) && !_pausedByTray;
            if (_sessionWatchOverride && !cfg.Enabled)
            {
                cfg = cfg with { Enabled = true, BackupOnGameExit = true };
            }
        }

        var status = _gameGuard.Check(forceRefresh: false);
        lock (_stateLock)
        {
            _wasGameRunning = status.IsRunning;
        }

        if (!effectiveEnabled) return;

        // Trigger on running -> exited transition
        if (wasRunning && !status.IsRunning && cfg.BackupOnGameExit)
        {
            await Task.Delay(2000, _cts.Token);
            await RunCycleAsync("游戏退出自动备份", cfg);
            Interlocked.Increment(ref _exitBackupCompletedCount);
            lock (_stateLock)
            {
                _nextCheckAt = DateTimeOffset.Now.AddMinutes(cfg.IntervalMinutes);
                if (_sessionWatchOverride)
                {
                    _lastMessage = "退游自动备份已完成";
                }
            }
            return;
        }

        if (nextAt.HasValue && DateTimeOffset.Now >= nextAt.Value)
        {
            lock (_stateLock)
            {
                _nextCheckAt = DateTimeOffset.Now.AddMinutes(cfg.IntervalMinutes);
            }
            await RunCycleAsync("工具定时自动备份", cfg);
        }
    }

    private async Task RunCycleAsync(string reason, AutoBackupConfig cfg)
    {
        _cycleInProgress = true;
        try
        {
            var worlds = GetLiveWorldFolders();
            if (worlds.Count == 0) return;

            foreach (var world in worlds)
            {
                var worldDir = Path.Combine(_gtnhRoot, "saves", world);
                var sig = ComputeWorldSignature(worldDir);

                bool unchanged;
                lock (_stateLock)
                {
                    unchanged = _lastWorldSignatures.TryGetValue(world, out var prevSig) &&
                                string.Equals(prevSig, sig, StringComparison.Ordinal);
                }

                if (unchanged && cfg.DuplicatePolicy == "skip")
                {
                    SetLastMessage($"「{world}」自上次备份后无变化，已跳过");
                    continue;
                }

                var (created, skippedDup, _, msg) = await _backupService.RunAutoBackupAsync(
                    world,
                    reason,
                    cfg.MaxKeepCount,
                    cfg.DuplicatePolicy,
                    cfg.StorageFormat);

                lock (_stateLock)
                {
                    if (created)
                    {
                        _lastWorldSignatures[world] = sig;
                        _lastAutoBackupAt = DateTimeOffset.Now;
                    }
                    else if (skippedDup)
                    {
                        _lastWorldSignatures[world] = sig;
                    }
                    _lastMessage = msg;
                }
            }
        }
        finally
        {
            _cycleInProgress = false;
        }
    }

    private List<string> GetLiveWorldFolders()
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

    private static string ComputeWorldSignature(string worldDir)
    {
        long newestTicks = 0;
        int fileCount = 0;
        try
        {
            foreach (var fi in new DirectoryInfo(worldDir).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                if (fi.Name.Equals("session.lock", StringComparison.OrdinalIgnoreCase)) continue;
                fileCount++;
                var t = fi.LastWriteTimeUtc.Ticks;
                if (t > newestTicks) newestTicks = t;
            }
        }
        catch { }
        return $"{newestTicks}:{fileCount}";
    }

    private void SetLastMessage(string msg)
    {
        lock (_stateLock)
        {
            _lastMessage = msg;
        }
    }

    private static AutoBackupConfig SanitizeConfig(AutoBackupConfig cfg)
    {
        var interval = Math.Clamp(cfg.IntervalMinutes <= 0 ? 15 : cfg.IntervalMinutes, 1, 1440);
        var maxKeep = Math.Clamp(cfg.MaxKeepCount, 0, 200);
        var policy = cfg.DuplicatePolicy switch
        {
            "overwrite" => "overwrite",
            "keep_both" => "keep_both",
            _ => "skip"
        };
        var format = string.Equals(cfg.StorageFormat, "incremental", StringComparison.OrdinalIgnoreCase)
            ? "incremental"
            : "zip";
        return new AutoBackupConfig(cfg.Enabled, interval, maxKeep, cfg.BackupOnGameExit, policy, format);
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
    }
}
