using GtnhBackupManager;

namespace McTimeMachine.Tests;

internal static class GameRootDiscoveryTests
{
    public static void RunAll()
    {
        TestUpwardArbitraryDepthDetection();
        TestBracketAndChineseFolderDetection();
        TestBackupFolderSavesExclusion();
        TestLauncherRootMultiAndSingleVersionDetection();
        TestParseHmclAndOfficialConfigs();
        TestClassifyLauncherAndVersion();
        TestRejectNonMinecraftFalsePositives();
    }

    private static void CreateDummyWorld(string gameRoot, string worldName)
    {
        var wDir = Path.Combine(gameRoot, "saves", worldName);
        Directory.CreateDirectory(wDir);
        File.WriteAllBytes(Path.Combine(wDir, "level.dat"), TestHelpers.BuildLevelDatBytes(levelName: worldName));
    }

    private static void TestUpwardArbitraryDepthDetection()
    {
        var temp = TestHelpers.CreateTempDir("disc_upward");
        try
        {
            var gameRoot = Path.Combine(temp, "PCL", ".minecraft", "versions", "1.20.4-Survival");
            CreateDummyWorld(gameRoot, "MainWorld");

            // 7 levels deep inside mods/a/b/c/d/e/f
            var deep7 = Path.Combine(gameRoot, "mods", "a", "b", "c", "d", "e", "f");
            Directory.CreateDirectory(deep7);
            var resDeep = GameRootDiscovery.DetectNearbyContext(deep7, deep7);
            TestAssert.Equal(gameRoot, resDeep.DirectRoot, "Should resolve game root from 7 levels deep");

            // Inside saves\MainWorld\region
            var inSaves = Path.Combine(gameRoot, "saves", "MainWorld", "region");
            Directory.CreateDirectory(inSaves);
            var resSaves = GameRootDiscovery.DetectNearbyContext(inSaves, inSaves);
            TestAssert.Equal(gameRoot, resSaves.DirectRoot, "Should resolve game root from inside saves\\world\\region");

            // Inside MinecraftBackups\sub
            var inBackups = Path.Combine(gameRoot, "MinecraftBackups", "sub");
            Directory.CreateDirectory(inBackups);
            var resBackups = GameRootDiscovery.DetectNearbyContext(inBackups, inBackups);
            TestAssert.Equal(gameRoot, resBackups.DirectRoot, "Should resolve parent game root from inside MinecraftBackups");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(temp);
        }
    }

    private static void TestBracketAndChineseFolderDetection()
    {
        var temp = TestHelpers.CreateTempDir("disc_bracket_cn");
        try
        {
            var gameRoot = Path.Combine(temp, "PCL", ".minecraft", "versions", "[Pack-测试版本]");
            CreateDummyWorld(gameRoot, "PlanetSave");

            // Directly inside [Pack-测试版本]
            var directRes = GameRootDiscovery.DetectNearbyContext(gameRoot, gameRoot);
            TestAssert.Equal(gameRoot, directRes.DirectRoot, "Direct detection on bracket/Chinese folder must resolve exact root");

            // Inside nested subfolder of [Pack-测试版本]
            var nested = Path.Combine(gameRoot, "config", "sub");
            Directory.CreateDirectory(nested);
            var nestedRes = GameRootDiscovery.DetectNearbyContext(nested, nested);
            TestAssert.Equal(gameRoot, nestedRes.DirectRoot, "Nested detection inside bracket/Chinese folder must resolve exact root");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(temp);
        }
    }

    private static void TestBackupFolderSavesExclusion()
    {
        var temp = TestHelpers.CreateTempDir("disc_backup_excl");
        try
        {
            var gameRoot = Path.Combine(temp, "MyGame");
            CreateDummyWorld(gameRoot, "WorldA");

            // Put a fake/extracted world copy inside MinecraftBackups\RestoreCopy\saves
            var backedUpCopy = Path.Combine(gameRoot, "MinecraftBackups", "RestoreCopy");
            CreateDummyWorld(backedUpCopy, "OldCopy");
            var insideCopyMods = Path.Combine(backedUpCopy, "mods");
            Directory.CreateDirectory(insideCopyMods);

            TestAssert.False(GameRootDiscovery.IsValidGameRoot(backedUpCopy), "Backup copy folder must not be valid game root");

            var detected = GameRootDiscovery.DetectNearbyContext(insideCopyMods, insideCopyMods);
            TestAssert.Equal(gameRoot, detected.DirectRoot, "Should skip backed-up saves inside MinecraftBackups and resolve real gameRoot");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(temp);
        }
    }

    private static void TestLauncherRootMultiAndSingleVersionDetection()
    {
        var temp = TestHelpers.CreateTempDir("disc_launcher");
        try
        {
            var launcherDir = Path.Combine(temp, "PCL");
            var v1 = Path.Combine(launcherDir, ".minecraft", "versions", "1.12.2-Forge");
            var v2 = Path.Combine(launcherDir, ".minecraft", "versions", "1.20.4-Fabric");
            var v3 = Path.Combine(launcherDir, ".minecraft", "versions", "1.21-Vanilla");
            CreateDummyWorld(v1, "W1");
            CreateDummyWorld(v2, "W2");
            CreateDummyWorld(v2, "W2_Extra");
            Directory.CreateDirectory(Path.Combine(v3, "saves"));

            // Multi-version launcher root: DirectRoot is null, LauncherRoots lists all 3
            var multi = GameRootDiscovery.DetectNearbyContext(launcherDir, launcherDir);
            TestAssert.Equal(null, multi.DirectRoot, "Multi-version launcher root should keep DirectRoot null");
            TestAssert.Equal(3, multi.LauncherRoots.Count, "LauncherRoots should find all 3 versions");
            TestAssert.True(multi.LauncherRoots.All(r => r.Launcher == "PCL" && r.IsNearby), "All should be classified as PCL & IsNearby");

            // Single-version launcher root auto-enters DirectRoot
            var singleLauncher = Path.Combine(temp, "SingleHMCL");
            var sv = Path.Combine(singleLauncher, ".minecraft", "versions", "1.19.2-Solo");
            CreateDummyWorld(sv, "SoloWorld");
            var single = GameRootDiscovery.DetectNearbyContext(singleLauncher, singleLauncher);
            TestAssert.Equal(sv, single.DirectRoot, "Single-version launcher root should auto-enter DirectRoot");
            TestAssert.Equal(1, single.LauncherRoots.Count, "Single-version LauncherRoots count should be 1");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(temp);
        }
    }

    private static void TestParseHmclAndOfficialConfigs()
    {
        var temp = TestHelpers.CreateTempDir("disc_cfg");
        try
        {
            var hmclPath = Path.Combine(temp, "hmcl.json");
            File.WriteAllText(hmclPath, @"{
  ""configurations"": {
    ""Default"": { ""gameDir"": ""D:\\Games\\MC\\.minecraft"" },
    ""PackTwo"": { ""gameDir"": ""E:\\我的世界\\HMCL\\.minecraft\\versions\\1.20.1"" }
  }
}");
            var hmclDirs = GameRootDiscovery.ParseHmclConfigFile(hmclPath);
            TestAssert.Equal(2, hmclDirs.Count, "Should parse 2 gameDir entries from hmcl.json");
            TestAssert.Contains(hmclDirs[1], "我的世界", "Should preserve Chinese paths in hmcl.json");

            var profPath = Path.Combine(temp, "launcher_profiles.json");
            File.WriteAllText(profPath, @"{
  ""profiles"": {
    ""p1"": { ""name"": ""Vanilla"", ""gameDir"": ""D:\\MC\\Vanilla"" },
    ""p2"": { ""name"": ""Legacy"" }
  }
}");
            var profDirs = GameRootDiscovery.ParseOfficialLauncherProfiles(profPath);
            TestAssert.Equal(1, profDirs.Count, "Should parse 1 explicit gameDir from launcher_profiles.json");
            TestAssert.Equal(@"D:\MC\Vanilla", profDirs[0], "Official profile gameDir mismatch");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(temp);
        }
    }

    private static void TestClassifyLauncherAndVersion()
    {
        var (l1, v1, _) = GameRootDiscovery.ClassifyLauncherAndVersion(@"E:\Game\PCL\.minecraft\versions\1.20.4");
        TestAssert.Equal("PCL", l1, "Should classify PCL path");
        TestAssert.Equal("1.20.4", v1, "Should extract version name");

        var (l2, v2, _) = GameRootDiscovery.ClassifyLauncherAndVersion(@"C:\Users\u\AppData\Roaming\PrismLauncher\instances\MyPack\.minecraft");
        TestAssert.Equal("PrismLauncher", l2, "Should classify PrismLauncher path");
        TestAssert.Equal("MyPack", v2, "Should use instance folder name instead of .minecraft");

        var (l3, v3, _) = GameRootDiscovery.ClassifyLauncherAndVersion(@"C:\Users\u\curseforge\minecraft\Instances\ModdedPack");
        TestAssert.Equal("CurseForge", l3, "Should classify CurseForge path");
        TestAssert.Equal("ModdedPack", v3, "Should extract CurseForge instance name");
    }

    private static void TestRejectNonMinecraftFalsePositives()
    {
        var temp = TestHelpers.CreateTempDir("disc_fp_reject");
        try
        {
            // Non-MC apps with saves/, config/, logs/, non-MC files
            foreach (var appName in new[] { "Cisco Packet Tracer 9.0.1", "Sid Meier's Civilization VI", "WarThunder", "WallWorld" })
            {
                var appDir = Path.Combine(temp, "Apps", appName);
                Directory.CreateDirectory(Path.Combine(appDir, "saves"));
                Directory.CreateDirectory(Path.Combine(appDir, "config"));
                Directory.CreateDirectory(Path.Combine(appDir, "logs"));
                File.WriteAllText(Path.Combine(appDir, "saves", "project1.pkt"), "non-mc-save");

                TestAssert.False(GameRootDiscovery.IsValidGameRoot(appDir), $"Non-MC directory '{appName}' must NOT be recognized");
            }

            var nearbyFake = GameRootDiscovery.DetectNearbyContext(Path.Combine(temp, "Apps"), Path.Combine(temp, "Apps"));
            TestAssert.Equal(null, nearbyFake.DirectRoot, "Non-MC parent directory must have DirectRoot == null");
            TestAssert.Equal(0, nearbyFake.LauncherRoots.Count, "Non-MC parent directory must not discover fake apps");

            // Genuine empty-saves MC 1.2.2 (options.txt + texturepacks + saves)
            var mc122 = Path.Combine(temp, "RealMC", "Old122");
            Directory.CreateDirectory(Path.Combine(mc122, "saves"));
            Directory.CreateDirectory(Path.Combine(mc122, "texturepacks"));
            File.WriteAllText(Path.Combine(mc122, "options.txt"), "music:1.0\n");
            TestAssert.True(GameRootDiscovery.IsValidGameRoot(mc122), "MC 1.2.2 with options.txt must be recognized even with 0 worlds");

            // Genuine empty-saves MC 1.20.4 (options.txt + saves)
            var mc1204 = Path.Combine(temp, "RealMC", "Modern1204");
            Directory.CreateDirectory(Path.Combine(mc1204, "saves"));
            File.WriteAllText(Path.Combine(mc1204, "options.txt"), "version:3700\n");
            TestAssert.True(GameRootDiscovery.IsValidGameRoot(mc1204), "MC 1.20.4 with options.txt must be recognized even with 0 worlds");

            // Genuine empty-saves version-isolated (PCL\.minecraft\versions\1.21-Empty\saves)
            var mcIsolated = Path.Combine(temp, "RealMC", "PCL", ".minecraft", "versions", "1.21-Empty");
            Directory.CreateDirectory(Path.Combine(mcIsolated, "saves"));
            TestAssert.True(GameRootDiscovery.IsValidGameRoot(mcIsolated), "Version-isolated .minecraft\\versions\\<ver> must be recognized even with 0 worlds");
        }
        finally
        {
            TestHelpers.SafeDeleteDir(temp);
        }
    }
}
