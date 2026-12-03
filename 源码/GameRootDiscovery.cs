using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace GtnhBackupManager;

public sealed record NearbyDetectionResult(
    string? DirectRoot,
    List<DetectedRootInfo> LauncherRoots
);

/// <summary>
/// Discovers Minecraft game instance roots both near the executable (arbitrary upward depth
/// or downward multi-version launcher root) and across the entire PC using real launcher configs.
/// </summary>
public static class GameRootDiscovery
{
    private static readonly HashSet<string> BackupContainerNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "MinecraftBackups",
        "备份存档",
        "backups",
        "simplebackups",
        "aromabackup",
        ".mc_restore_tmp",
        ".gtnh_restore_tmp"
    };

    private static readonly HashSet<string> SkipDownwardDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "saves", "mods", "config", "logs", "assets", "libraries", "runtime",
        "resourcepacks", "shaderpacks", "screenshots", "crash-reports",
        "MinecraftBackups", "备份存档", "backups", "simplebackups", "aromabackup",
        "journeymap", "xaero", "visualprospecting", "TCNodeTracker",
        ".mc_restore_tmp", ".gtnh_restore_tmp", ".git", "node_modules", "__pycache__"
    };

    private static readonly HashSet<string> SystemBlacklistDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "AppData",
        "$RECYCLE.BIN", "System Volume Information", "Recovery", "PerfLogs", "MSOCache",
        "Intel", "AMD", "NVIDIA", "Users", "node_modules", ".git", ".vs",
        "bin", "obj", "Steam", "SteamLibrary", "Epic Games", "WeGame", "WindowsApps",
        "WpSystem", "OneDriveTemp", "Temp", "tmp", "saves", "mods", "assets", "libraries", "runtime"
    };

    public static bool IsBackupContainerDirName(string name) =>
        !string.IsNullOrWhiteSpace(name) && BackupContainerNames.Contains(name.Trim());

    public static bool IsInsideBackupContainer(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parts = full.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                if (BackupContainerNames.Contains(part)) return true;
            }
        }
        catch { }
        return false;
    }

    private static readonly string[] McMarkerFiles =
    {
        "options.txt", "servers.dat", "servers.dat_old", "usercache.json", "usernamecache.json",
        "launcher_profiles.json", "optionsof.txt", "optionsshaders.txt", "lastlogin"
    };

    private static readonly string[] McMarkerDirs =
    {
        "resourcepacks", "texturepacks", "shaderpacks", "mods", "coremods",
        "journeymap", "xaero", "crash-reports", "schematics", "datapacks"
    };

    public static bool HasMinecraftFingerprint(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return false;
        try
        {
            var full = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var savesDir = Path.Combine(full, "saves");
            if (!Directory.Exists(savesDir)) return false;

            // 1. Real MC save present (saves\<world>\level.dat with GZip 1F 8B or NBT Compound 0A header)
            try
            {
                Span<byte> hdr = stackalloc byte[2];
                foreach (var dir in Directory.EnumerateDirectories(savesDir))
                {
                    var wName = Path.GetFileName(dir);
                    if (string.IsNullOrEmpty(wName) || wName.Equals("NEI", StringComparison.OrdinalIgnoreCase) || wName.StartsWith('.'))
                        continue;
                    var levelDat = Path.Combine(dir, "level.dat");
                    if (!File.Exists(levelDat)) continue;
                    var fi = new FileInfo(levelDat);
                    if (fi.Length < 2) continue;
                    using var fs = new FileStream(levelDat, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (fs.Read(hdr) >= 2 && ((hdr[0] == 0x1F && hdr[1] == 0x8B) || hdr[0] == 0x0A))
                    {
                        return true;
                    }
                }
            }
            catch { }

            // 2. Explicit MC directory / launcher version-isolation structure
            var dirName = Path.GetFileName(full);
            var parentDir = Path.GetDirectoryName(full);
            var parentName = string.IsNullOrEmpty(parentDir) ? string.Empty : Path.GetFileName(parentDir);

            if (dirName.Equals(".minecraft", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (dirName.Equals("minecraft", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(parentDir) &&
                (File.Exists(Path.Combine(parentDir, "instance.cfg")) ||
                 File.Exists(Path.Combine(parentDir, "mmc-pack.json")) ||
                 File.Exists(Path.Combine(full, "profile.json"))))
            {
                return true;
            }
            if (parentName.Equals("versions", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(parentDir))
            {
                var grandParent = Path.GetDirectoryName(parentDir);
                if (!string.IsNullOrEmpty(grandParent))
                {
                    var gpName = Path.GetFileName(grandParent);
                    var greatGrand = Path.GetDirectoryName(grandParent);
                    if (gpName.Equals(".minecraft", StringComparison.OrdinalIgnoreCase) ||
                        File.Exists(Path.Combine(grandParent, "launcher_profiles.json")) ||
                        Directory.Exists(Path.Combine(grandParent, "PCL")) ||
                        File.Exists(Path.Combine(grandParent, "hmcl.json")) ||
                        (!string.IsNullOrEmpty(greatGrand) &&
                         (Directory.Exists(Path.Combine(greatGrand, "PCL")) ||
                          File.Exists(Path.Combine(greatGrand, "hmcl.json")))))
                    {
                        return true;
                    }
                }
            }

            if ((File.Exists(Path.Combine(full, "profile.json")) ||
                 File.Exists(Path.Combine(full, "minecraftinstance.json")) ||
                 File.Exists(Path.Combine(full, "instance.cfg")) ||
                 File.Exists(Path.Combine(full, "mmc-pack.json"))) &&
                (full.Contains("PrismLauncher", StringComparison.OrdinalIgnoreCase) ||
                 full.Contains("MultiMC", StringComparison.OrdinalIgnoreCase) ||
                 full.Contains("Modrinth", StringComparison.OrdinalIgnoreCase) ||
                 full.Contains("theseus", StringComparison.OrdinalIgnoreCase) ||
                 full.Contains("curseforge", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            // 3. MC-specific config / version files
            foreach (var markerFile in McMarkerFiles)
            {
                if (File.Exists(Path.Combine(full, markerFile))) return true;
            }
            if (File.Exists(Path.Combine(full, "bin", "minecraft.jar"))) return true;
            if (!string.IsNullOrEmpty(dirName) &&
                File.Exists(Path.Combine(full, dirName + ".json")) &&
                File.Exists(Path.Combine(full, dirName + ".jar")))
            {
                return true;
            }

            // 4. At least 2 MC-specific subdirectories (excludes generic logs/config/data)
            var dirHits = 0;
            foreach (var markerDir in McMarkerDirs)
            {
                if (Directory.Exists(Path.Combine(full, markerDir)))
                {
                    dirHits++;
                    if (dirHits >= 2) return true;
                }
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsValidGameRoot(string path, bool requireMcFingerprint = true)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (IsInsideBackupContainer(full)) return false;
            if (!Directory.Exists(Path.Combine(full, "saves"))) return false;
            return !requireMcFingerprint || HasMinecraftFingerprint(full);
        }
        catch
        {
            return false;
        }
    }

    public static (int WorldCount, List<string> WorldNames, DateTimeOffset? LastPlayedAt) QuickInspectRoot(string rootPath)
    {
        var worldNames = new List<string>();
        var count = 0;
        DateTimeOffset? newest = null;
        try
        {
            var savesDir = Path.Combine(rootPath, "saves");
            if (!Directory.Exists(savesDir)) return (0, worldNames, null);
            foreach (var dir in Directory.EnumerateDirectories(savesDir))
            {
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name) || name.Equals("NEI", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.'))
                {
                    continue;
                }
                var levelDat = Path.Combine(dir, "level.dat");
                if (!File.Exists(levelDat)) continue;

                count++;
                if (worldNames.Count < 5) worldNames.Add(name);
                try
                {
                    var mtime = new DateTimeOffset(File.GetLastWriteTimeUtc(levelDat), TimeSpan.Zero);
                    if (newest == null || mtime > newest.Value) newest = mtime;
                }
                catch { }
            }
        }
        catch { }
        return (count, worldNames, newest);
    }

    public static (string Launcher, string VersionName, string Label) ClassifyLauncherAndVersion(string rootPath, string? hintLauncher = null)
    {
        var full = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var dirName = Path.GetFileName(full);
        var parentDir = Path.GetDirectoryName(full);
        var parentName = string.IsNullOrEmpty(parentDir) ? string.Empty : Path.GetFileName(parentDir);

        string versionName = dirName;
        if ((dirName.Equals("minecraft", StringComparison.OrdinalIgnoreCase) ||
             dirName.Equals(".minecraft", StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrEmpty(parentName))
        {
            var isAppDataMc = string.Equals(
                full,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft"),
                StringComparison.OrdinalIgnoreCase);
            versionName = isAppDataMc ? "默认目录 (.minecraft)" : parentName;
        }

        if (!string.IsNullOrWhiteSpace(hintLauncher))
        {
            var lbl = hintLauncher == "官方启动器" ? $"{hintLauncher} · {versionName}" : $"{hintLauncher} · {versionName}";
            return (hintLauncher, versionName, lbl);
        }

        var parts = full.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
        string detected = "其他目录";

        foreach (var part in parts)
        {
            if (part.Contains("PrismLauncher", StringComparison.OrdinalIgnoreCase)) { detected = "PrismLauncher"; break; }
            if (part.Contains("MultiMC", StringComparison.OrdinalIgnoreCase)) { detected = "MultiMC"; break; }
            if (part.Contains("Modrinth", StringComparison.OrdinalIgnoreCase) || part.Contains("theseus", StringComparison.OrdinalIgnoreCase)) { detected = "Modrinth"; break; }
            if (part.Contains("curseforge", StringComparison.OrdinalIgnoreCase)) { detected = "CurseForge"; break; }
            if (part.Contains("BakaXL", StringComparison.OrdinalIgnoreCase)) { detected = "BakaXL"; break; }
            if (part.Contains("PCL", StringComparison.OrdinalIgnoreCase)) { detected = "PCL"; break; }
            if (part.Contains("HMCL", StringComparison.OrdinalIgnoreCase)) { detected = "HMCL"; break; }
        }

        if (detected == "其他目录")
        {
            // Check marker files/folders in parent launcher tree
            try
            {
                var probe = parentDir;
                for (var i = 0; i < 3 && !string.IsNullOrEmpty(probe); i++)
                {
                    if (Directory.Exists(Path.Combine(probe, "PCL")) || File.Exists(Path.Combine(probe, "PCL2.exe")) || File.Exists(Path.Combine(probe, "Plain Craft Launcher 2.exe")))
                    {
                        detected = "PCL";
                        break;
                    }
                    if (File.Exists(Path.Combine(probe, "hmcl.json")) || Directory.Exists(Path.Combine(probe, ".hmcl")))
                    {
                        detected = "HMCL";
                        break;
                    }
                    if (File.Exists(Path.Combine(probe, "instance.cfg")) || File.Exists(Path.Combine(probe, "mmc-pack.json")))
                    {
                        detected = File.Exists(Path.Combine(Path.GetDirectoryName(probe) ?? "", "..", "prismlauncher.cfg")) ? "PrismLauncher" : "MultiMC";
                        break;
                    }
                    probe = Path.GetDirectoryName(probe);
                }
            }
            catch { }
        }

        if (detected == "其他目录")
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrEmpty(appData) &&
                full.StartsWith(Path.Combine(appData, ".minecraft"), StringComparison.OrdinalIgnoreCase))
            {
                detected = "官方启动器";
            }
            else if (parentName.Equals("versions", StringComparison.OrdinalIgnoreCase))
            {
                // Generic version-isolated .minecraft\versions\<ver>
                var grandParent = Path.GetDirectoryName(parentDir);
                if (!string.IsNullOrEmpty(grandParent) &&
                    Directory.EnumerateFiles(grandParent, "*PCL*.exe").Any())
                {
                    detected = "PCL";
                }
                else if (!string.IsNullOrEmpty(grandParent) &&
                         Directory.EnumerateFiles(grandParent, "*HMCL*.exe").Any())
                {
                    detected = "HMCL";
                }
                else if (!string.IsNullOrEmpty(grandParent) &&
                         File.Exists(Path.Combine(grandParent, "launcher_profiles.json")))
                {
                    detected = "官方启动器";
                }
            }
        }

        var finalLabel = $"{detected} · {versionName}";
        return (detected, versionName, finalLabel);
    }

    public static DetectedRootInfo BuildRootInfo(string rootPath, string? hintLauncher = null, bool isNearby = false)
    {
        var full = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var (launcher, versionName, label) = ClassifyLauncherAndVersion(full, hintLauncher);
        var (worldCount, worldNames, lastPlayed) = QuickInspectRoot(full);
        return new DetectedRootInfo(
            full,
            label,
            worldCount,
            launcher,
            versionName,
            worldNames,
            lastPlayed,
            isNearby
        );
    }

    /// <summary>
    /// Detects whether the executable sits inside a game instance directory (at ANY depth upward)
    /// or inside a launcher/multi-version folder (bounded downward scan).
    /// </summary>
    public static NearbyDetectionResult DetectNearbyContext(string? baseDir = null, string? currentDir = null)
    {
        var startDirs = new List<string>();
        var exeDir = (!string.IsNullOrWhiteSpace(Environment.ProcessPath) && Environment.ProcessPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            ? Path.GetDirectoryName(Environment.ProcessPath)
            : null;
        var b = string.IsNullOrWhiteSpace(baseDir) ? (exeDir ?? AppContext.BaseDirectory) : baseDir;
        var c = string.IsNullOrWhiteSpace(currentDir) ? Directory.GetCurrentDirectory() : currentDir;
        if (!string.IsNullOrWhiteSpace(b) && Directory.Exists(b)) startDirs.Add(Path.GetFullPath(b));
        if (!string.IsNullOrWhiteSpace(c) && Directory.Exists(c) &&
            !string.Equals(Path.GetFullPath(c), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase))
        {
            startDirs.Add(Path.GetFullPath(c));
        }

        // Phase A: Walk UP to drive root with NO depth limit
        foreach (var start in startDirs)
        {
            var dir = new DirectoryInfo(start);
            for (var depth = 0; dir != null; depth++)
            {
                var norm = dir.FullName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (IsValidGameRoot(norm))
                {
                    var info = BuildRootInfo(norm, isNearby: true);
                    return new NearbyDetectionResult(norm, new List<DetectedRootInfo> { info });
                }

                if (depth == 0)
                {
                    foreach (var sub in new[] { "minecraft", ".minecraft" })
                    {
                        var child = Path.Combine(norm, sub);
                        if (IsValidGameRoot(child))
                        {
                            var cleanChild = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                            var info = BuildRootInfo(cleanChild, isNearby: true);
                            return new NearbyDetectionResult(cleanChild, new List<DetectedRootInfo> { info });
                        }
                    }
                }

                dir = dir.Parent;
            }
        }

        // Phase B: Exe is NOT inside a single version folder -> scan downward for launcher multi-version roots
        var found = new Dictionary<string, DetectedRootInfo>(StringComparer.OrdinalIgnoreCase);
        var sw = Stopwatch.StartNew();
        const int budgetMs = 650;

        foreach (var start in startDirs)
        {
            // Prevent accidentally scanning entire drive root if someone drops exe directly on C:\ or D:\
            var rootOfDrive = Path.GetPathRoot(start)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var cleanStart = start.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(cleanStart, rootOfDrive, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ScanDownwardForGameRoots(cleanStart, depth: 0, maxDepth: 4, sw, budgetMs, found);
        }

        var ordered = found.Values
            .OrderByDescending(r => r.WorldCount > 0)
            .ThenByDescending(r => r.LastPlayedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(r => r.WorldCount)
            .ThenBy(r => r.VersionName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ordered.Count == 1)
        {
            return new NearbyDetectionResult(ordered[0].Path, ordered);
        }

        return new NearbyDetectionResult(null, ordered);
    }

    private static void ScanDownwardForGameRoots(
        string dirPath,
        int depth,
        int maxDepth,
        Stopwatch sw,
        int budgetMs,
        Dictionary<string, DetectedRootInfo> found)
    {
        if (depth > maxDepth || sw.ElapsedMilliseconds >= budgetMs) return;

        if (IsValidGameRoot(dirPath))
        {
            var norm = Path.GetFullPath(dirPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!found.ContainsKey(norm))
            {
                found[norm] = BuildRootInfo(norm, isNearby: true);
            }
            // Don't recurse inside an already-identified game instance's subfolders
            // EXCEPT if it's an un-isolated root containing a versions\ folder!
            var versionsChild = Path.Combine(norm, "versions");
            if (depth < maxDepth && Directory.Exists(versionsChild))
            {
                ScanDownwardForGameRoots(versionsChild, depth + 1, maxDepth, sw, budgetMs, found);
            }
            return;
        }

        try
        {
            foreach (var sub in Directory.EnumerateDirectories(dirPath))
            {
                if (sw.ElapsedMilliseconds >= budgetMs) break;
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name) || SkipDownwardDirs.Contains(name)) continue;
                ScanDownwardForGameRoots(sub, depth + 1, maxDepth, sw, budgetMs, found);
            }
        }
        catch { }
    }

    public static List<DetectedRootInfo> DiscoverAllGameRoots(
        string? baseDir = null,
        string? currentDir = null,
        int timeBudgetMs = 1500,
        bool scanSystemPaths = true)
    {
        var sw = Stopwatch.StartNew();
        var map = new Dictionary<string, DetectedRootInfo>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string? candidatePath, string? hintLauncher = null, bool isNearby = false)
        {
            if (string.IsNullOrWhiteSpace(candidatePath)) return;
            try
            {
                var expanded = Environment.ExpandEnvironmentVariables(candidatePath.Trim().Trim('"'));
                if (!Path.IsPathRooted(expanded)) return;
                var full = Path.GetFullPath(expanded).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var requireFp = string.IsNullOrWhiteSpace(hintLauncher);
                if (!IsValidGameRoot(full, requireFp))
                {
                    foreach (var sub in new[] { "minecraft", ".minecraft" })
                    {
                        var nested = Path.Combine(full, sub);
                        if (IsValidGameRoot(nested, requireFp))
                        {
                            full = nested;
                            break;
                        }
                    }
                    if (!IsValidGameRoot(full, requireFp)) return;
                }

                if (map.TryGetValue(full, out var existing))
                {
                    if (isNearby && !existing.IsNearby)
                    {
                        map[full] = existing with { IsNearby = true };
                    }
                    return;
                }

                map[full] = BuildRootInfo(full, hintLauncher, isNearby);
            }
            catch { }
        }

        void TryAddVersionsUnder(string versionsDir, string? hintLauncher = null, bool isNearby = false)
        {
            try
            {
                if (!Directory.Exists(versionsDir)) return;
                foreach (var sub in Directory.EnumerateDirectories(versionsDir))
                {
                    TryAdd(sub, hintLauncher, isNearby);
                }
            }
            catch { }
        }

        // 1. Nearby exe context (upward + launcher downward)
        var nearby = DetectNearbyContext(baseDir, currentDir);
        foreach (var item in nearby.LauncherRoots)
        {
            map[item.Path] = item;
        }

        if (scanSystemPaths)
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            // 2. Real launcher configs (HMCL, Official, PCL, PrismLauncher, MultiMC, Modrinth, CurseForge, BakaXL)
            if (!string.IsNullOrEmpty(appData))
            {
                // Official Launcher
                var officialRoot = Path.Combine(appData, ".minecraft");
                TryAdd(officialRoot, "官方启动器");
                TryAddVersionsUnder(Path.Combine(officialRoot, "versions"), "官方启动器");
                foreach (var p in ParseOfficialLauncherProfiles(Path.Combine(officialRoot, "launcher_profiles.json")))
                {
                    TryAdd(p, "官方启动器");
                    TryAddVersionsUnder(Path.Combine(p, "versions"), "官方启动器");
                }

                // HMCL
                foreach (var p in ParseHmclConfigFile(Path.Combine(appData, ".hmcl", "hmcl.json")))
                {
                    TryAdd(p, "HMCL");
                    TryAddVersionsUnder(Path.Combine(p, "versions"), "HMCL");
                }

                // PrismLauncher
                var prismDir = Path.Combine(appData, "PrismLauncher");
                foreach (var instDir in GetMultiMcInstancesDirs(prismDir, "prismlauncher.cfg"))
                {
                    ScanInstanceContainer(instDir, "PrismLauncher", TryAdd);
                }

                // MultiMC
                var mmcDir = Path.Combine(appData, "MultiMC");
                foreach (var instDir in GetMultiMcInstancesDirs(mmcDir, "multimc.cfg"))
                {
                    ScanInstanceContainer(instDir, "MultiMC", TryAdd);
                }

                // Modrinth App
                foreach (var modrinthDir in new[]
                {
                    Path.Combine(appData, "ModrinthApp", "profiles"),
                    Path.Combine(appData, "com.modrinth.theseus", "profiles")
                })
                {
                    if (Directory.Exists(modrinthDir))
                    {
                        try
                        {
                            foreach (var prof in Directory.EnumerateDirectories(modrinthDir))
                            {
                                TryAdd(prof, "Modrinth");
                            }
                        }
                        catch { }
                    }
                }

                // BakaXL
                var bakaDir = Path.Combine(appData, "BakaXL");
                TryAdd(Path.Combine(bakaDir, ".minecraft"), "BakaXL");
                TryAddVersionsUnder(Path.Combine(bakaDir, ".minecraft", "versions"), "BakaXL");
            }

            // PCL / PCL2 via Windows Registry HKCU\Software\PCL
            foreach (var pclFolder in ReadPclRegistryLaunchFolders())
            {
                TryAdd(pclFolder, "PCL");
                TryAddVersionsUnder(Path.Combine(pclFolder, "versions"), "PCL");
                TryAdd(Path.Combine(pclFolder, ".minecraft"), "PCL");
                TryAddVersionsUnder(Path.Combine(pclFolder, ".minecraft", "versions"), "PCL");
            }

            // CurseForge
            if (!string.IsNullOrEmpty(userProfile))
            {
                TryAddVersionsUnder(Path.Combine(userProfile, "curseforge", "minecraft", "Instances"), "CurseForge");
            }
            if (!string.IsNullOrEmpty(localAppData))
            {
                var cfBase = Path.Combine(userProfile ?? "", "Documents", "curseforge", "minecraft", "Instances");
                TryAddVersionsUnder(cfBase, "CurseForge");
            }

            // 3. User folders (Desktop, Downloads, Documents) - shallow scan supports Chinese/arbitrary names
            var userFolders = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Path.Combine(userProfile ?? "", "Downloads"),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            foreach (var uf in userFolders)
            {
                if (sw.ElapsedMilliseconds >= timeBudgetMs) break;
                if (!string.IsNullOrWhiteSpace(uf) && Directory.Exists(uf))
                {
                    ShallowScanDirectory(uf, depth: 0, maxDepth: 3, sw, timeBudgetMs, TryAdd, TryAddVersionsUnder);
                }
            }

            // 4. Fixed drives shallow scan (depth <= 3, respects blacklist + time budget)
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (sw.ElapsedMilliseconds >= timeBudgetMs) break;
                    if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
                    var root = drive.RootDirectory.FullName;
                    ShallowScanDirectory(root, depth: 0, maxDepth: 3, sw, timeBudgetMs, TryAdd, TryAddVersionsUnder);
                }
            }
            catch { }
        }

        return map.Values
            .OrderByDescending(r => r.IsNearby)
            .ThenByDescending(r => r.WorldCount > 0)
            .ThenByDescending(r => r.LastPlayedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(r => r.WorldCount)
            .ThenBy(r => r.Launcher, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.VersionName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ShallowScanDirectory(
        string dirPath,
        int depth,
        int maxDepth,
        Stopwatch sw,
        int budgetMs,
        Action<string?, string?, bool> tryAdd,
        Action<string, string?, bool> tryAddVersions)
    {
        if (depth > maxDepth || sw.ElapsedMilliseconds >= budgetMs) return;

        var mcChild = Path.Combine(dirPath, ".minecraft");
        if (Directory.Exists(mcChild))
        {
            tryAdd(mcChild, null, false);
            tryAddVersions(Path.Combine(mcChild, "versions"), null, false);
        }

        var verChild = Path.Combine(dirPath, "versions");
        if (Directory.Exists(verChild) &&
            (Path.GetFileName(dirPath).Equals(".minecraft", StringComparison.OrdinalIgnoreCase) ||
             HasMinecraftFingerprint(dirPath) ||
             Directory.Exists(Path.Combine(dirPath, "PCL")) ||
             File.Exists(Path.Combine(dirPath, "launcher_profiles.json")) ||
             File.Exists(Path.Combine(dirPath, "hmcl.json"))))
        {
            tryAddVersions(verChild, null, false);
        }

        var savesChild = Path.Combine(dirPath, "saves");
        if (depth > 0 && Directory.Exists(savesChild))
        {
            tryAdd(dirPath, null, false);
        }

        if (depth == maxDepth) return;

        try
        {
            foreach (var sub in Directory.EnumerateDirectories(dirPath))
            {
                if (sw.ElapsedMilliseconds >= budgetMs) break;
                var name = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(name)) continue;
                if (SystemBlacklistDirs.Contains(name)) continue;
                if (name.StartsWith('$')) continue;
                if (name.StartsWith('.') && !name.Equals(".minecraft", StringComparison.OrdinalIgnoreCase) && !name.Equals(".hmcl", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                ShallowScanDirectory(sub, depth + 1, maxDepth, sw, budgetMs, tryAdd, tryAddVersions);
            }
        }
        catch { }
    }

    private static void ScanInstanceContainer(string instancesDir, string launcherName, Action<string?, string?, bool> tryAdd)
    {
        if (!Directory.Exists(instancesDir)) return;
        try
        {
            foreach (var inst in Directory.EnumerateDirectories(instancesDir))
            {
                tryAdd(Path.Combine(inst, "minecraft"), launcherName, false);
                tryAdd(Path.Combine(inst, ".minecraft"), launcherName, false);
            }
        }
        catch { }
    }

    private static IEnumerable<string> GetMultiMcInstancesDirs(string baseLauncherDir, string cfgFileName)
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var defaultInst = Path.Combine(baseLauncherDir, "instances");
        if (Directory.Exists(defaultInst)) results.Add(defaultInst);

        var cfgPath = Path.Combine(baseLauncherDir, cfgFileName);
        if (File.Exists(cfgPath))
        {
            try
            {
                foreach (var line in File.ReadLines(cfgPath))
                {
                    if (line.StartsWith("InstanceDir=", StringComparison.OrdinalIgnoreCase))
                    {
                        var val = line["InstanceDir=".Length..].Trim().Trim('"');
                        if (!string.IsNullOrEmpty(val))
                        {
                            var resolved = Path.IsPathRooted(val) ? val : Path.Combine(baseLauncherDir, val);
                            if (Directory.Exists(resolved)) results.Add(resolved);
                        }
                    }
                }
            }
            catch { }
        }
        return results;
    }

    public static List<string> ParseHmclConfigFile(string jsonPath)
    {
        var results = new List<string>();
        try
        {
            if (!File.Exists(jsonPath)) return results;
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            if (doc.RootElement.TryGetProperty("configurations", out var configs) &&
                configs.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in configs.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object &&
                        prop.Value.TryGetProperty("gameDir", out var gd) &&
                        gd.ValueKind == JsonValueKind.String)
                    {
                        var val = gd.GetString();
                        if (!string.IsNullOrWhiteSpace(val)) results.Add(val);
                    }
                }
            }
        }
        catch { }
        return results;
    }

    public static List<string> ParseOfficialLauncherProfiles(string jsonPath)
    {
        var results = new List<string>();
        try
        {
            if (!File.Exists(jsonPath)) return results;
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            if (doc.RootElement.TryGetProperty("profiles", out var profiles) &&
                profiles.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in profiles.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object &&
                        prop.Value.TryGetProperty("gameDir", out var gd) &&
                        gd.ValueKind == JsonValueKind.String)
                    {
                        var val = gd.GetString();
                        if (!string.IsNullOrWhiteSpace(val)) results.Add(val);
                    }
                }
            }
        }
        catch { }
        return results;
    }

    private static List<string> ReadPclRegistryLaunchFolders()
    {
        var results = new List<string>();
        if (!OperatingSystem.IsWindows()) return results;
        try
        {
            foreach (var valueName in new[] { "LaunchFolders", "LaunchFolderSelect" })
            {
                var raw = ReadHkcuString(@"Software\PCL", valueName);
                if (string.IsNullOrWhiteSpace(raw)) continue;
                foreach (var seg in raw.Split(new[] { '|', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var clean = seg.Trim().Trim('"');
                    var gt = clean.IndexOf('>');
                    if (gt >= 0) clean = clean[(gt + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(clean) && Path.IsPathRooted(clean))
                    {
                        results.Add(clean);
                    }
                }
            }
        }
        catch { }
        return results;
    }

    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));
    private const int KEY_READ = 0x20019;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegOpenKeyExW(IntPtr hKey, string lpSubKey, uint ulOptions, int samDesired, out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RegQueryValueExW(IntPtr hKey, string lpValueName, IntPtr lpReserved, out uint lpType, byte[]? lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int RegCloseKey(IntPtr hKey);

    private static string? ReadHkcuString(string subKey, string valueName)
    {
        if (RegOpenKeyExW(HKEY_CURRENT_USER, subKey, 0, KEY_READ, out var hKey) != 0)
            return null;
        try
        {
            uint size = 0;
            uint type = 0;
            if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out type, null, ref size) != 0 || size == 0)
                return null;
            var buf = new byte[size];
            if (RegQueryValueExW(hKey, valueName, IntPtr.Zero, out type, buf, ref size) != 0)
                return null;
            if (type != 1 && type != 2) return null; // REG_SZ or REG_EXPAND_SZ
            return System.Text.Encoding.Unicode.GetString(buf, 0, (int)size).TrimEnd('\0');
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }
}
