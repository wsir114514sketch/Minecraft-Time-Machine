using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using GtnhBackupManager;

namespace McTimeMachine.Tests;

internal static class WorldPreviewTests
{
    public static void RunAll()
    {
        TestMc122UltraOldPreview();
        TestMc1710FmlAndUuidCachePreview();
        TestMc1165WorldGenSeedAndStringDim();
        TestMc1215ComponentsAndEquipmentAcrossAllBackupFormats();
        TestCorruptedNbtGracefulFallback();
        TestRealOldWorldCopyPreview();
    }

    private static void TestMc122UltraOldPreview()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_prev_122");
        try
        {
            var worldDir = Path.Combine(root, "saves", "Old122");
            Directory.CreateDirectory(Path.Combine(worldDir, "players"));

            // MC 1.2.2 level.dat: NO Version compound, NO DayTime, Health is TAG_Short, numeric short item IDs
            var levelBytes = BuildCustomLevelDat(ms =>
            {
                TestHelpers.WriteStringTag(ms, "LevelName", "Classic 1.2.2");
                TestHelpers.WriteLongTag(ms, "Time", 78000L); // Day 3, tick 6000 (12:00)
                TestHelpers.WriteIntTag(ms, "GameType", 0);
                TestHelpers.WriteByteTag(ms, "hardcore", 0);
                TestHelpers.WriteLongTag(ms, "RandomSeed", -9876543210L);
                TestHelpers.WriteIntTag(ms, "version", 19133);

                // Embedded Data.Player
                TestHelpers.WriteTagHeader(ms, 10, "Player");
                WritePosList(ms, 12.5, 64.0, -33.25);
                TestHelpers.WriteShortTag(ms, "Health", 18); // TAG_Short in 1.2.2!
                TestHelpers.WriteIntTag(ms, "foodLevel", 20);
                TestHelpers.WriteIntTag(ms, "XpLevel", 7);
                TestHelpers.WriteIntTag(ms, "Dimension", 0);
                // Inventory with numeric TAG_Short id
                WriteListHeader(ms, "Inventory", 10, 2);
                // Slot 0: diamond sword (276)
                TestHelpers.WriteByteTag(ms, "Slot", 0);
                TestHelpers.WriteShortTag(ms, "id", 276);
                TestHelpers.WriteByteTag(ms, "Count", 1);
                TestHelpers.WriteShortTag(ms, "Damage", 5);
                ms.WriteByte(0);
                // Slot 103: diamond helmet (310)
                TestHelpers.WriteByteTag(ms, "Slot", 103);
                TestHelpers.WriteShortTag(ms, "id", 310);
                TestHelpers.WriteByteTag(ms, "Count", 1);
                ms.WriteByte(0);

                ms.WriteByte(0); // End Player
            });
            File.WriteAllBytes(Path.Combine(worldDir, "level.dat"), levelBytes);

            // Legacy pre-UUID players/Steve.dat
            var steveBytes = GzipWrap(ms =>
            {
                TestHelpers.WriteTagHeader(ms, 10, "");
                WritePosList(ms, 100.0, 70.0, 200.0);
                TestHelpers.WriteShortTag(ms, "Health", 14);
                TestHelpers.WriteIntTag(ms, "Dimension", -1);
                ms.WriteByte(0);
            });
            File.WriteAllBytes(Path.Combine(worldDir, "players", "Steve.dat"), steveBytes);

            var scanner = new BackupScanner(root);
            var previewSvc = new WorldPreviewService(root, scanner);
            var res = previewSvc.PreviewLiveWorld("Old122");

            TestAssert.True(res.Ok, "1.2.2 preview must succeed");
            TestAssert.Equal("Classic 1.2.2", res.LevelName, "1.2.2 LevelName");
            TestAssert.Equal("-9876543210", res.Seed, "1.2.2 RandomSeed");
            TestAssert.Equal(3, res.InGameDays, "1.2.2 InGameDays");
            TestAssert.True(res.McVersion == null && res.VersionHint != null && res.VersionHint.Contains("1.2.1"), "1.2.2 version hint");
            TestAssert.True(res.UnavailableFields.Count > 0, "Should explain missing exact MC version field");

            TestAssert.Equal(2, res.Players.Count, "Expected singleplayer + players/Steve.dat");
            var sp = res.Players[0];
            TestAssert.Equal(18.0, sp.Health, "1.2.2 TAG_Short Health");
            TestAssert.Equal(12.5, sp.X, "1.2.2 Pos X");
            TestAssert.Equal("minecraft:diamond_sword", sp.Inventory[0].ItemId, "Numeric ID 276 mapped to diamond_sword");
            TestAssert.Equal("minecraft:diamond_helmet", sp.Equipment[0].ItemId, "Numeric armor ID 310 mapped to diamond_helmet");

            var steve = res.Players[1];
            TestAssert.Equal("Steve", steve.PlayerName, "Legacy players/Steve.dat player name");
            TestAssert.Contains(steve.DimensionLabel ?? "", "下界", "Dimension -1 label");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestMc1710FmlAndUuidCachePreview()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_prev_1710");
        try
        {
            var worldDir = Path.Combine(root, "saves", "Modded1710");
            Directory.CreateDirectory(Path.Combine(worldDir, "playerdata"));
            var uuid = "12345678-1234-1234-1234-123456789abc";
            File.WriteAllText(Path.Combine(root, "usernamecache.json"), $"{{\"{uuid}\": \"BuilderOne\"}}");

            var levelBytes = GzipWrap(ms =>
            {
                TestHelpers.WriteTagHeader(ms, 10, "");
                TestHelpers.WriteTagHeader(ms, 10, "Data");
                TestHelpers.WriteStringTag(ms, "LevelName", "Modded 1.7.10");
                TestHelpers.WriteLongTag(ms, "Time", 240000L);
                TestHelpers.WriteLongTag(ms, "DayTime", 14000L);
                TestHelpers.WriteIntTag(ms, "GameType", 0);
                TestHelpers.WriteLongTag(ms, "RandomSeed", 424242L);
                TestHelpers.WriteIntTag(ms, "version", 19133);
                ms.WriteByte(0); // End Data

                // FML ItemData numeric registry map
                TestHelpers.WriteTagHeader(ms, 10, "FML");
                WriteListHeader(ms, "ItemData", 10, 1);
                TestHelpers.WriteStringTag(ms, "K", "\u0002custommod:quantum_wrench");
                TestHelpers.WriteIntTag(ms, "V", 4123);
                ms.WriteByte(0); // End item entry
                ms.WriteByte(0); // End FML
                ms.WriteByte(0); // End Root
            });
            File.WriteAllBytes(Path.Combine(worldDir, "level.dat"), levelBytes);

            var playerBytes = GzipWrap(ms =>
            {
                TestHelpers.WriteTagHeader(ms, 10, "");
                WritePosList(ms, -50.2, 82.0, 19.8);
                TestHelpers.WriteShortTag(ms, "Health", 19);
                TestHelpers.WriteFloatTag(ms, "HealF", 19.5f); // 1.7.10 uses HealF float!
                TestHelpers.WriteIntTag(ms, "Dimension", 7);
                WriteListHeader(ms, "Inventory", 10, 1);
                TestHelpers.WriteByteTag(ms, "Slot", 0);
                TestHelpers.WriteShortTag(ms, "id", 4123);
                TestHelpers.WriteByteTag(ms, "Count", 1);
                ms.WriteByte(0);
                ms.WriteByte(0);
            });
            File.WriteAllBytes(Path.Combine(worldDir, "playerdata", $"{uuid}.dat"), playerBytes);

            var scanner = new BackupScanner(root);
            var previewSvc = new WorldPreviewService(root, scanner);
            var res = previewSvc.PreviewLiveWorld("Modded1710");

            TestAssert.True(res.Ok, "1.7.10 preview must succeed");
            TestAssert.Equal(1, res.Players.Count, "Expected 1 playerdata entry");
            var p = res.Players[0];
            TestAssert.Equal("BuilderOne", p.PlayerName, "UUID resolved via usernamecache.json");
            TestAssert.Equal(19.5, p.Health, "1.7.10 HealF float preferred over short Health");
            TestAssert.Equal("custommod:quantum_wrench", p.Inventory[0].ItemId, "FML ItemData numeric ID resolved");
            TestAssert.Contains(p.DimensionLabel ?? "", "7", "Custom dimension ID 7 shown");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestMc1165WorldGenSeedAndStringDim()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_prev_1165");
        try
        {
            var worldDir = Path.Combine(root, "saves", "World1165");
            Directory.CreateDirectory(worldDir);

            var levelBytes = BuildCustomLevelDat(ms =>
            {
                TestHelpers.WriteStringTag(ms, "LevelName", "Nether Update");
                TestHelpers.WriteLongTag(ms, "Time", 48000L);
                TestHelpers.WriteLongTag(ms, "DayTime", 6000L);
                TestHelpers.WriteIntTag(ms, "GameType", 0);
                TestHelpers.WriteByteTag(ms, "hardcore", 1);

                TestHelpers.WriteTagHeader(ms, 10, "Version");
                TestHelpers.WriteStringTag(ms, "Name", "1.16.5");
                TestHelpers.WriteIntTag(ms, "Id", 2586);
                ms.WriteByte(0);

                TestHelpers.WriteTagHeader(ms, 10, "WorldGenSettings");
                TestHelpers.WriteLongTag(ms, "seed", 777888999000L);
                ms.WriteByte(0);

                TestHelpers.WriteTagHeader(ms, 10, "Player");
                WritePosList(ms, 10.0, 40.0, 20.0);
                TestHelpers.WriteFloatTag(ms, "Health", 20.0f);
                TestHelpers.WriteStringTag(ms, "Dimension", "minecraft:the_nether");
                ms.WriteByte(0);
            });
            File.WriteAllBytes(Path.Combine(worldDir, "level.dat"), levelBytes);

            var scanner = new BackupScanner(root);
            var previewSvc = new WorldPreviewService(root, scanner);
            var res = previewSvc.PreviewLiveWorld("World1165");

            TestAssert.True(res.Ok, "1.16.5 preview must succeed");
            TestAssert.Equal("1.16.5", res.McVersion, "1.16.5 version");
            TestAssert.Equal("777888999000", res.Seed, "1.16.5 WorldGenSettings.seed");
            TestAssert.Equal(true, res.Hardcore, "Hardcore flag");
            TestAssert.Contains(res.Players[0].DimensionLabel ?? "", "下界", "1.16+ string dimension");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestMc1215ComponentsAndEquipmentAcrossAllBackupFormats()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_prev_1215");
        try
        {
            var worldDir = Path.Combine(root, "saves", "Modern1215");
            Directory.CreateDirectory(worldDir);

            var levelBytes = BuildCustomLevelDat(ms =>
            {
                TestHelpers.WriteStringTag(ms, "LevelName", "Modern 1.21.5");
                TestHelpers.WriteLongTag(ms, "Time", 96000L);
                TestHelpers.WriteLongTag(ms, "DayTime", 18000L);
                TestHelpers.WriteIntTag(ms, "GameType", 0);
                TestHelpers.WriteTagHeader(ms, 10, "Version");
                TestHelpers.WriteStringTag(ms, "Name", "1.21.5");
                TestHelpers.WriteIntTag(ms, "Id", 4325);
                ms.WriteByte(0);

                TestHelpers.WriteTagHeader(ms, 10, "WorldGenSettings");
                TestHelpers.WriteLongTag(ms, "seed", 20260101L);
                ms.WriteByte(0);

                TestHelpers.WriteTagHeader(ms, 10, "Player");
                WritePosList(ms, 1.5, 65.0, -2.5);
                TestHelpers.WriteFloatTag(ms, "Health", 16.5f);
                TestHelpers.WriteStringTag(ms, "Dimension", "minecraft:overworld");

                // 1.20.5+ lowercase count + components in Inventory
                WriteListHeader(ms, "Inventory", 10, 1);
                TestHelpers.WriteByteTag(ms, "Slot", 0);
                TestHelpers.WriteStringTag(ms, "id", "minecraft:netherite_pickaxe");
                TestHelpers.WriteIntTag(ms, "count", 1);
                TestHelpers.WriteTagHeader(ms, 10, "components");
                TestHelpers.WriteIntTag(ms, "minecraft:damage", 42);
                TestHelpers.WriteTagHeader(ms, 10, "minecraft:enchantments");
                TestHelpers.WriteIntTag(ms, "minecraft:efficiency", 5);
                ms.WriteByte(0);
                ms.WriteByte(0);
                ms.WriteByte(0); // End item

                // 1.21.5+ equipment compound
                TestHelpers.WriteTagHeader(ms, 10, "equipment");
                TestHelpers.WriteTagHeader(ms, 10, "head");
                TestHelpers.WriteStringTag(ms, "id", "minecraft:netherite_helmet");
                TestHelpers.WriteIntTag(ms, "count", 1);
                ms.WriteByte(0);
                TestHelpers.WriteTagHeader(ms, 10, "offhand");
                TestHelpers.WriteStringTag(ms, "id", "minecraft:shield");
                TestHelpers.WriteIntTag(ms, "count", 1);
                ms.WriteByte(0);
                ms.WriteByte(0); // End equipment

                ms.WriteByte(0); // End Player
            });
            File.WriteAllBytes(Path.Combine(worldDir, "level.dat"), levelBytes);

            var guard = new GameGuard(root);
            var scanner = new BackupScanner(root);
            var service = new BackupService(root, guard, scanner);
            var previewSvc = new WorldPreviewService(root, scanner);

            // Create ZIP, Folder, and CAS backups of this 1.21.5 world
            foreach (var fmt in new[] { "zip", "folder", "incremental" })
            {
                var (_, jid, err) = service.StartBackup(new CreateBackupRequest("Modern1215", fmt, fmt, "keep_both"));
                TestAssert.True(jid != null, $"Backup {fmt} failed: {err}");
                TestHelpers.WaitForJob(service, jid!);
            }

            var backups = scanner.ScanBackups();
            TestAssert.Equal(3, backups.Count, "Expected 3 backups (zip, folder, incremental)");

            foreach (var bk in backups)
            {
                var res = previewSvc.PreviewBackup(bk);
                TestAssert.True(res.Ok, $"Preview failed for format {bk.Format}");
                TestAssert.Equal("1.21.5", res.McVersion, $"MC version for {bk.Format}");
                TestAssert.Equal("20260101", res.Seed, $"Seed for {bk.Format}");
                var p = res.Players[0];
                TestAssert.Equal("minecraft:netherite_pickaxe", p.Inventory[0].ItemId, $"Pickaxe in {bk.Format}");
                TestAssert.Equal(42, p.Inventory[0].Damage, $"Component damage in {bk.Format}");
                TestAssert.True(p.Inventory[0].Enchantments.Any(e => e.Contains("efficiency")), $"Enchantment in {bk.Format}");
                TestAssert.True(p.Equipment.Any(e => e.ItemId == "minecraft:netherite_helmet"), $"1.21.5 equipment.head in {bk.Format}");
                TestAssert.True(p.Equipment.Any(e => e.ItemId == "minecraft:shield"), $"1.21.5 equipment.offhand in {bk.Format}");
            }
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestCorruptedNbtGracefulFallback()
    {
        var root = TestHelpers.CreateTempDir("mc_tm_prev_bad");
        try
        {
            var worldDir = Path.Combine(root, "saves", "BrokenWorld");
            Directory.CreateDirectory(worldDir);
            File.WriteAllBytes(Path.Combine(worldDir, "level.dat"), new byte[] { 0x1F, 0x8B, 0x08, 0xFF, 0x00, 0xAA });

            var scanner = new BackupScanner(root);
            var previewSvc = new WorldPreviewService(root, scanner);
            var res = previewSvc.PreviewLiveWorld("BrokenWorld");

            TestAssert.False(res.Ok, "Corrupted NBT should report Ok=false cleanly without throwing");
            TestAssert.True(res.Warnings.Count > 0, "Should explain why parsing failed");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static void TestRealOldWorldCopyPreview()
    {
        var srcWorld = @"E:\Game\PCL\.minecraft\versions\1.4.7\saves\新的世界";
        if (!Directory.Exists(srcWorld)) return;

        var root = TestHelpers.CreateTempDir("mc_tm_prev_real147");
        try
        {
            var dstWorld = Path.Combine(root, "saves", "新的世界");
            TestHelpers.CopyDirectory(srcWorld, dstWorld);

            var scanner = new BackupScanner(root);
            var previewSvc = new WorldPreviewService(root, scanner);
            var res = previewSvc.PreviewLiveWorld("新的世界");

            TestAssert.True(res.Ok, "Real 1.4.7 world copy preview must succeed");
            TestAssert.True(!string.IsNullOrEmpty(res.Seed), "Real 1.4.7 world must parse RandomSeed");
            TestAssert.True(res.Players.Count >= 1, "Real 1.4.7 world must parse player");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(root);
        }
    }

    private static byte[] BuildCustomLevelDat(Action<MemoryStream> writeDataChildren)
    {
        return GzipWrap(ms =>
        {
            TestHelpers.WriteTagHeader(ms, 10, "");
            TestHelpers.WriteTagHeader(ms, 10, "Data");
            writeDataChildren(ms);
            ms.WriteByte(0); // End Data
            ms.WriteByte(0); // End Root
        });
    }

    private static byte[] GzipWrap(Action<MemoryStream> writeRaw)
    {
        using var raw = new MemoryStream();
        writeRaw(raw);
        using var gzOut = new MemoryStream();
        using (var gz = new GZipStream(gzOut, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(gz);
        }
        return gzOut.ToArray();
    }

    private static void WritePosList(MemoryStream ms, double x, double y, double z)
    {
        WriteListHeader(ms, "Pos", 6, 3);
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(buf, x); ms.Write(buf);
        BinaryPrimitives.WriteDoubleBigEndian(buf, y); ms.Write(buf);
        BinaryPrimitives.WriteDoubleBigEndian(buf, z); ms.Write(buf);
    }

    private static void WriteListHeader(MemoryStream ms, string name, byte elemType, int count)
    {
        TestHelpers.WriteTagHeader(ms, 9, name);
        ms.WriteByte(elemType);
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, count);
        ms.Write(buf);
    }
}
