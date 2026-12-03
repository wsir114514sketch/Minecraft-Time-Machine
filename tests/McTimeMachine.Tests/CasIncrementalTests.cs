using System.Security.Cryptography;
using GtnhBackupManager;

namespace McTimeMachine.Tests;

internal static class CasIncrementalTests
{
    public static void RunAll()
    {
        TestBaseAndIncrementalDeduplication();
        TestDeleteBaseSnapshotPreservesSharedBlobsAndRestores();
        TestRealWorldCopyIncrementalAndLegacyZip();
    }

    private static void TestBaseAndIncrementalDeduplication()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_cas_dedup");
        try
        {
            var worldDir = TestHelpers.CreateSyntheticWorld(root, "CasWorld", "1.20.4", extraRegionBytes: 256 * 1024);
            var customTxt = Path.Combine(worldDir, "data", "custom.txt");
            var emptyCfg = Path.Combine(worldDir, "data", "empty.cfg");
            File.WriteAllBytes(emptyCfg, Array.Empty<byte>());

            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);

            // Snapshot 1 (Base)
            var (s1, j1, e1) = service.StartBackup(new CreateBackupRequest("CasWorld", "snap-1", "incremental", "keep_both"));
            TestAssert.True(s1 && j1 != null, $"Snap1 start failed: {e1}");
            TestHelpers.WaitForJob(service, j1!);

            var snaps = scanner.ScanBackups().Where(b => b.Format == "incremental").OrderBy(b => b.CreatedAt).ToList();
            TestAssert.Equal(1, snaps.Count, "Expected 1 CAS snapshot");
            TestAssert.Equal("cas_full", snaps[0].StorageMode, "First CAS snapshot must be cas_full");

            var blobCountAfter1 = Directory.GetFiles(scanner.CasStore.ObjectsDir, "*.gz", SearchOption.AllDirectories).Length;

            // Modify only 1 small file, keep 256 KB region file unchanged
            Thread.Sleep(20);
            File.WriteAllText(customTxt, "world=CasWorld;v=2");
            var addedFile = Path.Combine(worldDir, "data", "added_v2.txt");
            File.WriteAllText(addedFile, "added-in-v2");

            // Snapshot 2 (Incremental)
            var (s2, j2, e2) = service.StartBackup(new CreateBackupRequest("CasWorld", "snap-2", "incremental", "keep_both"));
            TestAssert.True(s2 && j2 != null, $"Snap2 start failed: {e2}");
            TestHelpers.WaitForJob(service, j2!);

            var blobCountAfter2 = Directory.GetFiles(scanner.CasStore.ObjectsDir, "*.gz", SearchOption.AllDirectories).Length;
            // Only 2 new files changed/added (custom.txt + added_v2.txt); r.0.0.mca & level.dat reused!
            TestAssert.Equal(blobCountAfter1 + 2, blobCountAfter2, "Unchanged region file must be deduplicated");

            // Snapshot 3 (Incremental, delete added_v2.txt and change custom.txt again)
            Thread.Sleep(20);
            File.Delete(addedFile);
            File.WriteAllText(customTxt, "world=CasWorld;v=3");

            var (s3, j3, e3) = service.StartBackup(new CreateBackupRequest("CasWorld", "snap-3", "incremental", "keep_both"));
            TestAssert.True(s3 && j3 != null, $"Snap3 start failed: {e3}");
            TestHelpers.WaitForJob(service, j3!);

            snaps = scanner.ScanBackups().Where(b => b.Format == "incremental").OrderBy(b => b.CreatedAt).ToList();
            TestAssert.Equal(3, snaps.Count, "Expected 3 CAS snapshots");
            TestAssert.Equal("cas_incremental", snaps[1].StorageMode, "Snap2 should be cas_incremental");
            TestAssert.Equal("cas_incremental", snaps[2].StorageMode, "Snap3 should be cas_incremental");
            TestAssert.Equal(1, snaps[2].DeletedFiles, "Snap3 deletedFiles should be 1");

            var stats = scanner.CasStore.GetStorageComparison(scanner.ScanBackups());
            TestAssert.Equal(3, stats.CasSnapshotCount, "Stats snapshot count");
            TestAssert.True(stats.CasPhysicalBytes < stats.CasLogicalTotalBytes, "CAS physical bytes must be smaller than logical sum");

            // Independent point-in-time restore to Snap 2 (not latest, not base!)
            var (_, r2, rErr2) = service.StartRestore(new RestoreBackupRequest(snaps[1].Id, "full", AutoCloseGame: false));
            TestAssert.True(r2 != null, $"Restore Snap2 failed: {rErr2}");
            TestHelpers.WaitForJob(service, r2!);

            TestAssert.Equal("world=CasWorld;v=2", File.ReadAllText(customTxt), "Restored Snap2 custom.txt");
            TestAssert.True(File.Exists(addedFile), "Restored Snap2 should contain added_v2.txt");

            // Independent restore to Snap 1
            var (_, r1, rErr1) = service.StartRestore(new RestoreBackupRequest(snaps[0].Id, "full", AutoCloseGame: false));
            TestAssert.True(r1 != null, $"Restore Snap1 failed: {rErr1}");
            TestHelpers.WaitForJob(service, r1!);

            TestAssert.Equal("world=CasWorld;v=1", File.ReadAllText(customTxt), "Restored Snap1 custom.txt");
            TestAssert.False(File.Exists(addedFile), "Restored Snap1 must not contain added_v2.txt");
            TestAssert.True(File.Exists(emptyCfg) && new FileInfo(emptyCfg).Length == 0, "0-byte file must be preserved");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestDeleteBaseSnapshotPreservesSharedBlobsAndRestores()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_cas_gc");
        try
        {
            var worldDir = TestHelpers.CreateSyntheticWorld(root, "GcWorld", "1.19.2", extraRegionBytes: 64 * 1024);
            var regionPath = Path.Combine(worldDir, "region", "r.0.0.mca");
            var regionHash = ComputeSha256(regionPath);
            var customTxt = Path.Combine(worldDir, "data", "custom.txt");

            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);

            var (_, j1, _) = service.StartBackup(new CreateBackupRequest("GcWorld", "base", "incremental", "keep_both"));
            TestHelpers.WaitForJob(service, j1!);

            File.WriteAllText(customTxt, "world=GcWorld;v=2");
            var (_, j2, _) = service.StartBackup(new CreateBackupRequest("GcWorld", "delta", "incremental", "keep_both"));
            TestHelpers.WaitForJob(service, j2!);

            var snaps = scanner.ScanBackups().Where(b => b.Format == "incremental").OrderBy(b => b.CreatedAt).ToList();
            TestAssert.Equal(2, snaps.Count, "Expected 2 snapshots");
            var baseSnap = snaps[0];
            var deltaSnap = snaps[1];

            // Delete the BASE snapshot; shared region blob MUST remain protected!
            var (delOk, delErr) = service.DeleteBackup(baseSnap.Id);
            TestAssert.True(delOk, $"Delete base snapshot failed: {delErr}");

            var regionBlob = scanner.CasStore.GetBlobPath(regionHash);
            TestAssert.True(File.Exists(regionBlob), "Shared region blob MUST NOT be deleted when base snapshot is removed");

            var verify = scanner.CasStore.VerifySnapshot(deltaSnap.SnapshotId!, deepHashCheck: true);
            TestAssert.True(verify.IsHealthy, "Remaining delta snapshot must remain 100% healthy after deleting base");

            // Mutate live world & restore from deltaSnap
            File.WriteAllText(customTxt, "corrupted-live");
            var (_, rj, _) = service.StartRestore(new RestoreBackupRequest(deltaSnap.Id, "full", AutoCloseGame: false));
            TestHelpers.WaitForJob(service, rj!);

            TestAssert.Equal("world=GcWorld;v=2", File.ReadAllText(customTxt), "Delta snapshot must restore cleanly without base snapshot");
            TestAssert.Equal(regionHash, ComputeSha256(regionPath), "Restored region file hash must match original");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestRealWorldCopyIncrementalAndLegacyZip()
    {
        var sampleSources = new List<(string WorldName, string SourceRoot)>();

        var oldWorld = @"E:\Game\PCL\.minecraft\versions\1.4.7\saves\新的世界";
        if (Directory.Exists(oldWorld))
        {
            sampleSources.Add(("新的世界", @"E:\Game\PCL\.minecraft\versions\1.4.7"));
        }

        // Also locate a larger modded real save if present on this machine (copied into temp only!)
        var versionsDir = @"E:\Game\PCL\.minecraft\versions";
        if (Directory.Exists(versionsDir))
        {
            foreach (var verDir in Directory.EnumerateDirectories(versionsDir))
            {
                var savesDir = Path.Combine(verDir, "saves");
                if (!Directory.Exists(savesDir)) continue;
                foreach (var wDir in Directory.EnumerateDirectories(savesDir))
                {
                    var wName = Path.GetFileName(wDir);
                    if (wName.Equals("NEI", StringComparison.OrdinalIgnoreCase) || wName.StartsWith('.')) continue;
                    if (!File.Exists(Path.Combine(wDir, "level.dat"))) continue;
                    var totalBytes = Directory.EnumerateFiles(wDir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
                    if (totalBytes > 25L * 1024 * 1024 && totalBytes < 450L * 1024 * 1024)
                    {
                        sampleSources.Add((wName, verDir));
                        break;
                    }
                }
                if (sampleSources.Count >= 2) break;
            }
        }

        foreach (var (worldName, srcRoot) in sampleSources)
        {
            var tempRoot = TestHelpers.CreateTempDir("mc_tm_real_copy");
            try
            {
                var srcWorld = Path.Combine(srcRoot, "saves", worldName);
                var dstWorld = Path.Combine(tempRoot, "saves", worldName);
                TestHelpers.CopyDirectory(srcWorld, dstWorld);

                var guard = new GameGuard(tempRoot);
                var scanner = new BackupScanner(tempRoot);
                var service = new BackupService(tempRoot, guard, scanner);

                // 1) Legacy ZIP backup
                var (zs, zj, ze) = service.StartBackup(new CreateBackupRequest(worldName, "legacy-zip", "zip", "keep_both"));
                TestAssert.True(zs && zj != null, $"Real world ZIP failed ({worldName}): {ze}");
                TestHelpers.WaitForJob(service, zj!);

                // 2) CAS Base snapshot
                var (cs1, cj1, ce1) = service.StartBackup(new CreateBackupRequest(worldName, "cas-base", "incremental", "keep_both"));
                TestAssert.True(cs1 && cj1 != null, $"Real world CAS base failed ({worldName}): {ce1}");
                TestHelpers.WaitForJob(service, cj1!);

                // 3) Mutate one marker file & create CAS Incremental snapshot
                var marker = Path.Combine(dstWorld, "tm_test_marker.txt");
                File.WriteAllText(marker, "phase-2-marker");
                var (cs2, cj2, ce2) = service.StartBackup(new CreateBackupRequest(worldName, "cas-inc", "incremental", "keep_both"));
                TestAssert.True(cs2 && cj2 != null, $"Real world CAS inc failed ({worldName}): {ce2}");
                TestHelpers.WaitForJob(service, cj2!);

                var backups = scanner.ScanBackups();
                var zipEntry = backups.First(b => b.Format == "zip" && b.Note == "legacy-zip");
                var casInc = backups.First(b => b.Format == "incremental" && b.Note == "cas-inc");
                TestAssert.True(casInc.ReusedFiles > 0, $"Expected reused files in real world ({worldName}) incremental snapshot");

                // Restore legacy ZIP (marker should disappear), then restore CAS inc (marker should reappear)
                var (_, rz, _) = service.StartRestore(new RestoreBackupRequest(zipEntry.Id, "full", AutoCloseGame: false));
                TestHelpers.WaitForJob(service, rz!);
                TestAssert.False(File.Exists(marker), "Legacy ZIP restore should remove marker");

                var (_, rc, _) = service.StartRestore(new RestoreBackupRequest(casInc.Id, "full", AutoCloseGame: false));
                TestHelpers.WaitForJob(service, rc!);
                TestAssert.Equal("phase-2-marker", File.ReadAllText(marker), "CAS incremental restore should recover marker");
            }
            finally
            {
                TestHelpers.SafeDeleteDir(tempRoot);
            }
        }
    }

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }
}
