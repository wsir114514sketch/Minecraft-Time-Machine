using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GtnhBackupManager;

/// <summary>
/// Dual-channel online update checker and SHA-256-verified self-updater
/// (primary: app.layudown.cn, automatic fallback: GitHub Releases API).
/// </summary>
public sealed class AppUpdateService
{
    public const string DefaultPrimaryManifestUrl = "https://app.layudown.cn/mc-time-machine/latest.json";
    public const string GitHubLatestReleaseApiUrl = "https://api.github.com/repos/wsir114514sketch/Minecraft-Time-Machine/releases/latest";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly object _lock = new();
    private UpdateCheckResponse? _cachedCheck;
    private UpdateManifest? _cachedManifest;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private UpdateApplyStatus _applyStatus = new("idle", 0, "未开始更新");

    public static string CurrentVersion
    {
        get
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            if (ver == null) return "3.1.0";
            return $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
        }
    }

    public static int CompareVersions(string? a, string? b)
    {
        static int[] ParseParts(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return new[] { 0, 0, 0 };
            var clean = s.Trim().TrimStart('v', 'V');
            var dash = clean.IndexOfAny(new[] { '-', '+' });
            if (dash >= 0) clean = clean[..dash];
            var segs = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
            var nums = new int[4];
            for (var i = 0; i < Math.Min(segs.Length, 4); i++)
            {
                if (int.TryParse(segs[i], out var v)) nums[i] = v;
            }
            return nums;
        }

        var pa = ParseParts(a);
        var pb = ParseParts(b);
        for (var i = 0; i < 4; i++)
        {
            if (pa[i] != pb[i]) return pa[i].CompareTo(pb[i]);
        }
        return 0;
    }

    public static void CleanupOldBinaryOnStartup()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return;
            foreach (var stale in new[] { exePath + ".old", exePath + ".update.tmp" })
            {
                try
                {
                    if (File.Exists(stale)) File.Delete(stale);
                }
                catch { }
            }
        }
        catch { }
    }

    public static (bool Ok, string? Error) VerifyDownloadedBinary(string filePath, string? expectedSha256, long minBytes = 1024 * 1024)
    {
        if (!File.Exists(filePath)) return (false, "更新文件不存在");

        var fi = new FileInfo(filePath);
        if (fi.Length < minBytes)
        {
            return (false, $"下载文件过小（{fi.Length} 字节），可能不是有效的程序文件");
        }

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[2];
        var readHeader = fs.Read(header);
        if (readHeader < 2 || header[0] != 0x4D || header[1] != 0x5A)
        {
            return (false, "下载文件缺少有效的 Windows 可执行文件头 (MZ)");
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            fs.Position = 0;
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(fs);
            var actual = Convert.ToHexString(hash).ToLowerInvariant();
            var expected = expectedSha256.Trim().Replace("sha256:", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"SHA-256 校验不匹配（期望 {expected[..Math.Min(12, expected.Length)]}...，实际 {actual[..12]}...）");
            }
        }

        return (true, null);
    }

    public UpdateApplyStatus GetApplyStatus()
    {
        lock (_lock) return _applyStatus;
    }

    public async Task<UpdateCheckResponse> CheckForUpdateAsync(
        string? customFeedUrl = null,
        bool force = false,
        string? githubFallbackUrl = null,
        CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!force && _cachedCheck != null && (DateTimeOffset.UtcNow - _cachedAt) < TimeSpan.FromMinutes(10))
            {
                return _cachedCheck;
            }
        }

        var primaryUrl = string.IsNullOrWhiteSpace(customFeedUrl) ? DefaultPrimaryManifestUrl : customFeedUrl.Trim();
        var fallbackUrl = string.IsNullOrWhiteSpace(githubFallbackUrl) ? GitHubLatestReleaseApiUrl : githubFallbackUrl.Trim();
        var errors = new List<string>();

        using var http = CreateHttpClient();

        // 1. Primary custom update feed (app.layudown.cn)
        try
        {
            var json = await http.GetStringAsync(primaryUrl, ct);
            var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, JsonOpts);
            if (manifest != null && !string.IsNullOrWhiteSpace(manifest.Version) && !string.IsNullOrWhiteSpace(manifest.DownloadUrl))
            {
                var result = BuildCheckResponse(manifest, primaryUrl);
                CacheCheckResult(result, manifest);
                return result;
            }
            errors.Add("主更新源返回清单格式无效");
        }
        catch (Exception ex)
        {
            errors.Add($"主更新源不可达: {ex.Message}");
        }

        // 2. Fallback: GitHub Releases API
        try
        {
            var ghJson = await http.GetStringAsync(fallbackUrl, ct);
            var ghManifest = ParseGitHubReleaseManifest(ghJson);
            if (ghManifest != null)
            {
                var result = BuildCheckResponse(ghManifest, "GitHub Releases");
                CacheCheckResult(result, ghManifest);
                return result;
            }
            errors.Add("GitHub Releases 未包含可用的 Windows 安装包");
        }
        catch (Exception ex)
        {
            errors.Add($"GitHub 备用源不可达: {ex.Message}");
        }

        return new UpdateCheckResponse(
            CurrentVersion,
            false,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            "unavailable",
            string.Join("；", errors)
        );
    }

    public (bool Started, string? Error) StartApplyUpdate(
        Func<bool> hasActiveBackupOrRestoreJob,
        Action triggerShutdown,
        bool isSilentMode)
    {
        if (hasActiveBackupOrRestoreJob())
        {
            return (false, "正在执行备份或回档任务，请等待完成后再更新");
        }

        UpdateManifest? manifest;
        UpdateCheckResponse? check;
        lock (_lock)
        {
            if (_applyStatus.Status is "downloading" or "verifying" or "applying" or "restarting")
            {
                return (false, "更新任务正在进行中，请稍候");
            }
            manifest = _cachedManifest;
            check = _cachedCheck;
            if (manifest == null || check == null || !check.HasUpdate)
            {
                return (false, "当前没有可下载的新版本，请先检查更新");
            }

            _applyStatus = new UpdateApplyStatus("downloading", 0, $"准备下载 v{manifest.Version}...", manifest.Version);
        }

        _ = Task.Run(() => RunApplyAsync(manifest, hasActiveBackupOrRestoreJob, triggerShutdown, isSilentMode));
        return (true, null);
    }

    private async Task RunApplyAsync(
        UpdateManifest manifest,
        Func<bool> hasActiveBackupOrRestoreJob,
        Action triggerShutdown,
        bool isSilentMode)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            SetApplyStatus("failed", 0, "当前运行模式不是单文件可执行程序，请手动下载替换", manifest.Version, "不支持非单文件模式自替换");
            return;
        }

        var tmpPath = exePath + ".update.tmp";
        var urls = new List<string> { manifest.DownloadUrl };
        if (manifest.MirrorUrls != null)
        {
            foreach (var m in manifest.MirrorUrls)
            {
                if (!string.IsNullOrWhiteSpace(m) && !urls.Contains(m, StringComparer.OrdinalIgnoreCase))
                {
                    urls.Add(m.Trim());
                }
            }
        }

        string? lastDownloadErr = null;
        var downloaded = false;

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"MinecraftTimeMachine/{CurrentVersion}");

        foreach (var url in urls)
        {
            try
            {
                SetApplyStatus("downloading", 2, $"正在从下载源获取 v{manifest.Version}...", manifest.Version);
                using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                resp.EnsureSuccessStatusCode();

                var total = resp.Content.Headers.ContentLength ?? manifest.SizeBytes ?? 0;
                await using (var net = await resp.Content.ReadAsStreamAsync())
                await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long written = 0;
                    int read;
                    var lastPct = 2;
                    while ((read = await net.ReadAsync(buffer)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, read));
                        written += read;
                        if (total > 0)
                        {
                            var pct = Math.Clamp((int)(written * 88 / total) + 2, 2, 90);
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                SetApplyStatus("downloading", pct, $"正在下载 v{manifest.Version} ({written / (1024 * 1024.0):0.1} / {total / (1024 * 1024.0):0.1} MB)...", manifest.Version);
                            }
                        }
                    }
                }

                downloaded = true;
                break;
            }
            catch (Exception ex)
            {
                lastDownloadErr = ex.Message;
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }

        if (!downloaded)
        {
            SetApplyStatus("failed", 0, $"下载失败：{lastDownloadErr ?? "网络错误"}", manifest.Version, lastDownloadErr);
            return;
        }

        SetApplyStatus("verifying", 93, "正在校验文件头与 SHA-256...", manifest.Version);
        var (ok, verifyErr) = VerifyDownloadedBinary(tmpPath, manifest.Sha256);
        if (!ok)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            SetApplyStatus("failed", 0, verifyErr ?? "校验失败", manifest.Version, verifyErr);
            return;
        }

        if (hasActiveBackupOrRestoreJob())
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            SetApplyStatus("failed", 0, "检测到正在执行的备份或回档任务，已取消替换", manifest.Version, "活动任务冲突");
            return;
        }

        SetApplyStatus("applying", 97, "校验通过，准备替换并重启...", manifest.Version);
        try
        {
            LaunchSelfReplaceHelper(Environment.ProcessId, exePath, tmpPath, isSilentMode);
        }
        catch (Exception ex)
        {
            SetApplyStatus("failed", 0, $"启动更新替换器失败：{ex.Message}", manifest.Version, ex.Message);
            return;
        }

        SetApplyStatus("restarting", 100, "正在重启到新版本...", manifest.Version);
        await Task.Delay(800);
        triggerShutdown();
    }

    private static void LaunchSelfReplaceHelper(int pid, string exePath, string tmpPath, bool isSilentMode)
    {
        static string PsQuote(string s) => "'" + s.Replace("'", "''") + "'";

        var oldPath = exePath + ".old";
        var restartArgs = isSilentMode ? " -ArgumentList '--silent'" : string.Empty;
        var script =
            $"try {{ Wait-Process -Id {pid} -Timeout 20 -ErrorAction SilentlyContinue }} catch {{}}; " +
            $"Start-Sleep -Milliseconds 400; " +
            $"$exe = {PsQuote(exePath)}; $tmp = {PsQuote(tmpPath)}; $old = {PsQuote(oldPath)}; " +
            $"$swapped = $false; " +
            $"for ($i = 0; $i -lt 15; $i++) {{ " +
            $"  try {{ " +
            $"    if (Test-Path $old) {{ Remove-Item -LiteralPath $old -Force -ErrorAction SilentlyContinue }}; " +
            $"    Move-Item -LiteralPath $exe -Destination $old -Force; " +
            $"    try {{ Move-Item -LiteralPath $tmp -Destination $exe -Force; $swapped = $true; break }} " +
            $"    catch {{ if (Test-Path $old) {{ Move-Item -LiteralPath $old -Destination $exe -Force -ErrorAction SilentlyContinue }}; throw }} " +
            $"  }} catch {{ Start-Sleep -Milliseconds 350 }} " +
            $"}}; " +
            $"if ($swapped) {{ Start-Process -FilePath $exe{restartArgs} }}";

        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private UpdateCheckResponse BuildCheckResponse(UpdateManifest manifest, string source)
    {
        var hasUpdate = CompareVersions(manifest.Version, CurrentVersion) > 0;
        return new UpdateCheckResponse(
            CurrentVersion,
            hasUpdate,
            manifest.Version.Trim().TrimStart('v', 'V'),
            manifest.PublishedAt,
            manifest.Changelog,
            manifest.DownloadUrl,
            manifest.MirrorUrls,
            manifest.Sha256,
            manifest.SizeBytes,
            source,
            null
        );
    }

    private void CacheCheckResult(UpdateCheckResponse check, UpdateManifest manifest)
    {
        lock (_lock)
        {
            _cachedCheck = check;
            _cachedManifest = manifest;
            _cachedAt = DateTimeOffset.UtcNow;
        }
    }

    private void SetApplyStatus(string status, int percent, string message, string? targetVersion = null, string? error = null)
    {
        lock (_lock)
        {
            _applyStatus = new UpdateApplyStatus(status, percent, message, targetVersion, error);
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"MinecraftTimeMachine/{CurrentVersion}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return http;
    }

    private static UpdateManifest? ParseGitHubReleaseManifest(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("tag_name", out var tagEl) || tagEl.ValueKind != JsonValueKind.String)
            return null;

        var version = (tagEl.GetString() ?? string.Empty).Trim().TrimStart('v', 'V');
        if (string.IsNullOrWhiteSpace(version)) return null;

        var body = root.TryGetProperty("body", out var bEl) && bEl.ValueKind == JsonValueKind.String ? bEl.GetString() : null;
        var pub = root.TryGetProperty("published_at", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;

        string? dlUrl = null;
        string? sha256 = null;
        long? sizeBytes = null;

        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                dlUrl = asset.TryGetProperty("browser_download_url", out var uEl) ? uEl.GetString() : null;
                if (asset.TryGetProperty("size", out var sEl) && sEl.TryGetInt64(out var s)) sizeBytes = s;
                if (asset.TryGetProperty("digest", out var dEl) && dEl.ValueKind == JsonValueKind.String)
                {
                    sha256 = dEl.GetString();
                }
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(dlUrl)) return null;
        return new UpdateManifest(version, pub, body, dlUrl, null, sha256, sizeBytes);
    }
}
