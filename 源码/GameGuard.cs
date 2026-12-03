using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GtnhBackupManager;

/// <summary>
/// Detects whether Minecraft is currently running in the target instance directory,
/// and provides controlled graceful/force shutdown of strictly instance-matched Java game processes.
/// </summary>
public sealed class GameGuard
{
    private static readonly string[] MinecraftCmdSignatures =
    {
        "--gameDir",
        "net.minecraft.",
        "net.minecraft.launchwrapper",
        "cpw.mods.",
        "net.fabricmc.",
        "org.quiltmc.",
        "net.neoforged.",
        "org.prismlauncher.",
        "org.multimc.",
        "minecraft.jar",
        "lwjgl",
        "-Dminecraft.applet.TargetDirectory"
    };

    private static readonly Regex GameDirArgRegex = new(
        @"(?:--gameDir\s+|(?:-Dminecraft\.applet\.TargetDirectory=))(?:\""([^\""]+)\""|'([^']+)'|(\S+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _gtnhRoot;
    private readonly object _cacheLock = new();
    private GameStatusInfo? _cachedStatus;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

    public GameGuard(string gtnhRoot)
    {
        _gtnhRoot = Path.GetFullPath(gtnhRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public GameStatusInfo Check(bool forceRefresh = false)
    {
        lock (_cacheLock)
        {
            if (!forceRefresh && _cachedStatus != null && (DateTimeOffset.UtcNow - _cachedAt) < TimeSpan.FromSeconds(2.5))
            {
                return _cachedStatus;
            }
        }

        var signals = new List<string>();
        var pids = new List<int>();
        var matchedProcs = new List<GameProcessInfo>();

        // Signal 1: Exclusive open test on active Minecraft / Forge / ModLoader log files (1.2.2 ~ 1.21+).
        foreach (var relLog in new[]
        {
            Path.Combine("logs", "latest.log"),
            Path.Combine("logs", "debug.log"),
            Path.Combine("logs", "fml-client-latest.log"),
            "ForgeModLoader-client-0.log",
            "ModLoader.txt"
        })
        {
            var fullLog = Path.Combine(_gtnhRoot, relLog);
            if (IsFileLocked(fullLog))
            {
                signals.Add($"日志文件正被游戏占用 ({relLog})");
            }
        }

        // Signal 2: Exclusive open test on session.lock inside each world folder.
        var savesDir = Path.Combine(_gtnhRoot, "saves");
        if (Directory.Exists(savesDir))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(savesDir))
                {
                    var name = Path.GetFileName(dir);
                    if (name.Equals("NEI", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.')) continue;
                    var sessionLock = Path.Combine(dir, "session.lock");
                    if (IsFileLocked(sessionLock))
                    {
                        signals.Add($"存档文件锁正被占用 (saves/{name}/session.lock)");
                    }
                }
            }
            catch { }
        }

        // Signal 3: Check running java / javaw processes that match BOTH Minecraft signatures AND this exact instance directory.
        try
        {
            var hasJava = Process.GetProcessesByName("java").Length > 0 ||
                          Process.GetProcessesByName("javaw").Length > 0;
            if (hasJava)
            {
                pids = FindMatchingGamePids();
                foreach (var pid in pids)
                {
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        var title = string.IsNullOrWhiteSpace(p.MainWindowTitle) ? null : p.MainWindowTitle;
                        matchedProcs.Add(new GameProcessInfo(pid, p.ProcessName, title));
                    }
                    catch
                    {
                        matchedProcs.Add(new GameProcessInfo(pid, "java", null));
                    }
                }
                if (pids.Count > 0)
                {
                    signals.Add($"检测到关联当前实例的 Minecraft 进程 (PID: {string.Join(", ", pids)})");
                }
            }
        }
        catch { }

        var isRunning = signals.Count > 0;
        var summary = isRunning
            ? "检测到游戏正在运行，请先正常关闭游戏后再执行操作（回档可选择自动正常关闭）"
            : "游戏未运行，可安全执行备份与回档";

        var result = new GameStatusInfo(isRunning, summary, signals, pids, matchedProcs);
        lock (_cacheLock)
        {
            _cachedStatus = result;
            _cachedAt = DateTimeOffset.UtcNow;
        }
        return result;
    }

    public async Task<(bool Stopped, string Message, List<string> Logs)> StopGameAsync(bool allowForceKill, int gracefulWaitSeconds = 10)
    {
        var logs = new List<string>();
        var pids = FindMatchingGamePids();

        if (pids.Count == 0)
        {
            var status = Check(forceRefresh: true);
            if (!status.IsRunning)
            {
                logs.Add("游戏当前未运行，无需关闭");
                return (true, "游戏当前未运行", logs);
            }

            var reason = "未找到关联当前实例的 Minecraft Java 进程，但文件仍被占用：" + string.Join("；", status.Signals);
            logs.Add(reason);
            return (false, reason, logs);
        }

        logs.Add($"发现关联当前实例的 Minecraft 进程：{string.Join(", ", pids)}");

        // Phase 1: Graceful close via CloseMainWindow()
        foreach (var pid in pids)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (!IsJavaProcessName(proc.ProcessName)) continue;
                if (proc.MainWindowHandle != IntPtr.Zero)
                {
                    proc.CloseMainWindow();
                    logs.Add($"已向游戏窗口发送正常关闭请求 (PID {pid})，等待安全退出...");
                }
                else
                {
                    logs.Add($"进程 PID {pid} 无主窗口句柄，跳过窗口关闭等待");
                }
            }
            catch (ArgumentException) { }
            catch (Exception ex)
            {
                logs.Add($"向 PID {pid} 发送关闭信号时出现异常：{ex.Message}");
            }
        }

        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(1, gracefulWaitSeconds));
        var remaining = pids.Where(IsTargetJavaAlive).ToList();
        while (remaining.Count > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(300);
            remaining = remaining.Where(IsTargetJavaAlive).ToList();
        }

        if (remaining.Count == 0)
        {
            logs.Add("游戏窗口已正常退出");
        }
        else
        {
            if (!allowForceKill)
            {
                var msg = $"游戏窗口在 {gracefulWaitSeconds} 秒内未正常退出（PID: {string.Join(", ", remaining)}）。为防止丢失未保存进度，已中止操作，请手动保存退出游戏或勾选允许强制结束";
                logs.Add(msg);
                return (false, msg, logs);
            }

            logs.Add($"正常关闭超时，按用户授权正在强制结束残留游戏进程：{string.Join(", ", remaining)}");
            foreach (var pid in remaining)
            {
                try
                {
                    using var proc = Process.GetProcessById(pid);
                    if (!IsJavaProcessName(proc.ProcessName)) continue;
                    proc.Kill(entireProcessTree: true);
                    logs.Add($"已发送强制结束指令 (PID {pid})");
                }
                catch (ArgumentException) { }
                catch (Exception ex)
                {
                    logs.Add($"强制结束 PID {pid} 失败：{ex.Message}");
                }
            }

            var killDeadline = DateTime.UtcNow.AddSeconds(5);
            while (remaining.Any(IsTargetJavaAlive) && DateTime.UtcNow < killDeadline)
            {
                await Task.Delay(250);
            }
        }

        // Phase 2: Verify all file locks are released
        var lockDeadline = DateTime.UtcNow.AddSeconds(8);
        GameStatusInfo latestStatus;
        while (true)
        {
            latestStatus = Check(forceRefresh: true);
            if (!latestStatus.IsRunning || DateTime.UtcNow >= lockDeadline)
            {
                break;
            }
            await Task.Delay(300);
        }

        if (!latestStatus.IsRunning)
        {
            await Task.Delay(400);
            logs.Add("文件锁已完全释放，可以安全操作存档");
            return (true, "已成功关闭游戏进程并释放文件锁", logs);
        }

        var lockErr = "进程已结束但文件仍被占用：" + string.Join("；", latestStatus.Signals);
        logs.Add(lockErr);
        return (false, lockErr, logs);
    }

    public static bool HasMinecraftSignature(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return false;
        foreach (var sig in MinecraftCmdSignatures)
        {
            if (commandLine.Contains(sig, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsMatchingMinecraftCommandLine(string? commandLine, string instanceRoot)
    {
        if (string.IsNullOrWhiteSpace(commandLine) || string.IsNullOrWhiteSpace(instanceRoot))
        {
            return false;
        }

        // Step 1: Must carry at least one Minecraft launch signature (never match IDE / Gradle / Tomcat / other Java apps)
        if (!HasMinecraftSignature(commandLine)) return false;

        var normRoot = NormalizeComparablePath(instanceRoot);
        if (string.IsNullOrEmpty(normRoot)) return false;

        // Step 2: If --gameDir or -Dminecraft.applet.TargetDirectory is present, it MUST match this exact instance root!
        var dirMatches = GameDirArgRegex.Matches(commandLine);
        if (dirMatches.Count > 0)
        {
            foreach (Match m in dirMatches)
            {
                var raw = m.Groups[1].Success ? m.Groups[1].Value
                    : (m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
                var normArg = NormalizeComparablePath(raw);
                if (string.Equals(normArg, normRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            // Explicit gameDir pointed to a DIFFERENT Minecraft instance -> do not match!
            return false;
        }

        // Step 3: Legacy launchers (1.2.2 - 1.5.2 / MultiMC / Prism) without explicit --gameDir:
        // Require the FULL normalized instance root path as a bounded path token (never loose folder-name-only match).
        var normalizedCmd = commandLine.Replace('/', '\\');
        var idx = normalizedCmd.IndexOf(normRoot, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            var endIdx = idx + normRoot.Length;
            bool leftBoundary = idx == 0 || IsPathBoundaryBefore(normalizedCmd[idx - 1]);
            bool rightBoundary = endIdx == normalizedCmd.Length || IsPathBoundaryAfter(normalizedCmd[endIdx]);
            if (leftBoundary && rightBoundary)
            {
                return true;
            }
            idx = normalizedCmd.IndexOf(normRoot, idx + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsPathBoundaryBefore(char ch) =>
        ch == ' ' || ch == '"' || ch == '\'' || ch == '=' || ch == ';';

    private static bool IsPathBoundaryAfter(char ch) =>
        ch == ' ' || ch == '"' || ch == '\'' || ch == '\\' || ch == ';';

    private static string NormalizeComparablePath(string path)
    {
        try
        {
            var trimmed = path.Trim().Trim('"', '\'').Replace('/', '\\');
            if (string.IsNullOrWhiteSpace(trimmed)) return string.Empty;
            if (Path.IsPathRooted(trimmed))
            {
                return Path.GetFullPath(trimmed).TrimEnd('\\');
            }
            return trimmed.TrimEnd('\\');
        }
        catch
        {
            return path.Trim().Trim('"', '\'').Replace('/', '\\').TrimEnd('\\');
        }
    }

    private static bool IsJavaProcessName(string processName)
    {
        return processName.Equals("java", StringComparison.OrdinalIgnoreCase) ||
               processName.Equals("javaw", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTargetJavaAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited && IsJavaProcessName(proc.ProcessName);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsFileLocked(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private List<int> FindMatchingGamePids()
    {
        var result = new List<int>();
        var javaProcs = new List<Process>();
        try
        {
            javaProcs.AddRange(Process.GetProcessesByName("java"));
            javaProcs.AddRange(Process.GetProcessesByName("javaw"));

            if (javaProcs.Count == 0) return result;

            bool anyNativeSuccess = false;
            foreach (var p in javaProcs)
            {
                try
                {
                    if (NativeProcessReader.TryGetProcessCommandLine(p.Id, out var cmd))
                    {
                        anyNativeSuccess = true;
                        if (IsMatchingMinecraftCommandLine(cmd, _gtnhRoot))
                        {
                            result.Add(p.Id);
                        }
                    }
                }
                catch { }
            }

            if (anyNativeSuccess)
            {
                return result.Distinct().ToList();
            }
        }
        finally
        {
            foreach (var p in javaProcs)
            {
                try { p.Dispose(); } catch { }
            }
        }

        // Fallback to PowerShell CIM only if native Win32 query failed for all live Java processes
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='java.exe' OR Name='javaw.exe'\\\" | Select-Object ProcessId,CommandLine | ConvertTo-Json -Compress\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return result;
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(3000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return result;
            }

            if (string.IsNullOrWhiteSpace(output)) return result;
            var trimmed = output.Trim();
            if (!trimmed.StartsWith('{') && !trimmed.StartsWith('[')) return result;

            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (TryExtractMatchedPid(item, out var pid)) result.Add(pid);
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (TryExtractMatchedPid(doc.RootElement, out var pid)) result.Add(pid);
            }
        }
        catch { }
        return result.Distinct().ToList();
    }

    private bool TryExtractMatchedPid(JsonElement item, out int pid)
    {
        pid = 0;
        if (!item.TryGetProperty("ProcessId", out var pidProp) || !pidProp.TryGetInt32(out pid))
        {
            return false;
        }
        if (!item.TryGetProperty("CommandLine", out var cmdProp) || cmdProp.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        var cmd = cmdProp.GetString();
        return IsMatchingMinecraftCommandLine(cmd, _gtnhRoot);
    }
}
