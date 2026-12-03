using System.IO.Compression;
using System.Security.Cryptography;
using GtnhBackupManager;

namespace McTimeMachine.Tests;

internal static class BackupDiffTests
{
    public static void RunAll()
    {
        TestCrossFormatDiffAndAllFiveCategories();
        TestWorldOnlyVsFullLayoutDiff();
    }

    private static void TestCrossFormatDiffAndAllFiveCategories()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_diff_all");
        try
        {
            var worldDir = TestHelpers.CreateSyntheticWorld(root, "DiffWorld", "1.20.4");
            Directory.CreateDirectory(Path.Combine(worldDir, "DIM-1", "region"));
            Directory.CreateDirectory(Path.Combine(worldDir, "playerdata"));
            Directory.CreateDirectory(Path.Combine(worldDir, "datapacks", "pack1"));
            Directory.CreateDirectory(Path.Combine(root, "journeymap", "data", "sp", "DiffWorld"));

            File.WriteAllBytes(Path.Combine(worldDir, "DIM-1", "region", "r.2.-3.mca"), new byte[] { 10, 20, 30, 40 });
            File.WriteAllBytes(Path.Combine(worldDir, "playerdata", "player-1.dat"), new byte[] { 1, 2, 3 });
            File.WriteAllText(Path.Combine(worldDir, "datapacks", "pack1", "pack.mcmeta"), "{\"pack\":1}");
            File.WriteAllText(Path.Combine(root, "journeymap", "data", "sp", "DiffWorld", "map.txt"), "tile-v1");
            File.WriteAllText(Path.Combine(worldDir, "notes_other.txt"), "remove-me");

            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);
            var preview = new WorldPreviewService(root, scanner);
            var diffSvc = new BackupDiffService(root, scanner, preview);

            // Backup A: ZIP
            var (_, jA, _) = service.StartBackup(new CreateBackupRequest("DiffWorld", "snap-A", "zip", "keep_both"));
            TestHelpers.WaitForJob(service, jA!);

            // Mutate all 5 categories!
            File.WriteAllBytes(Path.Combine(worldDir, "DIM-1", "region", "r.2.-3.mca"), new byte[] { 10, 20, 30, 40, 50, 60 }); // modified region
            File.WriteAllBytes(Path.Combine(worldDir, "playerdata", "player-1.dat"), new byte[] { 9, 8, 7, 6 }); // modified player
            File.WriteAllText(Path.Combine(root, "journeymap", "data", "sp", "DiffWorld", "map.txt"), "tile-v2-updated"); // modified mod
            File.WriteAllText(Path.Combine(worldDir, "datapacks", "pack1", "new_rule.json"), "{}"); // added world_config
            File.Delete(Path.Combine(worldDir, "notes_other.txt")); // deleted other

            // Backup B: CAS Incremental
            var (_, jB, _) = service.StartBackup(new CreateBackupRequest("DiffWorld", "snap-B", "incremental", "keep_both"));
            TestHelpers.WaitForJob(service, jB!);

            var backups = scanner.ScanBackups();
            var bkA = backups.First(b => b.Format == "zip");
            var bkB = backups.First(b => b.Format == "incremental");

            // Record SHA-256 of both backup artifacts before diff to prove 100% read-only
            var hashABefore = ComputeSha256(bkA.FullPath);
            var hashBBefore = ComputeSha256(bkB.FullPath);

            var diff = diffSvc.Compare(bkA.Id, bkB.Id);
            TestAssert.True(diff.Ok, "ZIP vs CAS diff must succeed");
            TestAssert.Equal(1, diff.AddedCount, "Expected 1 added file");
            TestAssert.Equal(3, diff.ModifiedCount, "Expected 3 modified files");
            TestAssert.Equal(1, diff.DeletedCount, "Expected 1 deleted file");

            var regChange = diff.Changes.First(c => c.Category == "region");
            TestAssert.Contains(regChange.Detail ?? "", "(2, -3)", "Region coordinate (2, -3) decoded");
            TestAssert.Contains(regChange.Detail ?? "", "下界", "DIM-1 dimension decoded");
            TestAssert.True(diff.Changes.Any(c => c.Category == "player" && c.ChangeType == "modified"), "Player category diff");
            TestAssert.True(diff.Changes.Any(c => c.Category == "mod" && c.ChangeType == "modified"), "Mod category diff");
            TestAssert.True(diff.Changes.Any(c => c.Category == "world_config" && c.ChangeType == "added"), "World config category diff");
            TestAssert.True(diff.Changes.Any(c => c.Category == "other" && c.ChangeType == "deleted"), "Other category diff");

            // Assert original backups untouched
            TestAssert.Equal(hashABefore, ComputeSha256(bkA.FullPath), "ZIP backup must remain byte-identical after diff");
            TestAssert.Equal(hashBBefore, ComputeSha256(bkB.FullPath), "CAS manifest must remain byte-identical after diff");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestWorldOnlyVsFullLayoutDiff()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_diff_layout");
        try
        {
            var worldDir = TestHelpers.CreateSyntheticWorld(root, "LayWorld", "1.12.2");

            // Create a Mod-style world_only_dir ZIP inside simplebackups/LayWorld/
            var sbDir = Path.Combine(root, "simplebackups", "LayWorld");
            Directory.CreateDirectory(sbDir);
            var modZip = Path.Combine(sbDir, "2026-01-01_10-00-00.zip");
            using (var z = ZipFile.Open(modZip, ZipArchiveMode.Create))
            {
                foreach (var file in Directory.EnumerateFiles(worldDir, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(worldDir, file).Replace('\\', '/');
                    z.CreateEntryFromFile(file, rel);
                }
            }

            // Now modify custom.txt in live world and create a Full ZIP backup
            File.WriteAllText(Path.Combine(worldDir, "data", "custom.txt"), "world=LayWorld;v=2");

            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);
            var preview = new WorldPreviewService(root, scanner);
            var diffSvc = new BackupDiffService(root, scanner, preview);

            var (_, jf, _) = service.StartBackup(new CreateBackupRequest("LayWorld", "full-zip", "zip", "keep_both"));
            TestHelpers.WaitForJob(service, jf!);

            var backups = scanner.ScanBackups();
            var modBk = backups.First(b => b.Layout == "world_only_dir");
            var fullBk = backups.First(b => b.Layout == "full");

            var diff = diffSvc.Compare(modBk.Id, fullBk.Id);
            TestAssert.True(diff.Ok, "world_only_dir vs full diff must succeed");
            TestAssert.Equal(0, diff.AddedCount, "Normalized world paths should not report false adds");
            TestAssert.Equal(0, diff.DeletedCount, "Normalized world paths should not report false deletes");
            TestAssert.Equal(1, diff.ModifiedCount, "Only custom.txt should show as modified");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }
}
