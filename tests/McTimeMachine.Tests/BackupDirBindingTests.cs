using System.IO.Compression;
using GtnhBackupManager;

namespace McTimeMachine.Tests;

internal static class BackupDirBindingTests
{
    public static void RunAll()
    {
        TestCrossInstanceBackupDirAutoResets();
        TestNeutralCustomBackupDirPreserved();
        TestLegacyChineseBackupFolderRemainsReadable();
    }

    private static void TestCrossInstanceBackupDirAutoResets()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_bind");
        try
        {
            var instA = Path.Combine(root, "versions", "InstanceA");
            var instB = Path.Combine(root, "versions", "InstanceB");
            Directory.CreateDirectory(Path.Combine(instA, "saves"));
            Directory.CreateDirectory(Path.Combine(instB, "saves"));
            var instABackup = Path.Combine(instA, "MinecraftBackups");
            var expectedBBackup = Path.Combine(instB, "MinecraftBackups");

            TestAssert.True(
                GtnhBackupManager.Program.IsBackupDirInsideAnotherGameInstance(instABackup, instB),
                "Backup dir inside InstanceA must be flagged as another game instance when active root is InstanceB");

            TestAssert.False(
                GtnhBackupManager.Program.IsBackupDirInsideAnotherGameInstance(instABackup, instA),
                "Backup dir inside own InstanceA must NOT be flagged");

            // Case 1: Switching from InstanceA -> InstanceB while stale InstanceA backup path is submitted
            var cfg = new AppConfig(instA, instABackup);
            var resolved = GtnhBackupManager.Program.ResolveSafeBackupDirForRoot(cfg, instB, instABackup, instA);
            TestAssert.Equal(expectedBBackup, resolved, "Switching to InstanceB must auto-reset to InstanceB\\MinecraftBackups");

            // Case 2: Broken config on disk (GtnhRoot=InstanceB, PrimaryBackupDir=InstanceA\MinecraftBackups)
            var brokenCfg = new AppConfig(instB, instABackup);
            var healed = GtnhBackupManager.Program.ResolveSafeBackupDirForRoot(brokenCfg, instB, null);
            TestAssert.Equal(expectedBBackup, healed, "Startup resolution must auto-heal mismatched cross-instance backup dir");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestNeutralCustomBackupDirPreserved()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_bind_neutral");
        try
        {
            var instB = Path.Combine(root, "versions", "InstanceB");
            var neutralBackup = Path.Combine(root, "ExternalMcBackups");
            Directory.CreateDirectory(Path.Combine(instB, "saves"));
            Directory.CreateDirectory(neutralBackup);

            var cfg = new AppConfig(instB, neutralBackup);
            var resolved = GtnhBackupManager.Program.ResolveSafeBackupDirForRoot(cfg, instB, neutralBackup);
            TestAssert.Equal(neutralBackup, resolved, "Neutral external custom backup dir must be preserved");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestLegacyChineseBackupFolderRemainsReadable()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_legacy_cn");
        try
        {
            TestHelpers.CreateSyntheticWorld(root, "LegacyWorld", "1.20.4");
            var legacyDir = Path.Combine(root, "备份存档");
            Directory.CreateDirectory(legacyDir);

            var legacyZip = Path.Combine(legacyDir, "2026-01-01_10-00-00_LegacyWorld.zip");
            using (var z = ZipFile.Open(legacyZip, ZipArchiveMode.Create))
            {
                var entry = z.CreateEntry("saves/LegacyWorld/level.dat");
                using var s = entry.Open();
                var bytes = TestHelpers.BuildLevelDatBytes("LegacyWorld", mcVersion: "1.20.4");
                s.Write(bytes, 0, bytes.Length);
            }

            var scanner = new BackupScanner(root);
            TestAssert.Equal(Path.Combine(root, "MinecraftBackups"), scanner.PrimaryBackupDir, "Default primary dir must be MinecraftBackups");

            var list = scanner.ScanBackups();
            TestAssert.True(list.Any(b => b.FullPath.Equals(legacyZip, StringComparison.OrdinalIgnoreCase)),
                "Legacy 备份存档 ZIP must still be scanned and recoverable after rename to MinecraftBackups");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }
}
