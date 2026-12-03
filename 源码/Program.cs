using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace GtnhBackupManager;

public static class Program
{
    private static readonly JsonSerializerOptions ApiJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions ConfigJsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed record Workspace(
        string GtnhRoot,
        string PrimaryBackupDir,
        GameGuard GameGuard,
        BackupScanner Scanner,
        BackupService Service,
        AutoBackupScheduler Scheduler,
        IntegrityCheckService Integrity,
        WorldPreviewService Preview,
        BackupDiffService Diff
    );

    private sealed class WorkspaceHolder
    {
        private readonly object _lock = new();
        private Workspace? _current;

        public Workspace? Current
        {
            get { lock (_lock) return _current; }
        }

        public void Set(Workspace? ws)
        {
            lock (_lock) _current = ws;
        }
    }

    private static readonly object DiscoverCacheLock = new();
    private static List<DetectedRootInfo>? _discoverCache;
    private static DateTimeOffset _discoverCacheAt = DateTimeOffset.MinValue;
    private static NearbyDetectionResult? _nearbyCache;
    private static DateTimeOffset _nearbyCacheAt = DateTimeOffset.MinValue;

    public static async Task Main(string[] args)
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }

        if (args.Any(a => a.Equals("--version", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine(AppUpdateService.CurrentVersion);
            return;
        }

        AppUpdateService.CleanupOldBinaryOnStartup();
        AppUpdateService.RegisterCurrentExecutable();

        var (explicitRoot, port, noBrowser, silent, watchOnce, resetConfig) = ParseArgs(args);
        if (resetConfig)
        {
            ClearSavedConfigs();
        }

        // Single-instance check BEFORE resolving initial workspace in default/tray mode:
        // If another instance is already running, immediately forward the detected/explicit root and exit.
        Mutex? instanceMutex = null;
        if (port == 0 && !watchOnce)
        {
            instanceMutex = new Mutex(true, SilentDaemonHost.SingleInstanceMutexName, out var createdNew);
            if (!createdNew)
            {
                instanceMutex.Dispose();
                if (!silent)
                {
                    var targetRoot = ResolveWakeTargetRoot(explicitRoot);
                    var wakeMsg = !string.IsNullOrWhiteSpace(targetRoot)
                        ? $"OPEN_UI|{targetRoot}"
                        : "OPEN_UI";
                    SilentDaemonHost.TrySignalExistingInstance(wakeMsg);
                }
                return;
            }
        }

        var holder = new WorkspaceHolder();
        var updateService = new AppUpdateService();

        try
        {
            var initial = ResolveInitialWorkspace(explicitRoot);
            if (initial != null)
            {
                initial.Service.CleanupStaleTemps();
                holder.Set(initial);
            }

            // Explicit --port mode: direct Kestrel server (used by scripts / smoke tests / custom port binding)
            if (port > 0)
            {
                using var metricsService = new SystemMetricsService();
                using var exitCts = new CancellationTokenSource();
                metricsService.Start(exitCts.Token);
                var app = BuildWebApp(holder, metricsService, updateService, port, () => exitCts.Cancel(), () => { }, isDaemonActive: false, isSilentMode: silent);
                await app.StartAsync();

                var server = app.Services.GetRequiredService<IServer>();
                var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
                var actualUrl = addresses?.FirstOrDefault() ?? $"http://127.0.0.1:{port}";

                if (!noBrowser && !silent)
                {
                    TryOpenBrowser(actualUrl);
                }

                try
                {
                    await app.WaitForShutdownAsync(exitCts.Token);
                }
                catch (OperationCanceledException) { }
                await app.StopAsync();
                holder.Current?.Scheduler.Dispose();
                holder.Current?.Integrity.Dispose();
                return;
            }

            using var appCts = new CancellationTokenSource();
            using var metricsServiceDaemon = new SystemMetricsService();
            metricsServiceDaemon.Start(appCts.Token);

            var webLock = new SemaphoreSlim(1, 1);
            WebApplication? activeWebApp = null;
            string? activeUrl = null;

            async Task StopWebOnlyAsync()
            {
                await webLock.WaitAsync();
                try
                {
                    if (activeWebApp != null)
                    {
                        try { await activeWebApp.StopAsync(); } catch { }
                        try { await activeWebApp.DisposeAsync(); } catch { }
                        activeWebApp = null;
                        activeUrl = null;
                    }
                }
                finally
                {
                    webLock.Release();
                }
            }

            async Task EnsureWebAndOpenBrowserAsync(bool openBrowser, string? switchRoot = null)
            {
                await webLock.WaitAsync();
                try
                {
                    if (!string.IsNullOrWhiteSpace(switchRoot))
                    {
                        var norm = NormalizeGameRoot(switchRoot);
                        if (norm != null && (holder.Current == null ||
                            (!holder.Current.GtnhRoot.Equals(norm, StringComparison.OrdinalIgnoreCase) &&
                             !holder.Current.Service.HasActiveJob())))
                        {
                            SwitchWorkspaceToRoot(holder, norm);
                            lock (DiscoverCacheLock)
                            {
                                _nearbyCache = null;
                            }
                            PersistActiveRootInConfig(norm);
                        }
                    }

                    if (activeWebApp == null)
                    {
                        var webApp = BuildWebApp(
                            holder,
                            metricsServiceDaemon,
                            updateService,
                            0,
                            onRequestAppExit: () => appCts.Cancel(),
                            onRequestHideUi: () => _ = Task.Run(async () =>
                            {
                                await Task.Delay(250);
                                await StopWebOnlyAsync();
                            }),
                            isDaemonActive: !watchOnce,
                            isSilentMode: silent);
                        await webApp.StartAsync(appCts.Token);
                        var server = webApp.Services.GetRequiredService<IServer>();
                        activeUrl = server.Features.Get<IServerAddressesFeature>()?.Addresses?.FirstOrDefault() ?? "http://127.0.0.1:0";
                        activeWebApp = webApp;
                    }

                    if (openBrowser && !string.IsNullOrEmpty(activeUrl))
                    {
                        TryOpenBrowser(activeUrl);
                    }
                }
                catch { }
                finally
                {
                    webLock.Release();
                }
            }

            if (!silent && !watchOnce)
            {
                await EnsureWebAndOpenBrowserAsync(openBrowser: !noBrowser);
            }

            SilentDaemonHost.Win32TrayIcon? tray = null;
            if (!watchOnce)
            {
                tray = new SilentDaemonHost.Win32TrayIcon(
                    onOpenUi: () => _ = EnsureWebAndOpenBrowserAsync(openBrowser: true),
                    onTriggerBackup: () =>
                    {
                        var cur = holder.Current;
                        if (cur != null) _ = cur.Scheduler.TriggerNowAsync();
                    },
                    onTogglePause: () => holder.Current?.Scheduler.ToggleTrayPause() ?? false,
                    isPaused: () => holder.Current?.Scheduler.IsPausedByTray ?? false,
                    onExit: () =>
                    {
                        var cur = holder.Current;
                        if (cur != null && cur.Service.HasActiveJob()) return;
                        appCts.Cancel();
                    });
                tray.Start();

                _ = SilentDaemonHost.RunPipeServerAsync(cmd =>
                {
                    if (cmd.StartsWith("OPEN_UI", StringComparison.OrdinalIgnoreCase))
                    {
                        var pipe = cmd.IndexOf('|');
                        var reqRoot = pipe > 0 ? cmd[(pipe + 1)..].Trim() : null;
                        _ = EnsureWebAndOpenBrowserAsync(openBrowser: true, switchRoot: reqRoot);
                    }
                }, appCts.Token);
            }

            if (watchOnce)
            {
                holder.Current?.Scheduler.EnableSessionWatchMode();
            }

            _ = Task.Run(() => RunSilentMcWatcherLoopAsync(holder, watchOnce, appCts), appCts.Token);

            try
            {
                await Task.Delay(Timeout.Infinite, appCts.Token);
            }
            catch (OperationCanceledException) { }

            tray?.Dispose();
            await StopWebOnlyAsync();
            holder.Current?.Scheduler.Dispose();
            holder.Current?.Integrity.Dispose();
        }
        finally
        {
            try { instanceMutex?.ReleaseMutex(); } catch { }
            instanceMutex?.Dispose();
        }
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    public static string? ResolveWakeTargetRoot(string? explicitRoot, string? baseDir = null, string? currentDir = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            return NormalizeGameRoot(explicitRoot);
        }
        var nearby = GameRootDiscovery.DetectNearbyContext(baseDir, currentDir);
        if (nearby.DirectRoot != null) return nearby.DirectRoot;
        if (nearby.LauncherRoots.Count > 0) return nearby.LauncherRoots[0].Path;
        return null;
    }

    private static void PersistActiveRootInConfig(string normalizedRoot)
    {
        try
        {
            var cfg = LoadConfig();
            var safeBackup = ResolveSafeBackupDirForRoot(cfg, normalizedRoot, null);
            var defaultDir = BackupScanner.ResolvePrimaryBackupDir(normalizedRoot, null);
            var persisted = string.Equals(safeBackup, defaultDir, StringComparison.OrdinalIgnoreCase) ? null : safeBackup;
            SaveConfig(new AppConfig(
                normalizedRoot,
                persisted,
                cfg?.AutoBackupByRoot,
                cfg?.IntegrityCheck,
                cfg?.PrimaryBackupDirByRoot,
                cfg?.SilentDaemon,
                cfg?.UpdateFeedUrl));
        }
        catch { }
    }

    private static void SwitchWorkspaceToRoot(WorkspaceHolder holder, string normalizedRoot)
    {
        var cfg = LoadConfig();
        var savedAuto = GetAutoBackupConfigForRoot(cfg, normalizedRoot);
        var safeBackup = ResolveSafeBackupDirForRoot(cfg, normalizedRoot, null);
        var next = CreateWorkspace(normalizedRoot, safeBackup, savedAuto, cfg?.IntegrityCheck);
        next.Service.CleanupStaleTemps();
        var old = holder.Current;
        holder.Set(next);
        old?.Scheduler.Dispose();
        old?.Integrity.Dispose();
    }

    private static async Task RunSilentMcWatcherLoopAsync(
        WorkspaceHolder holder,
        bool watchOnce,
        CancellationTokenSource appCts)
    {
        var startedUtc = DateTime.UtcNow;
        bool seenMcRunning = false;
        int initialExitCount = holder.Current?.Scheduler.ExitBackupCompletedCount ?? 0;

        while (!appCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(watchOnce ? 3000 : 6000, appCts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                var cfg = LoadConfig();
                var daemonCfg = cfg?.SilentDaemon ?? new SilentDaemonConfig();
                var knownRoots = CollectKnownRoots(cfg, holder.Current?.GtnhRoot);

                string? runningRoot = null;
                var javaProcs = new List<Process>();
                try
                {
                    javaProcs.AddRange(Process.GetProcessesByName("java"));
                    javaProcs.AddRange(Process.GetProcessesByName("javaw"));
                    foreach (var p in javaProcs)
                    {
                        if (NativeProcessReader.TryGetProcessCommandLine(p.Id, out var cmd))
                        {
                            var inferred = NativeProcessReader.TryInferGameRootFromCommandLine(cmd, knownRoots);
                            if (inferred != null)
                            {
                                runningRoot = inferred;
                                break;
                            }
                        }
                    }
                }
                finally
                {
                    foreach (var p in javaProcs)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }

                if (runningRoot != null)
                {
                    seenMcRunning = true;
                    var cur = holder.Current;
                    var shouldSwitch = cur == null ||
                                       (!cur.GtnhRoot.Equals(runningRoot, StringComparison.OrdinalIgnoreCase) &&
                                        !cur.Service.HasActiveJob() &&
                                        (watchOnce || daemonCfg.AutoTrackConfiguredRoots));

                    if (shouldSwitch && (watchOnce || daemonCfg.AutoBackupDetectedRoots || IsKnownOrAutoEnabledRoot(cfg, runningRoot)))
                    {
                        SwitchWorkspaceToRoot(holder, runningRoot);
                        if (watchOnce)
                        {
                            initialExitCount = holder.Current?.Scheduler.ExitBackupCompletedCount ?? 0;
                        }
                    }

                    var active = holder.Current;
                    if (active != null && (watchOnce || ShouldAutoWatchDetectedRoot(cfg, daemonCfg, runningRoot)))
                    {
                        if (!active.Scheduler.GetStatus().Enabled)
                        {
                            active.Scheduler.EnableSessionWatchMode();
                        }
                        if (watchOnce && initialExitCount == 0)
                        {
                            initialExitCount = active.Scheduler.ExitBackupCompletedCount;
                        }
                    }
                }
                else if (watchOnce)
                {
                    var cur = holder.Current;
                    if (!seenMcRunning && cur != null && cur.GameGuard.Check(forceRefresh: false).IsRunning)
                    {
                        seenMcRunning = true;
                    }

                    if (!seenMcRunning)
                    {
                        // Launcher started --watch-once before MC: wait up to 90s for MC to appear
                        if ((DateTime.UtcNow - startedUtc) > TimeSpan.FromSeconds(90))
                        {
                            appCts.Cancel();
                            break;
                        }
                    }
                    else
                    {
                        // MC has exited: wait for exit backup cycle or active job to finish, then exit cleanly
                        var scheduler = cur?.Scheduler;
                        var service = cur?.Service;
                        var waitedExit = DateTime.UtcNow;
                        while (!appCts.IsCancellationRequested &&
                               ((service?.HasActiveJob() == true) ||
                                (scheduler != null && (scheduler.IsCycleRunning ||
                                                       (scheduler.ExitBackupCompletedCount == initialExitCount &&
                                                        (DateTime.UtcNow - waitedExit) < TimeSpan.FromSeconds(12))))))
                        {
                            await Task.Delay(500, appCts.Token);
                        }
                        appCts.Cancel();
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }
        }
    }

    private static List<string> CollectKnownRoots(AppConfig? cfg, string? currentRoot)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(currentRoot)) list.Add(currentRoot);
        if (!string.IsNullOrWhiteSpace(cfg?.GtnhRoot)) list.Add(cfg.GtnhRoot);
        if (cfg?.AutoBackupByRoot != null) list.AddRange(cfg.AutoBackupByRoot.Keys);
        if (cfg?.PrimaryBackupDirByRoot != null) list.AddRange(cfg.PrimaryBackupDirByRoot.Keys);
        var nearby = GetNearbyContextCached(false);
        if (nearby.DirectRoot != null) list.Add(nearby.DirectRoot);
        list.AddRange(nearby.LauncherRoots.Select(r => r.Path));
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsKnownOrAutoEnabledRoot(AppConfig? cfg, string root)
    {
        var norm = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (cfg?.AutoBackupByRoot != null)
        {
            foreach (var kv in cfg.AutoBackupByRoot)
            {
                if (kv.Key.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Equals(norm, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        var nearby = GetNearbyContextCached(false);
        if (nearby.DirectRoot != null && nearby.DirectRoot.Equals(norm, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return nearby.LauncherRoots.Any(r => r.Path.Equals(norm, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldAutoWatchDetectedRoot(AppConfig? cfg, SilentDaemonConfig daemonCfg, string root)
    {
        var norm = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (cfg?.AutoBackupByRoot != null)
        {
            foreach (var kv in cfg.AutoBackupByRoot)
            {
                if (kv.Key.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Equals(norm, StringComparison.OrdinalIgnoreCase))
                {
                    // Respect explicit user disable on this root
                    if (!kv.Value.Enabled) return false;
                    return true;
                }
            }
        }
        return daemonCfg.AutoBackupDetectedRoots;
    }

    private static WebApplication BuildWebApp(
        WorkspaceHolder holder,
        SystemMetricsService metricsService,
        AppUpdateService updateService,
        int port,
        Action onRequestAppExit,
        Action onRequestHideUi,
        bool isDaemonActive,
        bool isSilentMode)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        });

        var app = builder.Build();
        var htmlContent = LoadEmbeddedHtml();
        var faviconIco = LoadEmbeddedBytes("GtnhBackupManager.app.ico");
        var faviconPng = LoadEmbeddedBytes("GtnhBackupManager.favicon.png");

        app.MapGet("/", () => Results.Content(htmlContent, "text/html; charset=utf-8"));
        app.MapGet("/favicon.ico", () => Results.File(faviconIco, "image/x-icon"));
        app.MapGet("/favicon.png", () => Results.File(faviconPng, "image/png"));

        app.MapGet("/api/metrics", () => Results.Json(metricsService.GetSnapshot(), ApiJsonOpts));

        app.MapGet("/api/overview", (HttpRequest req) =>
        {
            var forceRefresh = req.Query.ContainsKey("refresh");
            var nearbyCtx = GetNearbyContextCached(forceRefresh);
            var nearbyRoots = nearbyCtx.LauncherRoots;
            var ws = holder.Current;
            if (ws == null)
            {
                return Results.Json(new OverviewResponse(
                    false,
                    string.Empty,
                    string.Empty,
                    new GameStatusInfo(false, "请先选择 Minecraft 游戏目录", new List<string>(), new List<int>()),
                    0,
                    0,
                    string.Empty,
                    0,
                    new List<LiveWorldInfo>(),
                    new List<BackupEntryInfo>(),
                    null,
                    new AutoBackupStatus(false, 15, 12, true, "skip", null, "未配置", null),
                    null,
                    null,
                    nearbyRoots,
                    AppUpdateService.CurrentVersion
                ), ApiJsonOpts);
            }

            var gameStatus = ws.GameGuard.Check(forceRefresh);
            var liveWorlds = ws.Scanner.ScanLiveWorlds();
            var backups = ws.Integrity.EnrichWithIntegrityStatus(ws.Scanner.ScanBackups());

            var rootDrive = Path.GetPathRoot(ws.GtnhRoot) ?? "C:\\";
            long driveFree = 0, driveTotal = 0;
            try
            {
                var di = new DriveInfo(rootDrive);
                if (di.IsReady)
                {
                    driveFree = di.AvailableFreeSpace;
                    driveTotal = di.TotalSize;
                }
            }
            catch { }

            var totalBackupBytes = backups.Sum(b => b.SizeBytes);
            var storageStats = ws.Scanner.CasStore.GetStorageComparison(backups);
            totalBackupBytes = storageStats.TotalActualDiskBytes;

            return Results.Json(new OverviewResponse(
                true,
                ws.GtnhRoot,
                ws.Scanner.PrimaryBackupDir,
                gameStatus,
                driveFree,
                driveTotal,
                rootDrive.TrimEnd('\\'),
                totalBackupBytes,
                liveWorlds,
                backups,
                ws.Service.GetActiveJob(),
                ws.Scheduler.GetStatus(),
                storageStats,
                ws.Service.LastRecoveryNotice,
                nearbyRoots,
                AppUpdateService.CurrentVersion
            ), ApiJsonOpts);
        });

        app.MapPost("/api/settings", (SettingsRequest req) =>
        {
            var cur = holder.Current;
            if (cur != null && cur.Service.HasActiveJob())
            {
                return Results.Conflict(new { error = "正在执行备份或回档任务，请等待完成后再修改目录" });
            }

            var normalizedRoot = NormalizeGameRoot(req.GtnhRoot);
            if (normalizedRoot == null)
            {
                return Results.BadRequest(new { error = "所选目录中未找到 saves 文件夹，请选择包含 saves 的游戏版本根目录（如 .minecraft、versions\\版本名 或整合包实例目录）" });
            }

            var existingCfg = LoadConfig();
            var savedAuto = GetAutoBackupConfigForRoot(existingCfg, normalizedRoot);
            var resolvedBackupDir = ResolveSafeBackupDirForRoot(existingCfg, normalizedRoot, req.PrimaryBackupDir, cur?.GtnhRoot);
            try
            {
                Directory.CreateDirectory(resolvedBackupDir);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = $"无法创建备份目录：{ex.Message}" });
            }

            var ws = CreateWorkspace(normalizedRoot, resolvedBackupDir, savedAuto, existingCfg?.IntegrityCheck);
            ws.Service.CleanupStaleTemps();
            cur?.Scheduler.Dispose();
            cur?.Integrity.Dispose();
            holder.Set(ws);

            var backupByRoot = existingCfg?.PrimaryBackupDirByRoot != null
                ? new Dictionary<string, string>(existingCfg.PrimaryBackupDirByRoot, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var defaultDir = BackupScanner.ResolvePrimaryBackupDir(normalizedRoot, null);
            var isDefaultDir = string.Equals(resolvedBackupDir, defaultDir, StringComparison.OrdinalIgnoreCase);
            if (isDefaultDir)
            {
                backupByRoot.Remove(normalizedRoot.ToLowerInvariant());
            }
            else
            {
                backupByRoot[normalizedRoot.ToLowerInvariant()] = resolvedBackupDir;
            }

            var persistedBackup = isDefaultDir ? null : resolvedBackupDir;
            SaveConfig(new AppConfig(normalizedRoot, persistedBackup, existingCfg?.AutoBackupByRoot, existingCfg?.IntegrityCheck, backupByRoot, existingCfg?.SilentDaemon, existingCfg?.UpdateFeedUrl));

            return Results.Json(new
            {
                ok = true,
                gtnhRoot = ws.GtnhRoot,
                primaryBackupDir = ws.PrimaryBackupDir
            }, ApiJsonOpts);
        });

        app.MapPost("/api/settings/reset", () =>
        {
            var cur = holder.Current;
            if (cur != null && cur.Service.HasActiveJob())
            {
                return Results.Conflict(new { error = "正在执行备份或回档任务，请等待完成后再重置目录" });
            }

            ClearSavedConfigs();
            cur?.Scheduler.Dispose();
            cur?.Integrity.Dispose();

            var next = ResolveInitialWorkspace(null);
            if (next != null)
            {
                next.Service.CleanupStaleTemps();
                holder.Set(next);
                return Results.Json(new
                {
                    ok = true,
                    isConfigured = true,
                    gtnhRoot = next.GtnhRoot,
                    primaryBackupDir = next.PrimaryBackupDir
                }, ApiJsonOpts);
            }

            holder.Set(null);
            return Results.Json(new
            {
                ok = true,
                isConfigured = false,
                gtnhRoot = string.Empty,
                primaryBackupDir = string.Empty
            }, ApiJsonOpts);
        });

        app.MapPost("/api/settings/create-reset-shortcut", () =>
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                exePath = Path.Combine(AppContext.BaseDirectory, "Minecraft时光机.exe");
            }
            var targetDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
            var lnkPath = Path.Combine(targetDir, "一键重置Minecraft时光机目录.lnk");

            var (ok, err) = CreateWindowsResetShortcut(lnkPath, exePath, targetDir);
            if (!ok)
            {
                return Results.BadRequest(new { error = err ?? "创建快捷方式失败" });
            }
            return Results.Json(new { ok = true, shortcutPath = lnkPath }, ApiJsonOpts);
        });

        app.MapGet("/api/discover-roots", (HttpRequest req) =>
        {
            var forceRefresh = req.Query.ContainsKey("refresh");
            var roots = DiscoverGameRoots(forceRefresh);
            return Results.Json(roots, ApiJsonOpts);
        });

        app.MapGet("/api/fs/list", (HttpRequest req) =>
        {
            var rawPath = req.Query["path"].ToString();
            var includeDiscovered = req.Query["includeDiscovered"].ToString() == "1" || string.IsNullOrWhiteSpace(rawPath);
            var (ok, resp, err) = ListFileSystem(rawPath, includeDiscovered);
            if (!ok || resp == null)
            {
                return Results.BadRequest(new { error = err ?? "无法读取目录" });
            }
            return Results.Json(resp, ApiJsonOpts);
        });

        app.MapPost("/api/fs/mkdir", (FsMkdirRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.ParentPath) || !Directory.Exists(req.ParentPath))
            {
                return Results.BadRequest(new { error = "父目录不存在" });
            }
            var name = (req.Name ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(name) ||
                name == "." || name == ".." ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.Contains('/') || name.Contains('\\'))
            {
                return Results.BadRequest(new { error = "文件夹名称无效" });
            }

            try
            {
                var target = Path.GetFullPath(Path.Combine(req.ParentPath, name));
                Directory.CreateDirectory(target);
                return Results.Json(new { ok = true, fullPath = target }, ApiJsonOpts);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = $"创建文件夹失败：{ex.Message}" });
            }
        });

        app.MapPost("/api/backup", (CreateBackupRequest req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var (started, jobId, error) = ws.Service.StartBackup(req);
            if (!started)
            {
                return Results.Conflict(new { error = error ?? "无法启动备份" });
            }
            return Results.Json(new { jobId }, ApiJsonOpts);
        });

        app.MapPost("/api/restore", (RestoreBackupRequest req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var (started, jobId, error) = ws.Service.StartRestore(req);
            if (!started)
            {
                return Results.Conflict(new { error = error ?? "无法启动回档" });
            }
            return Results.Json(new { jobId }, ApiJsonOpts);
        });

        app.MapGet("/api/jobs/{id}", (string id) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.NotFound(new { error = "未配置目录" });

            var job = ws.Service.GetJob(id);
            return job == null
                ? Results.NotFound(new { error = "未找到任务" })
                : Results.Json(job, ApiJsonOpts);
        });

        app.MapPost("/api/backups/note", (UpdateNoteRequest req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            if (string.IsNullOrWhiteSpace(req.BackupId))
            {
                return Results.BadRequest(new { error = "缺少备份 ID" });
            }
            var ok = ws.Scanner.UpdateNote(req.BackupId, req.Note ?? string.Empty);
            return ok
                ? Results.Ok(new { ok = true })
                : Results.NotFound(new { error = "未找到对应备份" });
        });

        app.MapDelete("/api/backups/{id}", (string id) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var (ok, error) = ws.Service.DeleteBackup(id);
            if (!ok)
            {
                return Results.Conflict(new { error = error ?? "删除失败" });
            }
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/open-path", (OpenPathRequest req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            if (string.IsNullOrWhiteSpace(req.Path))
            {
                return Results.BadRequest(new { error = "路径为空" });
            }

            var target = Path.GetFullPath(req.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!IsUnderAllowedRoot(target, ws.GtnhRoot) &&
                !IsUnderAllowedRoot(target, ws.PrimaryBackupDir))
            {
                return Results.BadRequest(new { error = "仅允许打开游戏目录或备份目录内路径" });
            }

            if (!File.Exists(target) && !Directory.Exists(target))
            {
                Directory.CreateDirectory(target);
            }

            try
            {
                var psi = req.SelectItem
                    ? new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true }
                    : new ProcessStartInfo("explorer.exe", $"\"{target}\"") { UseShellExecute = true };
                Process.Start(psi);
                return Results.Ok(new { ok = true });
            }
            catch (Exception ex)
            {
                return Results.Problem($"打开资源管理器失败：{ex.Message}");
            }
        });

        app.MapPost("/api/autobackup/config", (AutoBackupConfig req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var status = ws.Scheduler.UpdateConfig(req);
            var cleanCfg = new AutoBackupConfig(status.Enabled, status.IntervalMinutes, status.MaxKeepCount, status.BackupOnGameExit, status.DuplicatePolicy, status.StorageFormat);

            var existingCfg = LoadConfig();
            var map = existingCfg?.AutoBackupByRoot != null
                ? new Dictionary<string, AutoBackupConfig>(existingCfg.AutoBackupByRoot, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, AutoBackupConfig>(StringComparer.OrdinalIgnoreCase);
            map[ws.GtnhRoot.ToLowerInvariant()] = cleanCfg;

            SaveConfig(new AppConfig(existingCfg?.GtnhRoot ?? ws.GtnhRoot, existingCfg?.PrimaryBackupDir, map, existingCfg?.IntegrityCheck, existingCfg?.PrimaryBackupDirByRoot, existingCfg?.SilentDaemon, existingCfg?.UpdateFeedUrl));
            return Results.Json(new { ok = true, autoBackup = status }, ApiJsonOpts);
        });

        app.MapPost("/api/autobackup/trigger", async () =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var (ok, created, skippedDup, msg) = await ws.Scheduler.TriggerNowAsync();
            return Results.Json(new
            {
                ok,
                created,
                skippedDuplicate = skippedDup,
                message = msg,
                autoBackup = ws.Scheduler.GetStatus()
            }, ApiJsonOpts);
        });

        app.MapGet("/api/restore/preflight", (HttpRequest req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var backupId = req.Query["backupId"].ToString();
            var mode = req.Query["mode"].ToString();
            if (string.IsNullOrWhiteSpace(backupId))
            {
                return Results.BadRequest(new { error = "缺少 backupId 参数" });
            }
            var preflight = ws.Service.EstimateRestorePreflight(backupId, string.IsNullOrWhiteSpace(mode) ? "full" : mode);
            return Results.Json(preflight, ApiJsonOpts);
        });

        app.MapGet("/api/integrity/status", () =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            return Results.Json(ws.Integrity.GetStatus(), ApiJsonOpts);
        });

        app.MapPost("/api/integrity/check", async (HttpRequest req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            string? backupId = null;
            try
            {
                if (req.ContentLength > 0)
                {
                    using var doc = await JsonDocument.ParseAsync(req.Body);
                    if (doc.RootElement.TryGetProperty("backupId", out var p) && p.ValueKind == JsonValueKind.String)
                    {
                        backupId = p.GetString();
                    }
                }
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(backupId))
            {
                var entry = ws.Scanner.TryGetBackup(backupId) ?? ws.Scanner.ScanBackups().FirstOrDefault(b => b.Id == backupId);
                if (entry == null) return Results.NotFound(new { error = "未找到对应备份" });
                var item = await Task.Run(() => ws.Integrity.VerifySingleBackup(entry));
                return Results.Json(new { ok = item.Status == "ok", item }, ApiJsonOpts);
            }

            var report = await ws.Integrity.VerifyAllBackupsAsync();
            return Results.Json(new { ok = report.CorruptedCount == 0, report }, ApiJsonOpts);
        });

        app.MapPost("/api/integrity/repair", async (HttpRequest req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            string? backupId = null;
            try
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                if (doc.RootElement.TryGetProperty("backupId", out var p) && p.ValueKind == JsonValueKind.String)
                {
                    backupId = p.GetString();
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(backupId))
            {
                return Results.BadRequest(new { error = "缺少 backupId 参数" });
            }

            var repair = await Task.Run(() => ws.Integrity.TryAutoRepair(backupId));
            return Results.Json(repair, ApiJsonOpts);
        });

        app.MapPost("/api/integrity/config", (IntegrityCheckConfig req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var updated = ws.Integrity.UpdateConfig(req);
            return Results.Json(new { ok = true, config = updated }, ApiJsonOpts);
        });

        app.MapGet("/api/backups/{id}/preview", async (string id) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var entry = ws.Scanner.TryGetBackup(id) ?? ws.Scanner.ScanBackups().FirstOrDefault(b => b.Id == id);
            if (entry == null) return Results.NotFound(new { error = "未找到对应备份" });

            var preview = await Task.Run(() => ws.Preview.PreviewBackup(entry));
            return Results.Json(preview, ApiJsonOpts);
        });

        app.MapGet("/api/worlds/{worldName}/preview", async (string worldName) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var preview = await Task.Run(() => ws.Preview.PreviewLiveWorld(worldName));
            return Results.Json(preview, ApiJsonOpts);
        });

        app.MapGet("/api/backups/diff", async (HttpRequest req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var baseId = req.Query["baseId"].ToString();
            var targetId = req.Query["targetId"].ToString();
            if (string.IsNullOrWhiteSpace(baseId) || string.IsNullOrWhiteSpace(targetId))
            {
                return Results.BadRequest(new { error = "请选择两个需要比较的备份" });
            }
            if (string.Equals(baseId, targetId, StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { error = "基准备份与目标备份不能相同" });
            }

            try
            {
                var diff = await Task.Run(() => ws.Diff.Compare(baseId, targetId));
                return Results.Json(diff, ApiJsonOpts);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = $"差异比较失败：{ex.Message}" });
            }
        });

        app.MapGet("/api/storage/stats", () =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var backups = ws.Scanner.ScanBackups();
            var stats = ws.Scanner.CasStore.GetStorageComparison(backups);
            return Results.Json(stats, ApiJsonOpts);
        });

        app.MapGet("/api/backups/duplicates", () =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var scan = ws.Scanner.ScanDuplicates();
            return Results.Json(scan, ApiJsonOpts);
        });

        app.MapPost("/api/backups/dedupe", (DedupeDeleteRequest req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            var (ok, deletedCount, freedBytes, error) = ws.Service.DedupeDeleteBackups(req.BackupIds);
            if (!ok)
            {
                return Results.Conflict(new { error = error ?? "清理重复备份失败" });
            }
            return Results.Json(new { ok = true, deletedCount, freedBytes }, ApiJsonOpts);
        });

        app.MapPost("/api/game/stop", async (StopGameRequest req) =>
        {
            var ws = holder.Current;
            if (ws == null) return Results.BadRequest(new { error = "请先配置游戏目录" });

            if (ws.Service.HasActiveJob())
            {
                return Results.Conflict(new { error = "正在执行备份或回档任务，请稍候再试" });
            }

            var (stopped, message, logs) = await ws.GameGuard.StopGameAsync(req.Force, gracefulWaitSeconds: 10);
            var gameStatus = ws.GameGuard.Check(forceRefresh: true);
            return Results.Json(new { ok = stopped, message, logs, gameStatus }, ApiJsonOpts);
        });

        app.MapGet("/api/daemon/status", () =>
        {
            var ws = holder.Current;
            var cfg = LoadConfig();
            var dCfg = cfg?.SilentDaemon ?? new SilentDaemonConfig();
            var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Minecraft时光机.exe");
            var nearby = GetNearbyContextCached(false);
            var rootArg = (nearby.LauncherRoots.Count <= 1 && ws != null) ? $" --root \"{ws.GtnhRoot}\"" : string.Empty;
            var watchCmd = $"\"{exePath}\" --silent --watch-once{rootArg}";
            return Results.Json(new SilentDaemonStatus(
                RunAtStartup: SilentDaemonHost.GetRunAtStartupEnabled(),
                AutoTrackConfiguredRoots: dCfg.AutoTrackConfiguredRoots,
                IsDaemonActive: isDaemonActive,
                ExePath: exePath,
                WatchOnceCommand: watchCmd,
                AutoBackupDetectedRoots: dCfg.AutoBackupDetectedRoots
            ), ApiJsonOpts);
        });

        app.MapPost("/api/daemon/config", (SilentDaemonConfig req) =>
        {
            var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Minecraft时光机.exe");
            var ok = SilentDaemonHost.SetRunAtStartup(req.RunAtStartup, exePath);
            var curCfg = LoadConfig();
            var clean = new SilentDaemonConfig(req.RunAtStartup, req.AutoTrackConfiguredRoots, req.AutoBackupDetectedRoots);
            SaveConfig(new AppConfig(
                curCfg?.GtnhRoot ?? holder.Current?.GtnhRoot,
                curCfg?.PrimaryBackupDir,
                curCfg?.AutoBackupByRoot,
                curCfg?.IntegrityCheck,
                curCfg?.PrimaryBackupDirByRoot,
                clean,
                curCfg?.UpdateFeedUrl));
            return Results.Json(new
            {
                ok,
                runAtStartup = SilentDaemonHost.GetRunAtStartupEnabled(),
                autoTrackConfiguredRoots = clean.AutoTrackConfiguredRoots,
                autoBackupDetectedRoots = clean.AutoBackupDetectedRoots
            }, ApiJsonOpts);
        });

        List<string> CollectAllRootsForUpdate(AppConfig? cfg, string? currentRoot)
        {
            var roots = CollectKnownRoots(cfg, currentRoot);
            roots.AddRange(DiscoverGameRoots(false).Select(r => r.Path));
            return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        app.MapGet("/api/update/check", async (HttpRequest req, CancellationToken ct) =>
        {
            var force = req.Query.ContainsKey("force");
            var cfg = LoadConfig();
            var allRoots = CollectAllRootsForUpdate(cfg, holder.Current?.GtnhRoot);
            var res = await updateService.CheckForUpdateAsync(cfg?.UpdateFeedUrl, force, null, allRoots, ct);
            return Results.Json(res, ApiJsonOpts);
        });

        app.MapGet("/api/update/status", () =>
        {
            return Results.Json(updateService.GetApplyStatus(), ApiJsonOpts);
        });

        app.MapPost("/api/update/apply", () =>
        {
            var cfg = LoadConfig();
            var allRoots = CollectAllRootsForUpdate(cfg, holder.Current?.GtnhRoot);
            var (started, err) = updateService.StartApplyUpdate(
                () => holder.Current?.Service.HasActiveJob() == true,
                onRequestAppExit,
                isSilentMode,
                allRoots);
            if (!started)
            {
                return Results.Conflict(new { error = err ?? "无法启动更新" });
            }
            return Results.Json(new { ok = true, status = updateService.GetApplyStatus() }, ApiJsonOpts);
        });

        app.MapPost("/api/daemon/hide", () =>
        {
            if (!isDaemonActive)
            {
                return Results.BadRequest(new { error = "当前以独立端口模式运行，不支持转入后台托盘" });
            }
            onRequestHideUi();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/shutdown", () =>
        {
            var ws = holder.Current;
            if (ws != null && ws.Service.HasActiveJob())
            {
                return Results.Conflict(new { error = "正在执行备份或回档任务，请等待完成后再退出" });
            }

            _ = Task.Run(async () =>
            {
                await Task.Delay(150);
                onRequestAppExit();
            });
            return Results.Ok(new { ok = true });
        });

        return app;
    }

    private static Workspace CreateWorkspace(
        string gtnhRoot,
        string? primaryBackupDir,
        AutoBackupConfig? autoBackupConfig = null,
        IntegrityCheckConfig? integrityConfig = null)
    {
        var guard = new GameGuard(gtnhRoot);
        var scanner = new BackupScanner(gtnhRoot, primaryBackupDir);
        try
        {
            Directory.CreateDirectory(scanner.PrimaryBackupDir);
        }
        catch { }
        var service = new BackupService(gtnhRoot, guard, scanner, primaryBackupDir);
        var integrity = new IntegrityCheckService(
            gtnhRoot,
            scanner,
            () => service.HasActiveJob(),
            integrityConfig,
            updatedCfg =>
            {
                var curCfg = LoadConfig();
                SaveConfig(new AppConfig(curCfg?.GtnhRoot ?? gtnhRoot, curCfg?.PrimaryBackupDir, curCfg?.AutoBackupByRoot, updatedCfg, curCfg?.PrimaryBackupDirByRoot, curCfg?.SilentDaemon, curCfg?.UpdateFeedUrl));
            });
        service.SetIntegrityService(integrity);
        var scheduler = new AutoBackupScheduler(gtnhRoot, guard, scanner, service, autoBackupConfig);
        var preview = new WorldPreviewService(gtnhRoot, scanner);
        var diff = new BackupDiffService(gtnhRoot, scanner, preview);
        return new Workspace(gtnhRoot, scanner.PrimaryBackupDir, guard, scanner, service, scheduler, integrity, preview, diff);
    }

    private static AutoBackupConfig? GetAutoBackupConfigForRoot(AppConfig? cfg, string rootPath)
    {
        if (cfg?.AutoBackupByRoot == null) return null;
        var norm = rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var kv in cfg.AutoBackupByRoot)
        {
            if (kv.Key.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Equals(norm, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }
        return null;
    }

    public static bool IsBackupDirInsideAnotherGameInstance(string backupDir, string currentGameRoot)
    {
        try
        {
            var normBackup = Path.GetFullPath(backupDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normRoot = Path.GetFullPath(currentGameRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            var cur = new DirectoryInfo(normBackup);
            for (var depth = 0; depth < 3 && cur != null; depth++)
            {
                var curPath = cur.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!curPath.Equals(normRoot, StringComparison.OrdinalIgnoreCase) &&
                    Directory.Exists(Path.Combine(curPath, "saves")))
                {
                    return true;
                }
                cur = cur.Parent;
            }
        }
        catch { }
        return false;
    }

    public static string ResolveSafeBackupDirForRoot(
        AppConfig? cfg,
        string normalizedRoot,
        string? requestedBackupDir,
        string? previousRoot = null)
    {
        var normRoot = Path.GetFullPath(normalizedRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var defaultDir = BackupScanner.ResolvePrimaryBackupDir(normRoot, null);

        bool IsCrossInstanceContaminated(string candidatePath)
        {
            if (IsBackupDirInsideAnotherGameInstance(candidatePath, normRoot))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(previousRoot))
            {
                var normPrev = Path.GetFullPath(previousRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!normPrev.Equals(normRoot, StringComparison.OrdinalIgnoreCase) &&
                    IsUnderAllowedRoot(candidatePath, normPrev))
                {
                    return true;
                }
            }
            return false;
        }

        if (!string.IsNullOrWhiteSpace(requestedBackupDir) &&
            !string.Equals(requestedBackupDir.Trim(), "MinecraftBackups", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(requestedBackupDir.Trim(), "备份存档", StringComparison.OrdinalIgnoreCase))
        {
            var candidate = BackupScanner.ResolvePrimaryBackupDir(normRoot, requestedBackupDir);
            return IsCrossInstanceContaminated(candidate) ? defaultDir : candidate;
        }

        if (cfg?.PrimaryBackupDirByRoot != null)
        {
            foreach (var kv in cfg.PrimaryBackupDirByRoot)
            {
                var kNorm = kv.Key.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (kNorm.Equals(normRoot, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    var candidate = BackupScanner.ResolvePrimaryBackupDir(normRoot, kv.Value);
                    if (!IsCrossInstanceContaminated(candidate)) return candidate;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(cfg?.PrimaryBackupDir) &&
            !string.IsNullOrWhiteSpace(cfg.GtnhRoot) &&
            string.Equals(
                cfg.GtnhRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                normRoot,
                StringComparison.OrdinalIgnoreCase))
        {
            var candidate = BackupScanner.ResolvePrimaryBackupDir(normRoot, cfg.PrimaryBackupDir);
            if (!IsCrossInstanceContaminated(candidate)) return candidate;
        }

        return defaultDir;
    }

    private static Workspace? ResolveInitialWorkspace(string? explicitRoot)
    {
        var saved = LoadConfig();

        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            var normalized = NormalizeGameRoot(explicitRoot);
            if (normalized == null) return null;
            var safeBackup = ResolveSafeBackupDirForRoot(saved, normalized, null);
            return CreateWorkspace(normalized, safeBackup, GetAutoBackupConfigForRoot(saved, normalized), saved?.IntegrityCheck);
        }

        var nearby = GetNearbyContextCached(true);
        string? autoRoot = nearby.DirectRoot;
        if (autoRoot == null && nearby.LauncherRoots.Count > 0)
        {
            // Placed in a multi-version launcher folder: prefer saved root if it belongs to this launcher,
            // otherwise prefer a currently running version, else the most recently played version.
            var savedNorm = !string.IsNullOrWhiteSpace(saved?.GtnhRoot) ? NormalizeGameRoot(saved.GtnhRoot) : null;
            if (savedNorm != null && nearby.LauncherRoots.Any(r => r.Path.Equals(savedNorm, StringComparison.OrdinalIgnoreCase)))
            {
                autoRoot = savedNorm;
            }
            else
            {
                autoRoot = TryFindRunningRootAmong(nearby.LauncherRoots.Select(r => r.Path).ToList())
                           ?? nearby.LauncherRoots[0].Path;
            }
        }

        if (autoRoot != null)
        {
            var safeBackup = ResolveSafeBackupDirForRoot(saved, autoRoot, null);
            return CreateWorkspace(autoRoot, safeBackup, GetAutoBackupConfigForRoot(saved, autoRoot), saved?.IntegrityCheck);
        }

        if (saved?.GtnhRoot != null)
        {
            var normalized = NormalizeGameRoot(saved.GtnhRoot);
            if (normalized != null)
            {
                var safeBackup = ResolveSafeBackupDirForRoot(saved, normalized, null);
                // Auto-heal mismatched config on disk if saved.PrimaryBackupDir pointed to a different MC instance
                if (!string.IsNullOrWhiteSpace(saved.PrimaryBackupDir))
                {
                    var rawResolved = BackupScanner.ResolvePrimaryBackupDir(normalized, saved.PrimaryBackupDir);
                    if (!string.Equals(rawResolved, safeBackup, StringComparison.OrdinalIgnoreCase))
                    {
                        var defaultDir = BackupScanner.ResolvePrimaryBackupDir(normalized, null);
                        var persisted = string.Equals(safeBackup, defaultDir, StringComparison.OrdinalIgnoreCase) ? null : safeBackup;
                        SaveConfig(new AppConfig(normalized, persisted, saved.AutoBackupByRoot, saved.IntegrityCheck, saved.PrimaryBackupDirByRoot, saved.SilentDaemon, saved.UpdateFeedUrl));
                    }
                }
                return CreateWorkspace(normalized, safeBackup, GetAutoBackupConfigForRoot(saved, normalized), saved.IntegrityCheck);
            }
        }

        return null;
    }

    private static string? TryFindRunningRootAmong(List<string> candidateRoots)
    {
        if (candidateRoots.Count == 0) return null;
        var procs = new List<Process>();
        try
        {
            procs.AddRange(Process.GetProcessesByName("java"));
            procs.AddRange(Process.GetProcessesByName("javaw"));
            foreach (var p in procs)
            {
                if (NativeProcessReader.TryGetProcessCommandLine(p.Id, out var cmd))
                {
                    var inferred = NativeProcessReader.TryInferGameRootFromCommandLine(cmd, candidateRoots);
                    if (inferred != null) return inferred;
                }
            }
        }
        catch { }
        finally
        {
            foreach (var p in procs)
            {
                try { p.Dispose(); } catch { }
            }
        }
        return null;
    }

    private static NearbyDetectionResult GetNearbyContextCached(bool forceRefresh)
    {
        lock (DiscoverCacheLock)
        {
            if (!forceRefresh && _nearbyCache != null && (DateTimeOffset.UtcNow - _nearbyCacheAt) < TimeSpan.FromSeconds(5))
            {
                return _nearbyCache;
            }
        }
        var fresh = GameRootDiscovery.DetectNearbyContext();
        lock (DiscoverCacheLock)
        {
            _nearbyCache = fresh;
            _nearbyCacheAt = DateTimeOffset.UtcNow;
        }
        return fresh;
    }

    private static string? NormalizeGameRoot(string? inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath)) return null;
        try
        {
            var trimmed = inputPath.Trim().Trim('"');
            var full = Path.GetFullPath(trimmed).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!Directory.Exists(full)) return null;

            // If user picked "...\saves", walk up one level.
            if (Path.GetFileName(full).Equals("saves", StringComparison.OrdinalIgnoreCase))
            {
                var parent = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(Path.Combine(parent, "saves")))
                {
                    return parent;
                }
            }

            if (Directory.Exists(Path.Combine(full, "saves")))
            {
                return full;
            }

            // MultiMC / Prism instance folder containing minecraft\saves or .minecraft\saves
            foreach (var sub in new[] { "minecraft", ".minecraft" })
            {
                var child = Path.Combine(full, sub);
                if (Directory.Exists(Path.Combine(child, "saves")))
                {
                    return child;
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsUnderAllowedRoot(string target, string root)
    {
        var cleanRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return target.Equals(cleanRoot, StringComparison.OrdinalIgnoreCase) ||
               target.StartsWith(cleanRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetLocalConfigPath() =>
        Path.Combine(AppContext.BaseDirectory, "mc-backup-config.json");

    private static string GetLegacyLocalConfigPath() =>
        Path.Combine(AppContext.BaseDirectory, "gtnh-backup-config.json");

    private static string GetRoamingFallbackConfigPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "McBackupManager", "config.json");

    private static string GetLegacyRoamingConfigPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GtnhBackupManager", "config.json");

    private static AppConfig? LoadConfig()
    {
        foreach (var path in new[]
        {
            GetLocalConfigPath(),
            GetRoamingFallbackConfigPath(),
            GetLegacyLocalConfigPath(),
            GetLegacyRoamingConfigPath()
        })
        {
            if (!File.Exists(path)) continue;
            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, ConfigJsonOpts);
                if (cfg != null) return cfg;
            }
            catch { }
        }
        return null;
    }

    private static List<DetectedRootInfo> DiscoverGameRoots(bool forceRefresh = false)
    {
        lock (DiscoverCacheLock)
        {
            if (!forceRefresh && _discoverCache != null && (DateTimeOffset.UtcNow - _discoverCacheAt) < TimeSpan.FromSeconds(10))
            {
                return _discoverCache;
            }
        }
        var fresh = GameRootDiscovery.DiscoverAllGameRoots();
        lock (DiscoverCacheLock)
        {
            _discoverCache = fresh;
            _discoverCacheAt = DateTimeOffset.UtcNow;
        }
        return fresh;
    }

    private static int CountLiveWorldsQuick(string rootPath) =>
        GameRootDiscovery.QuickInspectRoot(rootPath).WorldCount;

    private static void SaveConfig(AppConfig config)
    {
        var json = JsonSerializer.Serialize(config, ConfigJsonOpts);
        foreach (var path in new[] { GetLocalConfigPath(), GetRoamingFallbackConfigPath() })
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, json, Encoding.UTF8);
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch { }
        }
    }

    private static void ClearSavedConfigs()
    {
        foreach (var path in new[]
        {
            GetLocalConfigPath(),
            GetRoamingFallbackConfigPath(),
            GetLegacyLocalConfigPath(),
            GetLegacyRoamingConfigPath()
        })
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }

    private static (bool Ok, string? Error) CreateWindowsResetShortcut(string lnkPath, string exePath, string workDir)
    {
        try
        {
            static string PsEscape(string s) => s.Replace("'", "''");
            var script = "$ws = New-Object -ComObject WScript.Shell; " +
                         $"$sc = $ws.CreateShortcut('{PsEscape(lnkPath)}'); " +
                         $"$sc.TargetPath = '{PsEscape(exePath)}'; " +
                         "$sc.Arguments = '--reset-config'; " +
                         $"$sc.WorkingDirectory = '{PsEscape(workDir)}'; " +
                         "$sc.Description = '一键重置 Minecraft时光机 目录配置'; " +
                         "$sc.Save()";
            var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -EncodedCommand {encoded}",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return (false, "无法启动 PowerShell 创建快捷方式");
            var stderr = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, "创建快捷方式超时");
            }
            if (proc.ExitCode != 0 || !File.Exists(lnkPath))
            {
                return (false, string.IsNullOrWhiteSpace(stderr) ? "快捷方式写入失败" : stderr.Trim());
            }
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static readonly HashSet<string> McHintFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".minecraft", "minecraft", "versions", "PCL", "HMCL", "BakaXL",
        "PrismLauncher", "MultiMC", "instances", "CurseForge", "saves", "MinecraftBackups", "备份存档"
    };

    private static (bool Ok, FsListResponse? Response, string? Error) ListFileSystem(string? rawPath, bool includeDiscovered)
    {
        var drives = new List<FsDriveInfo>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable)) continue;
                var name = d.RootDirectory.FullName;
                var label = string.IsNullOrWhiteSpace(d.VolumeLabel)
                    ? name.TrimEnd('\\')
                    : $"{name.TrimEnd('\\')} ({d.VolumeLabel})";
                drives.Add(new FsDriveInfo(name, label));
            }
        }
        catch { }

        var discovered = includeDiscovered ? DiscoverGameRoots() : new List<DetectedRootInfo>();

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            var driveEntries = drives.Select(d =>
            {
                var hasSaves = Directory.Exists(Path.Combine(d.Path, "saves"));
                var worldCount = hasSaves ? CountLiveWorldsQuick(d.Path) : 0;
                var hasNested = Directory.Exists(Path.Combine(d.Path, ".minecraft", "saves")) ||
                                Directory.Exists(Path.Combine(d.Path, ".minecraft", "versions")) ||
                                Directory.Exists(Path.Combine(d.Path, "PCL", ".minecraft", "versions")) ||
                                Directory.Exists(Path.Combine(d.Path, "Game", "PCL", ".minecraft", "versions"));
                return new FsDirEntry(d.Label, d.Path, hasSaves, worldCount, hasNested, hasNested);
            }).ToList();

            return (true, new FsListResponse(
                string.Empty,
                null,
                false,
                null,
                new List<string>(),
                drives,
                discovered,
                driveEntries
            ), null);
        }

        string full;
        try
        {
            var cleaned = rawPath.Trim().Trim('"');
            if (cleaned.Length == 2 && char.IsLetter(cleaned[0]) && cleaned[1] == ':')
            {
                cleaned += Path.DirectorySeparatorChar;
            }
            full = Path.GetFullPath(cleaned);
        }
        catch
        {
            return (false, null, "路径格式无效");
        }

        if (!Directory.Exists(full))
        {
            return (false, null, $"目录不存在：{full}");
        }

        var parentDir = Directory.GetParent(full);
        var parentPath = parentDir != null ? parentDir.FullName : string.Empty;

        var normalized = NormalizeGameRoot(full);
        var currentValid = normalized != null;
        var worldNames = new List<string>();
        if (normalized != null)
        {
            try
            {
                var savesDir = Path.Combine(normalized, "saves");
                foreach (var wDir in Directory.EnumerateDirectories(savesDir))
                {
                    var wName = Path.GetFileName(wDir);
                    if (wName.Equals("NEI", StringComparison.OrdinalIgnoreCase) || wName.StartsWith('.')) continue;
                    if (File.Exists(Path.Combine(wDir, "level.dat")))
                    {
                        worldNames.Add(wName);
                        if (worldNames.Count >= 5) break;
                    }
                }
            }
            catch { }
        }

        var entries = new List<FsDirEntry>();
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(full))
            {
                try
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Recovery", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var hasSaves = GameRootDiscovery.IsValidGameRoot(sub, requireMcFingerprint: true);
                    var worldCount = hasSaves ? CountLiveWorldsQuick(sub) : 0;
                    var hasNestedMc = Directory.Exists(Path.Combine(sub, "minecraft", "saves")) ||
                                      Directory.Exists(Path.Combine(sub, ".minecraft", "saves")) ||
                                      Directory.Exists(Path.Combine(sub, ".minecraft", "versions")) ||
                                      Directory.Exists(Path.Combine(sub, "versions"));
                    var isMcHint = McHintFolderNames.Contains(name) ||
                                   name.Contains("Minecraft", StringComparison.OrdinalIgnoreCase);

                    entries.Add(new FsDirEntry(name, sub, hasSaves, worldCount, hasNestedMc, isMcHint));
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            return (false, null, $"无法读取目录内容：{ex.Message}");
        }

        var sortedEntries = entries
            .OrderByDescending(e => e.HasSaves)
            .ThenByDescending(e => e.HasNestedMc)
            .ThenByDescending(e => e.IsMcHint)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return (true, new FsListResponse(
            full,
            parentPath,
            currentValid,
            normalized,
            worldNames,
            drives,
            discovered,
            sortedEntries
        ), null);
    }

    private static (string? ExplicitRoot, int Port, bool NoBrowser, bool Silent, bool WatchOnce, bool ResetConfig) ParseArgs(string[] args)
    {
        string? root = null;
        int port = 0;
        bool noBrowser = false;
        bool silent = false;
        bool watchOnce = false;
        bool resetConfig = false;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--root", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                root = args[++i];
            }
            else if (args[i].Equals("--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length &&
                     int.TryParse(args[i + 1], out var parsedPort))
            {
                port = parsedPort;
                i++;
            }
            else if (args[i].Equals("--no-browser", StringComparison.OrdinalIgnoreCase))
            {
                noBrowser = true;
            }
            else if (args[i].Equals("--silent", StringComparison.OrdinalIgnoreCase))
            {
                silent = true;
            }
            else if (args[i].Equals("--watch-once", StringComparison.OrdinalIgnoreCase))
            {
                watchOnce = true;
            }
            else if (args[i].Equals("--reset-config", StringComparison.OrdinalIgnoreCase))
            {
                resetConfig = true;
            }
        }

        return (root, port, noBrowser, silent, watchOnce, resetConfig);
    }

    private static string LoadEmbeddedHtml()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("GtnhBackupManager.index.html")
                           ?? throw new InvalidOperationException("缺少内嵌网页资源 GtnhBackupManager.index.html");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static byte[] LoadEmbeddedBytes(string logicalName)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(logicalName)
                           ?? throw new InvalidOperationException($"缺少内嵌资源 {logicalName}");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
