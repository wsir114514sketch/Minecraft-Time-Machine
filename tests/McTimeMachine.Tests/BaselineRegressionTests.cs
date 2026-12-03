using System.IO.Compression;
using GtnhBackupManager;

namespace McTimeMachine.Tests;

internal static class BaselineRegressionTests
{
    public static void RunAll()
    {
        TestFullZipBackupAndRestore();
        TestFolderBackupAndScanAllLayouts();
    }

    private static void TestFullZipBackupAndRestore()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_base_zip");
        try
        {
            var worldDir = TestHelpers.CreateSyntheticWorld(root, "AlphaWorld", "1.20.4");
            var markerPath = Path.Combine(worldDir, "data", "custom.txt");
            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);

            var (started, jobId, err) = service.StartBackup(new CreateBackupRequest("AlphaWorld", "baseline", "zip", "keep_both"));
            TestAssert.True(started && jobId != null, $"StartBackup failed: {err}");
            TestHelpers.WaitForJob(service, jobId!);

            var backups = scanner.ScanBackups();
            TestAssert.Equal(1, backups.Count, "Expected 1 ZIP backup");
            var bk = backups[0];
            TestAssert.Equal("zip", bk.Format, "Backup format");
            TestAssert.Equal("full", bk.Layout, "Backup layout");
            TestAssert.Equal("AlphaWorld", bk.WorldName, "WorldName");

            // Mutate live world, add stale extra file that should NOT remain after restore
            File.WriteAllText(markerPath, "mutated-state");
            var staleFile = Path.Combine(worldDir, "data", "should_be_removed.txt");
            File.WriteAllText(staleFile, "stale");

            var (rStarted, rJobId, rErr) = service.StartRestore(new RestoreBackupRequest(bk.Id, "full", AutoCloseGame: false));
            TestAssert.True(rStarted && rJobId != null, $"StartRestore failed: {rErr}");
            TestHelpers.WaitForJob(service, rJobId!);

            TestAssert.Equal("world=AlphaWorld;v=1", File.ReadAllText(markerPath), "Restored content mismatch");
            TestAssert.False(File.Exists(staleFile), "Stale file should be removed during clean swap restore");

            var afterBackups = scanner.ScanBackups();
            TestAssert.True(afterBackups.Any(b => b.Kind == "pre_rollback"), "Expected pre_rollback snapshot");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestFolderBackupAndScanAllLayouts()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_base_layouts");
        try
        {
            TestHelpers.CreateSyntheticWorld(root, "LayoutWorld", "1.12.2");

            // 1) Folder backup via BackupService
            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);

            var (started, jobId, err) = service.StartBackup(new CreateBackupRequest("LayoutWorld", "folder-note", "folder", "keep_both"));
            TestAssert.True(started && jobId != null, $"Folder StartBackup failed: {err}");
            TestHelpers.WaitForJob(service, jobId!);

            // 2) Vanilla / Mod nested layout: backups/LayoutWorld/mod_nested_2026-01-01_12-00-00.zip (world_only_nested)
            var modWorldDir = Path.Combine(root, "backups", "LayoutWorld");
            Directory.CreateDirectory(modWorldDir);
            var nestedZip = Path.Combine(modWorldDir, "2026-01-01_12-00-00.zip");
            using (var z = ZipFile.Open(nestedZip, ZipArchiveMode.Create))
            {
                var e = z.CreateEntry("LayoutWorld/level.dat");
                using var s = e.Open();
                var lvl = TestHelpers.BuildLevelDatBytes("LayoutWorld", mcVersion: "1.12.2");
                s.Write(lvl, 0, lvl.Length);
            }

            // 3) SimpleBackups / Textile root layout: simplebackups/LayoutWorld/sb_2026-01-02_12-00-00.zip (world_only_dir)
            var sbDir = Path.Combine(root, "simplebackups", "LayoutWorld");
            Directory.CreateDirectory(sbDir);
            var rootZip = Path.Combine(sbDir, "2026-01-02_12-00-00.zip");
            using (var z = ZipFile.Open(rootZip, ZipArchiveMode.Create))
            {
                var e = z.CreateEntry("level.dat");
                using var s = e.Open();
                var lvl = TestHelpers.BuildLevelDatBytes("LayoutWorld", mcVersion: "1.12.2");
                s.Write(lvl, 0, lvl.Length);
            }

            scanner.InvalidateCache();
            var list = scanner.ScanBackups();
            TestAssert.True(list.Any(b => b.Format == "folder" && b.Layout == "full"), "Folder backup detected");
            TestAssert.True(list.Any(b => b.Layout == "world_only_nested" && b.WorldName == "LayoutWorld"), "world_only_nested detected");
            TestAssert.True(list.Any(b => b.Layout == "world_only_dir" && b.WorldName == "LayoutWorld"), "world_only_dir detected");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }
}
