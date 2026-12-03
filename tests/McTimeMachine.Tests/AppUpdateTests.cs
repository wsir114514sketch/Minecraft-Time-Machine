using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GtnhBackupManager;

namespace McTimeMachine.Tests;

internal static class AppUpdateTests
{
    public static void RunAll()
    {
        TestCompareVersions();
        TestVerifyDownloadedBinary();
        TestMultiCopyDiscoveryAndProductVerification();
        TestPrimaryAndFallbackManifestResolution().GetAwaiter().GetResult();
        TestActiveJobBlocksUpdateApply().GetAwaiter().GetResult();
    }

    private static void TestCompareVersions()
    {
        TestAssert.True(AppUpdateService.CompareVersions("3.1.0", "3.0.0") > 0, "3.1.0 > 3.0.0");
        TestAssert.True(AppUpdateService.CompareVersions("v3.1.0", "3.1.0") == 0, "v3.1.0 == 3.1.0");
        TestAssert.True(AppUpdateService.CompareVersions("3.10.0", "3.2.0") > 0, "3.10.0 > 3.2.0");
        TestAssert.True(AppUpdateService.CompareVersions("2.9.9", "3.0.0") < 0, "2.9.9 < 3.0.0");
        TestAssert.True(AppUpdateService.CompareVersions("3.1.0-beta.1", "3.0.9") > 0, "prerelease suffix handling");
    }

    private static void TestVerifyDownloadedBinary()
    {
        var temp = TestHelpers.CreateTempDir("upd_verify");
        try
        {
            var goodFile = Path.Combine(temp, "good.exe");
            var bytes = new byte[1200 * 1024];
            bytes[0] = 0x4D; // 'M'
            bytes[1] = 0x5A; // 'Z'
            bytes[1234] = 0x55;
            File.WriteAllBytes(goodFile, bytes);

            var expectedSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var (okGood, errGood) = AppUpdateService.VerifyDownloadedBinary(goodFile, expectedSha);
            TestAssert.True(okGood, $"Valid MZ binary with matching SHA-256 should pass: {errGood}");

            var (okBadSha, _) = AppUpdateService.VerifyDownloadedBinary(goodFile, new string('0', 64));
            TestAssert.False(okBadSha, "Mismatched SHA-256 must fail verification");

            var htmlErrorFile = Path.Combine(temp, "error.exe");
            var htmlBytes = Encoding.UTF8.GetBytes("<html>502 Bad Gateway</html>" + new string(' ', 1200 * 1024));
            File.WriteAllBytes(htmlErrorFile, htmlBytes);
            var (okHtml, _) = AppUpdateService.VerifyDownloadedBinary(htmlErrorFile, null);
            TestAssert.False(okHtml, "Non-MZ payload must fail verification");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(temp);
        }
    }

    private static int GetFreeTcpPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try
        {
            return ((IPEndPoint)l.LocalEndpoint).Port;
        }
        finally
        {
            l.Stop();
        }
    }

    private static async Task TestPrimaryAndFallbackManifestResolution()
    {
        var port = GetFreeTcpPort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                var path = ctx.Request.Url?.AbsolutePath ?? "/";
                byte[] respBytes;
                if (path == "/primary-ok.json")
                {
                    ctx.Response.StatusCode = 200;
                    respBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        version = "9.9.0",
                        changelog = "Primary notes",
                        downloadUrl = $"http://127.0.0.1:{port}/dl.exe",
                        sha256 = new string('a', 64)
                    }));
                }
                else if (path == "/primary-500.json")
                {
                    ctx.Response.StatusCode = 500;
                    respBytes = Encoding.UTF8.GetBytes("Server Error");
                }
                else if (path == "/gh-fallback.json")
                {
                    ctx.Response.StatusCode = 200;
                    respBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        tag_name = "v9.8.0",
                        body = "GitHub fallback notes",
                        published_at = "2026-12-03T00:00:00Z",
                        assets = new[]
                        {
                            new
                            {
                                name = "Minecraft-Time-Machine-v9.8.0.exe",
                                browser_download_url = $"http://127.0.0.1:{port}/gh.exe",
                                size = 43000000L
                            }
                        }
                    }));
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                    respBytes = Array.Empty<byte>();
                }

                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.OutputStream.WriteAsync(respBytes);
                ctx.Response.Close();
            }
        });

        try
        {
            var svc1 = new AppUpdateService();
            var primaryRes = await svc1.CheckForUpdateAsync(
                $"http://127.0.0.1:{port}/primary-ok.json",
                force: true,
                githubFallbackUrl: $"http://127.0.0.1:{port}/gh-fallback.json");
            TestAssert.True(primaryRes.HasUpdate, "Primary 9.9.0 should indicate update");
            TestAssert.Equal("9.9.0", primaryRes.LatestVersion, "Should prefer primary feed version");

            var svc2 = new AppUpdateService();
            var fallbackRes = await svc2.CheckForUpdateAsync(
                $"http://127.0.0.1:{port}/primary-500.json",
                force: true,
                githubFallbackUrl: $"http://127.0.0.1:{port}/gh-fallback.json");
            TestAssert.True(fallbackRes.HasUpdate, "Fallback 9.8.0 should indicate update when primary fails");
            TestAssert.Equal("9.8.0", fallbackRes.LatestVersion, "Should fall back to GitHub release version");
            TestAssert.Equal("GitHub Releases", fallbackRes.Source, "Source should report GitHub Releases on fallback");
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private static async Task TestActiveJobBlocksUpdateApply()
    {
        var port = GetFreeTcpPort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }
                ctx.Response.StatusCode = 200;
                var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    version = "9.9.9",
                    downloadUrl = $"http://127.0.0.1:{port}/pkg.exe"
                }));
                await ctx.Response.OutputStream.WriteAsync(payload);
                ctx.Response.Close();
            }
        });

        try
        {
            var svc = new AppUpdateService();
            var chk = await svc.CheckForUpdateAsync($"http://127.0.0.1:{port}/latest.json", force: true);
            TestAssert.True(chk.HasUpdate, "Expected cached update before StartApplyUpdate");

            var (started, err) = svc.StartApplyUpdate(() => true, () => { }, false);
            TestAssert.False(started, "Active backup/restore job must block update application");
            TestAssert.Contains(err ?? "", "等待完成", "Should return active-job conflict reason");
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            try { await serverTask; } catch { }
        }
    }

    private static void TestMultiCopyDiscoveryAndProductVerification()
    {
        var temp = TestHelpers.CreateTempDir("upd_copies");
        try
        {
            var fakeExe = Path.Combine(temp, "fake.exe");
            File.WriteAllBytes(fakeExe, new byte[] { 0x00, 0x01, 0x02 });
            TestAssert.False(AppUpdateService.IsOwnToolboxExecutable(fakeExe), "Dummy non-PE exe must be rejected");

            var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            if (File.Exists(cmdExe))
            {
                TestAssert.False(AppUpdateService.IsOwnToolboxExecutable(cmdExe), "Unrelated Windows exe (cmd.exe) must be rejected");
            }

            var repoRootExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Minecraft时光机.exe"));
            if (File.Exists(repoRootExe))
            {
                TestAssert.True(AppUpdateService.IsOwnToolboxExecutable(repoRootExe), "Built Minecraft时光机.exe must pass ProductName check");

                var copy1 = Path.Combine(temp, "DirA", "Minecraft时光机.exe");
                var copy2 = Path.Combine(temp, "DirB", "versions", "v1", "Minecraft-Time-Machine-v3.1.0.exe");
                var staleMissing = Path.Combine(temp, "DirC", "missing.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(copy1)!);
                Directory.CreateDirectory(Path.GetDirectoryName(copy2)!);
                File.Copy(repoRootExe, copy1);
                File.Copy(repoRootExe, copy2);

                var regFile = Path.Combine(temp, "known-exes.json");
                File.WriteAllText(regFile, JsonSerializer.Serialize(new[] { staleMissing }));
                AppUpdateService.RegisterCurrentExecutable(copy1, regFile);

                var roots = new[] { Path.Combine(temp, "DirB", "versions", "v1") };
                var found = AppUpdateService.DiscoverAllToolboxCopies(roots, copy1, regFile);
                TestAssert.True(found.Contains(copy1, StringComparer.OrdinalIgnoreCase), "Must include current exe");
                TestAssert.True(found.Contains(copy2, StringComparer.OrdinalIgnoreCase), "Must discover copy inside game root");
                TestAssert.False(found.Contains(staleMissing, StringComparer.OrdinalIgnoreCase), "Must prune missing exe paths");
            }
        }
        finally
        {
            TestHelpers.SafeDeleteDir(temp);
        }
    }
}
