using System.IO.Compression;
using System.Text;
using System.Text.Json;
using GtnhBackupManager;

namespace McTimeMachine.Tests;

internal static class SecurityAndFaultTests
{
    public static void RunAll()
    {
        TestCrashPowerLossRestoreRecovery();
        TestCorruptedZipDetectedAndBlockedBeforeRestore();
        TestCorruptedCasBlobDetectedAndAutoRepaired();
        TestRestorePreflightUncompressedZipEstimation();
        TestLiveBackupConsistencyMutationDetection();
        TestProcessGuardStrictInstanceMatching();
    }

    private static void TestCrashPowerLossRestoreRecovery()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_crash_recover");
        try
        {
            var worldDir = TestHelpers.CreateSyntheticWorld(root, "CrashWorld", "1.20.4");
            var marker = Path.Combine(worldDir, "data", "custom.txt");
            File.WriteAllText(marker, "original-precious-data");

            // Simulate power loss mid-swap: live world moved to swapSlot, partial staged dir moved to liveDir
            var restoreTmp = Path.Combine(root, ".mc_restore_tmp");
            var swapDir = Path.Combine(restoreTmp, ".tmp_swap_sim");
            var stageDir = Path.Combine(restoreTmp, ".tmp_stage_sim");
            Directory.CreateDirectory(swapDir);
            Directory.CreateDirectory(stageDir);

            var swapSlot = Path.Combine(swapDir, "old_0");
            Directory.Move(worldDir, swapSlot);

            // Simulate incomplete staged world moved into liveDir
            Directory.CreateDirectory(worldDir);
            File.WriteAllText(Path.Combine(worldDir, "partial_corrupt.txt"), "incomplete");
            var stagedTarget = Path.Combine(stageDir, "saves", "CrashWorld");

            var journal = new BackupService.RestoreJournal
            {
                JobId = "sim001",
                WorldName = "CrashWorld",
                State = "swapping",
                StageDir = stageDir,
                SwapDir = swapDir,
                MovedOld = new List<BackupService.RestoreJournalMove> { new(worldDir, swapSlot) },
                MovedNew = new List<BackupService.RestoreJournalMove> { new(worldDir, stagedTarget) }
            };
            File.WriteAllText(
                Path.Combine(restoreTmp, "restore-journal.json"),
                JsonSerializer.Serialize(journal, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
                Encoding.UTF8);

            // Startup CleanupStaleTemps MUST recover the original world instead of deleting .mc_restore_tmp!
            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);
            service.CleanupStaleTemps();

            TestAssert.True(Directory.Exists(worldDir), "Original world directory must be recovered");
            TestAssert.True(NbtLevelReader.IsValidLevelDat(Path.Combine(worldDir, "level.dat")), "Recovered level.dat must be valid");
            TestAssert.Equal("original-precious-data", File.ReadAllText(marker), "Original precious world data must be intact");
            TestAssert.False(File.Exists(Path.Combine(worldDir, "partial_corrupt.txt")), "Partial staged file must be rolled back");
            TestAssert.True(!string.IsNullOrEmpty(service.LastRecoveryNotice), "Recovery notice must be recorded");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestCorruptedZipDetectedAndBlockedBeforeRestore()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_corrupt_zip");
        try
        {
            var worldDir = TestHelpers.CreateSyntheticWorld(root, "ZipCheckWorld", "1.19.4", extraRegionBytes: 32 * 1024);
            var marker = Path.Combine(worldDir, "data", "custom.txt");

            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);
            using var integrity = new IntegrityCheckService(root, scanner, () => service.HasActiveJob());
            service.SetIntegrityService(integrity);

            var (_, j1, _) = service.StartBackup(new CreateBackupRequest("ZipCheckWorld", "clean", "zip", "keep_both"));
            TestHelpers.WaitForJob(service, j1!);

            var bk = scanner.ScanBackups().First();
            var okCheck = integrity.VerifySingleBackup(bk);
            TestAssert.Equal("ok", okCheck.Status, "Clean ZIP should pass integrity check");
            TestAssert.True(!string.IsNullOrEmpty(okCheck.Sha256), "ZIP SHA-256 should be computed");

            // Corrupt bytes in the middle of the ZIP payload (inside compressed region data)
            var bytes = File.ReadAllBytes(bk.FullPath);
            var corruptPos = bytes.Length / 2;
            bytes[corruptPos] ^= 0xFF;
            bytes[corruptPos + 1] ^= 0xAA;
            File.WriteAllBytes(bk.FullPath, bytes);

            var badCheck = integrity.VerifySingleBackup(bk);
            TestAssert.Equal("corrupted", badCheck.Status, "Corrupted ZIP must be detected");

            // Mutate live world and verify restore refuses to modify live world
            File.WriteAllText(marker, "live-untouched");
            var (_, rj, _) = service.StartRestore(new RestoreBackupRequest(bk.Id, "full", AutoCloseGame: false));
            TestAssert.True(rj != null, "Restore job should start and fail during pre-check");

            var deadline = DateTime.UtcNow.AddSeconds(15);
            JobState? finalJob = null;
            while (DateTime.UtcNow < deadline)
            {
                finalJob = service.GetJob(rj!);
                if (finalJob != null && finalJob.Status != "running") break;
                Thread.Sleep(50);
            }
            TestAssert.Equal("failed", finalJob?.Status, "Corrupted ZIP restore MUST fail");
            TestAssert.Equal("live-untouched", File.ReadAllText(marker), "Live world MUST remain untouched when backup is corrupted");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestCorruptedCasBlobDetectedAndAutoRepaired()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_corrupt_cas");
        try
        {
            var worldDir = TestHelpers.CreateSyntheticWorld(root, "CasRepairWorld", "1.20.4", extraRegionBytes: 16 * 1024);
            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);
            using var integrity = new IntegrityCheckService(root, scanner, () => service.HasActiveJob());
            service.SetIntegrityService(integrity);

            // Create both a ZIP backup and a CAS snapshot
            var (_, jz, _) = service.StartBackup(new CreateBackupRequest("CasRepairWorld", "zip-source", "zip", "keep_both"));
            TestHelpers.WaitForJob(service, jz!);
            var (_, jc, _) = service.StartBackup(new CreateBackupRequest("CasRepairWorld", "cas-target", "incremental", "keep_both"));
            TestHelpers.WaitForJob(service, jc!);

            var casEntry = scanner.ScanBackups().First(b => b.Format == "incremental");
            var manifest = scanner.CasStore.LoadManifest(casEntry.SnapshotId!)!;
            var regionEntry = manifest.Files.First(f => f.Path.EndsWith("r.0.0.mca", StringComparison.OrdinalIgnoreCase));
            var blobPath = scanner.CasStore.GetBlobPath(regionEntry.Sha256);

            // Corrupt/delete the region blob in CAS AND change live region file so repair must recover from ZIP!
            File.Delete(blobPath);
            File.WriteAllBytes(Path.Combine(worldDir, "region", "r.0.0.mca"), new byte[] { 1, 2, 3, 4 });

            var brokenCheck = integrity.VerifySingleBackup(casEntry);
            TestAssert.Equal("corrupted", brokenCheck.Status, "Missing CAS blob must be flagged corrupted");
            TestAssert.True(brokenCheck.CanAutoRepair, "Missing CAS blob should be marked repairable");

            // Auto-repair should find the matching blob inside the healthy ZIP backup and restore it!
            var repairRes = integrity.TryAutoRepair(casEntry.Id);
            TestAssert.True(repairRes.Ok && repairRes.RepairedCount >= 1, $"Auto-repair failed: {string.Join("; ", repairRes.Messages)}");
            TestAssert.True(File.Exists(blobPath), "Repaired CAS blob must exist on disk");

            var afterCheck = integrity.VerifySingleBackup(casEntry);
            TestAssert.Equal("ok", afterCheck.Status, "Snapshot must be healthy after auto-repair");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestRestorePreflightUncompressedZipEstimation()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_preflight");
        try
        {
            var worldDir = TestHelpers.CreateSyntheticWorld(root, "SpaceWorld", "1.20.4");
            // Create a highly compressible 12 MB zero-filled file (compresses to ~12 KB in ZIP!)
            var bigSparse = Path.Combine(worldDir, "region", "r.1.0.mca");
            File.WriteAllBytes(bigSparse, new byte[12 * 1024 * 1024]);

            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);

            var (_, j1, _) = service.StartBackup(new CreateBackupRequest("SpaceWorld", "sparse", "zip", "keep_both"));
            TestHelpers.WaitForJob(service, j1!);

            var bk = scanner.ScanBackups().First();
            TestAssert.True(bk.SizeBytes < 1024 * 1024, "Compressed ZIP should be < 1 MB");

            var preflight = service.EstimateRestorePreflight(bk.Id, "full");
            TestAssert.True(preflight.DependenciesOk, "Preflight dependencies should pass");
            TestAssert.True(preflight.BackupUncompressedBytes >= 12L * 1024 * 1024,
                $"Preflight must use uncompressed size (>= 12MB), got {preflight.BackupUncompressedBytes}");
            TestAssert.True(preflight.LiveWorldBytes >= 12L * 1024 * 1024,
                $"Preflight must measure live world size (>= 12MB), got {preflight.LiveWorldBytes}");
            // Same drive: required bytes must sum BOTH stage + live pre-rollback!
            TestAssert.Equal(1, preflight.DriveChecks.Count, "Same drive must be grouped into 1 check");
            TestAssert.True(preflight.DriveChecks[0].RequiredBytes > 24L * 1024 * 1024,
                "Same-drive required bytes must include both uncompressed stage and live pre-rollback");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestLiveBackupConsistencyMutationDetection()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_consistency");
        try
        {
            var worldDir = TestHelpers.CreateSyntheticWorld(root, "LiveMutWorld", "1.20.4");
            var customTxt = Path.Combine(worldDir, "data", "custom.txt");
            var items = new List<(string FullPath, string ArchiveRelPath, long Length)>
            {
                (customTxt, "saves/LiveMutWorld/data/custom.txt", new FileInfo(customTxt).Length)
            };

            var preSnap = BackupService.CaptureFileSnapshot(items);
            var (okBefore, _) = BackupService.CheckFileSnapshotConsistency(preSnap, items);
            TestAssert.True(okBefore, "Unmodified snapshot must be consistent");

            // Simulate game writing new data during backup
            File.WriteAllText(customTxt, "world=LiveMutWorld;v=concurrent-write-longer");
            var (okAfter, changed) = BackupService.CheckFileSnapshotConsistency(preSnap, items);
            TestAssert.False(okAfter, "Concurrent write MUST be detected as inconsistent");
            TestAssert.True(changed.Count == 1, "Expected 1 changed path reported");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestProcessGuardStrictInstanceMatching()
    {
        var targetRoot = @"E:\Games\PCL\.minecraft\versions\MySurvival";

        // 1. Non-MC Java processes (even if path contains the exact folder name!) -> MUST be false
        TestAssert.False(
            GameGuard.IsMatchingMinecraftCommandLine(
                @"java.exe -Xmx2G -jar C:\Work\MySurvival\spring-boot-app.jar", targetRoot),
            "Spring Boot Java app must NEVER match");

        TestAssert.False(
            GameGuard.IsMatchingMinecraftCommandLine(
                @"java.exe -cp E:\Games\PCL\.minecraft\versions\MySurvival\tools.jar org.gradle.launcher.GradleMain", targetRoot),
            "Gradle daemon without MC signature must NEVER match");

        // 2. Modern MC with --gameDir matching exact instance -> MUST be true
        TestAssert.True(
            GameGuard.IsMatchingMinecraftCommandLine(
                "javaw.exe -Xmx4G -cp libraries/lwjgl.jar net.minecraft.client.main.Main --username Steve --gameDir \"E:\\Games\\PCL\\.minecraft\\versions\\MySurvival\"",
                targetRoot),
            "Modern MC with matching --gameDir must match");

        // 3. Modern MC with --gameDir pointing to DIFFERENT instance (prefix collision MySurvival vs MySurvival2) -> MUST be false
        TestAssert.False(
            GameGuard.IsMatchingMinecraftCommandLine(
                "javaw.exe -Xmx4G -cp libraries/lwjgl.jar net.minecraft.client.main.Main --username Steve --gameDir \"E:\\Games\\PCL\\.minecraft\\versions\\MySurvival2\"",
                targetRoot),
            "Different MC instance with prefix-similar folder name must NOT match");

        // 4. Ultra-old MC 1.2.2 without --gameDir using natives path / TargetDirectory -> MUST be true
        TestAssert.True(
            GameGuard.IsMatchingMinecraftCommandLine(
                "javaw.exe -Djava.library.path=\"E:\\Games\\PCL\\.minecraft\\versions\\MySurvival\\natives\" -cp minecraft.jar;lwjgl.jar net.minecraft.client.Minecraft",
                targetRoot),
            "Classic 1.2.2 MC with exact instance root path must match");

        // 5. Classic 1.2.2 in different instance prefix -> MUST be false
        TestAssert.False(
            GameGuard.IsMatchingMinecraftCommandLine(
                "javaw.exe -Djava.library.path=\"E:\\Games\\PCL\\.minecraft\\versions\\MySurvival2\\natives\" -cp minecraft.jar;lwjgl.jar net.minecraft.client.Minecraft",
                targetRoot),
            "Classic 1.2.2 MC in MySurvival2 must NOT match MySurvival");
    }
}
