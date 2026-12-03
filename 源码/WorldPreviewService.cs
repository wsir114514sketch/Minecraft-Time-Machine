using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace GtnhBackupManager;

public sealed record InventoryItemPreview(
    string SlotGroup, // "equipment" | "hotbar" | "inventory" | "offhand"
    string SlotLabel,
    int SlotIndex,
    string ItemId,
    int Count,
    int? Damage,
    string? CustomName,
    List<string> Enchantments
);

public sealed record PlayerPreviewInfo(
    string SourceLabel,
    string? PlayerName,
    string? Uuid,
    double? X,
    double? Y,
    double? Z,
    double? Health,
    int? FoodLevel,
    int? XpLevel,
    string? GameModeLabel,
    string? DimensionLabel,
    string? RawDimension,
    List<InventoryItemPreview> Equipment,
    List<InventoryItemPreview> Inventory,
    List<string> Warnings
);

public sealed record WorldPreviewResponse(
    bool Ok,
    string WorldName,
    string? LevelName,
    string? Seed,
    string? McVersion,
    int? DataVersion,
    string? VersionHint,
    string? GameModeLabel,
    bool? Hardcore,
    int? InGameDays,
    long? TimeTicks,
    long? DayTimeTicks,
    string? DayClockLabel,
    DateTimeOffset? LastPlayedAt,
    string? DifficultyLabel,
    string? WeatherLabel,
    int? SpawnX,
    int? SpawnY,
    int? SpawnZ,
    List<PlayerPreviewInfo> Players,
    List<string> UnavailableFields,
    List<string> Warnings
);

/// <summary>
/// Multi-version (MC Java 1.2.2 – 1.21+) read-only archive content preview service.
/// Supports Live World, ZIP (all 3 layouts), Folder, and CAS incremental snapshots
/// without extracting region chunks or mutating any files.
/// </summary>
public sealed class WorldPreviewService
{
    private readonly string _gtnhRoot;
    private readonly BackupScanner _scanner;

    public WorldPreviewService(string gtnhRoot, BackupScanner scanner)
    {
        _gtnhRoot = Path.GetFullPath(gtnhRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        _scanner = scanner;
    }

    public WorldPreviewResponse PreviewLiveWorld(string worldName)
    {
        var worldDir = Path.Combine(_gtnhRoot, "saves", worldName);
        if (!Directory.Exists(worldDir))
        {
            return EmptyError(worldName, $"未找到存档目录 saves/{worldName}");
        }

        return PreviewFromFolderWorldDir(worldName, worldDir);
    }

    public WorldPreviewResponse PreviewBackup(BackupEntryInfo backup)
    {
        try
        {
            if (backup.Format == "incremental" && !string.IsNullOrWhiteSpace(backup.SnapshotId))
            {
                return PreviewFromCasSnapshot(backup.WorldName, backup.SnapshotId);
            }
            if (backup.Format == "zip")
            {
                return PreviewFromZip(backup);
            }
            if (backup.Format == "folder")
            {
                var worldDir = backup.Layout switch
                {
                    "full" => Path.Combine(backup.FullPath, "saves", backup.WorldName),
                    "world_only_nested" => Path.Combine(backup.FullPath, backup.WorldName),
                    _ => backup.FullPath
                };
                return PreviewFromFolderWorldDir(backup.WorldName, worldDir);
            }
            return EmptyError(backup.WorldName, $"不支持的备份格式：{backup.Format}");
        }
        catch (Exception ex)
        {
            return EmptyError(backup.WorldName, $"预览解析异常：{ex.Message}");
        }
    }

    private WorldPreviewResponse PreviewFromFolderWorldDir(string worldName, string worldDir)
    {
        var levelPath = Path.Combine(worldDir, "level.dat");
        if (!File.Exists(levelPath))
        {
            return EmptyError(worldName, "缺少 level.dat");
        }

        var levelRoot = NbtTreeReader.TryReadFromFile(levelPath, out var levelErr);
        var extraPlayers = new List<(string SourceLabel, string? NameHint, string? UuidHint, NbtCompound? Compound, string? Error)>();

        var playerdataDir = Path.Combine(worldDir, "playerdata");
        if (Directory.Exists(playerdataDir))
        {
            foreach (var file in Directory.EnumerateFiles(playerdataDir, "*.dat").Take(16))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                var c = NbtTreeReader.TryReadFromFile(file, out var err);
                extraPlayers.Add(($"playerdata/{Path.GetFileName(file)}", null, stem, c, err));
            }
        }

        // MC 1.2.2 – 1.7.5 legacy pre-UUID player files: players/<PlayerName>.dat
        var legacyPlayersDir = Path.Combine(worldDir, "players");
        if (Directory.Exists(legacyPlayersDir))
        {
            foreach (var file in Directory.EnumerateFiles(legacyPlayersDir, "*.dat").Take(16))
            {
                var playerName = Path.GetFileNameWithoutExtension(file);
                var c = NbtTreeReader.TryReadFromFile(file, out var err);
                extraPlayers.Add(($"players/{Path.GetFileName(file)}", playerName, null, c, err));
            }
        }

        return BuildPreview(worldName, levelRoot, levelErr, extraPlayers);
    }

    private WorldPreviewResponse PreviewFromZip(BackupEntryInfo backup)
    {
        if (!File.Exists(backup.FullPath))
        {
            return EmptyError(backup.WorldName, "ZIP 备份文件不存在");
        }

        string worldPrefix = backup.Layout switch
        {
            "full" => $"saves/{backup.WorldName}/",
            "world_only_nested" => $"{backup.WorldName}/",
            _ => string.Empty
        };

        using var fs = new FileStream(backup.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        NbtCompound? levelRoot = null;
        string? levelErr = "ZIP 中未找到 level.dat";
        var extraPlayers = new List<(string SourceLabel, string? NameHint, string? UuidHint, NbtCompound? Compound, string? Error)>();

        foreach (var entry in zip.Entries)
        {
            var norm = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrEmpty(norm) || norm.EndsWith('/')) continue;
            if (!string.IsNullOrEmpty(worldPrefix) && !norm.StartsWith(worldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relInWorld = string.IsNullOrEmpty(worldPrefix) ? norm : norm[worldPrefix.Length..];
            if (relInWorld.Equals("level.dat", StringComparison.OrdinalIgnoreCase))
            {
                using var es = entry.Open();
                levelRoot = NbtTreeReader.TryReadFromStream(es, out levelErr);
            }
            else if (relInWorld.StartsWith("playerdata/", StringComparison.OrdinalIgnoreCase) &&
                     relInWorld.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) &&
                     extraPlayers.Count < 16)
            {
                var fileName = Path.GetFileName(relInWorld);
                var stem = Path.GetFileNameWithoutExtension(fileName);
                using var es = entry.Open();
                var c = NbtTreeReader.TryReadFromStream(es, out var err);
                extraPlayers.Add(($"playerdata/{fileName}", null, stem, c, err));
            }
            else if (relInWorld.StartsWith("players/", StringComparison.OrdinalIgnoreCase) &&
                     relInWorld.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) &&
                     extraPlayers.Count < 16)
            {
                var fileName = Path.GetFileName(relInWorld);
                var playerName = Path.GetFileNameWithoutExtension(fileName);
                using var es = entry.Open();
                var c = NbtTreeReader.TryReadFromStream(es, out var err);
                extraPlayers.Add(($"players/{fileName}", playerName, null, c, err));
            }
        }

        return BuildPreview(backup.WorldName, levelRoot, levelErr, extraPlayers);
    }

    private WorldPreviewResponse PreviewFromCasSnapshot(string worldName, string snapshotId)
    {
        var manifest = _scanner.CasStore.LoadManifest(snapshotId);
        if (manifest == null)
        {
            return EmptyError(worldName, $"未找到增量快照清单：{snapshotId}");
        }

        var worldPrefix = $"saves/{worldName}/";
        NbtCompound? levelRoot = null;
        string? levelErr = "增量快照中未找到 level.dat";
        var extraPlayers = new List<(string SourceLabel, string? NameHint, string? UuidHint, NbtCompound? Compound, string? Error)>();

        foreach (var f in manifest.Files)
        {
            var norm = f.Path.Replace('\\', '/').TrimStart('/');
            if (!norm.StartsWith(worldPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var relInWorld = norm[worldPrefix.Length..];

            if (relInWorld.Equals("level.dat", StringComparison.OrdinalIgnoreCase))
            {
                using var s = _scanner.CasStore.OpenEntryStream(snapshotId, norm);
                if (s != null) levelRoot = NbtTreeReader.TryReadFromStream(s, out levelErr);
                else levelErr = "缺少 level.dat 对应的 CAS 数据块";
            }
            else if (relInWorld.StartsWith("playerdata/", StringComparison.OrdinalIgnoreCase) &&
                     relInWorld.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) &&
                     extraPlayers.Count < 16)
            {
                var fileName = Path.GetFileName(relInWorld);
                var stem = Path.GetFileNameWithoutExtension(fileName);
                using var s = _scanner.CasStore.OpenEntryStream(snapshotId, norm);
                if (s != null)
                {
                    var c = NbtTreeReader.TryReadFromStream(s, out var err);
                    extraPlayers.Add(($"playerdata/{fileName}", null, stem, c, err));
                }
            }
            else if (relInWorld.StartsWith("players/", StringComparison.OrdinalIgnoreCase) &&
                     relInWorld.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) &&
                     extraPlayers.Count < 16)
            {
                var fileName = Path.GetFileName(relInWorld);
                var playerName = Path.GetFileNameWithoutExtension(fileName);
                using var s = _scanner.CasStore.OpenEntryStream(snapshotId, norm);
                if (s != null)
                {
                    var c = NbtTreeReader.TryReadFromStream(s, out var err);
                    extraPlayers.Add(($"players/{fileName}", playerName, null, c, err));
                }
            }
        }

        return BuildPreview(worldName, levelRoot, levelErr, extraPlayers);
    }

    private WorldPreviewResponse BuildPreview(
        string worldName,
        NbtCompound? levelRoot,
        string? levelErr,
        List<(string SourceLabel, string? NameHint, string? UuidHint, NbtCompound? Compound, string? Error)> extraPlayers)
    {
        var warnings = new List<string>();
        var unavailable = new List<string>();

        if (levelRoot == null)
        {
            warnings.Add($"无法解析 level.dat：{levelErr ?? "格式未知或文件损坏"}");
            return new WorldPreviewResponse(false, worldName, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, new List<PlayerPreviewInfo>(), new List<string> { "level.dat" }, warnings);
        }

        var data = levelRoot.GetCompound("Data");
        if (data == null)
        {
            warnings.Add("level.dat 中缺少 Data 复合标签");
            return new WorldPreviewResponse(false, worldName, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, new List<PlayerPreviewInfo>(), new List<string> { "Data" }, warnings);
        }

        // Optional 1.7.x FML numeric item ID -> registry name table in level.dat -> FML -> ItemData
        var fmlItemMap = ExtractFmlItemIdMap(levelRoot);
        var uuidNameMap = LoadUsernameCaches();

        var levelName = data.GetString("LevelName");
        var timeTicks = data.GetLong("Time");
        var dayTimeRaw = data.GetLong("DayTime");
        var effectiveDayTime = dayTimeRaw ?? timeTicks;
        var inGameDays = timeTicks is >= 0 ? (int)(timeTicks.Value / 24000L) : (int?)null;
        var dayClock = FormatMinecraftDayClock(effectiveDayTime);

        var lastPlayedMs = data.GetLong("LastPlayed");
        DateTimeOffset? lastPlayedAt = lastPlayedMs is > 0 and < 4102444800000L
            ? DateTimeOffset.FromUnixTimeMilliseconds(lastPlayedMs.Value).ToLocalTime()
            : null;

        var gameType = data.GetInt("GameType");
        var hardcore = data.GetInt("hardcore") is > 0;
        var gameModeLabel = FormatGameMode(gameType, hardcore);

        // Seed: 1.16+ WorldGenSettings.seed -> fallback 1.2.2–1.15.2 RandomSeed
        long? seedVal = data.GetCompound("WorldGenSettings")?.GetLong("seed") ?? data.GetLong("RandomSeed");
        string? seedStr = seedVal?.ToString();
        if (seedStr == null) unavailable.Add("世界种子（未在 level.dat 中找到 seed / RandomSeed）");

        // Version: 1.9+ Version.Name + DataVersion; 1.2.2–1.8.9 infer from Data.version + DayTime presence
        var versionComp = data.GetCompound("Version");
        var mcVersion = versionComp?.GetString("Name");
        var dataVersion = versionComp?.GetInt("Id") ?? data.GetInt("DataVersion");
        string? versionHint = null;
        if (string.IsNullOrWhiteSpace(mcVersion))
        {
            var nbtVer = data.GetInt("version");
            versionHint = nbtVer switch
            {
                19133 when dayTimeRaw == null => "1.2.1 – 1.4.7（Anvil 格式，无精确版本标签）",
                19133 => "1.5 – 1.8.9（Anvil 格式，无精确版本标签）",
                19132 => "1.1 及更早（McRegion 格式）",
                _ => "旧版本（level.dat 未包含 Version 字段）"
            };
            unavailable.Add("精确 MC 版本号（1.8.9 及更早版本 level.dat 无 Version.Name 字段）");
        }

        var difficultyLabel = data.GetInt("Difficulty") switch
        {
            0 => "和平",
            1 => "简单",
            2 => "普通",
            3 => "困难",
            _ => null
        };

        var raining = data.GetInt("raining") is > 0;
        var thundering = data.GetInt("thundering") is > 0;
        var weatherLabel = thundering ? "雷暴" : (raining ? "雨/雪" : "晴朗");

        var spawnX = data.GetInt("SpawnX");
        var spawnY = data.GetInt("SpawnY");
        var spawnZ = data.GetInt("SpawnZ");

        // Players: 1) level.dat -> Data.Player (Singleplayer primary)
        var players = new List<PlayerPreviewInfo>();
        var spPlayer = data.GetCompound("Player");
        if (spPlayer != null)
        {
            string? singlePlayerName = null;
            string? singlePlayerUuid = null;
            // If there is exactly 1 playerdata/players entry, borrow its username/UUID hint for display clarity
            if (extraPlayers.Count == 1)
            {
                singlePlayerName = extraPlayers[0].NameHint;
                singlePlayerUuid = extraPlayers[0].UuidHint;
                if (singlePlayerName == null && singlePlayerUuid != null && uuidNameMap.TryGetValue(singlePlayerUuid, out var mapped))
                {
                    singlePlayerName = mapped;
                }
            }
            players.Add(ParsePlayerCompound("单人玩家 (level.dat)", singlePlayerName ?? "单人玩家", singlePlayerUuid, spPlayer, gameType, hardcore, fmlItemMap));
        }

        // 2) Additional playerdata/<uuid>.dat or players/<name>.dat
        foreach (var (srcLabel, nameHint, uuidHint, comp, err) in extraPlayers)
        {
            if (comp == null)
            {
                warnings.Add($"无法解析 {srcLabel}：{err ?? "格式损坏"}");
                continue;
            }
            var resolvedName = nameHint;
            if (resolvedName == null && uuidHint != null && uuidNameMap.TryGetValue(uuidHint, out var mapped))
            {
                resolvedName = mapped;
            }
            players.Add(ParsePlayerCompound(srcLabel, resolvedName, uuidHint, comp, gameType, hardcore, fmlItemMap));
        }

        if (players.Count == 0)
        {
            unavailable.Add("玩家数据（level.dat 中未找到 Player 且无 playerdata/players 文件）");
        }

        return new WorldPreviewResponse(
            Ok: true,
            WorldName: worldName,
            LevelName: levelName,
            Seed: seedStr,
            McVersion: mcVersion,
            DataVersion: dataVersion,
            VersionHint: versionHint,
            GameModeLabel: gameModeLabel,
            Hardcore: hardcore,
            InGameDays: inGameDays,
            TimeTicks: timeTicks,
            DayTimeTicks: effectiveDayTime,
            DayClockLabel: dayClock,
            LastPlayedAt: lastPlayedAt,
            DifficultyLabel: difficultyLabel,
            WeatherLabel: weatherLabel,
            SpawnX: spawnX,
            SpawnY: spawnY,
            SpawnZ: spawnZ,
            Players: players,
            UnavailableFields: unavailable,
            Warnings: warnings
        );
    }

    private static PlayerPreviewInfo ParsePlayerCompound(
        string sourceLabel,
        string? nameHint,
        string? uuidHint,
        NbtCompound player,
        int? worldGameType,
        bool worldHardcore,
        Dictionary<int, string> fmlItemMap)
    {
        var pWarnings = new List<string>();

        // Coordinates
        double? x = null, y = null, z = null;
        var posList = player.GetList("Pos");
        if (posList != null && posList.Items.Count >= 3)
        {
            x = ExtractNumber(posList.Items[0]);
            y = ExtractNumber(posList.Items[1]);
            z = ExtractNumber(posList.Items[2]);
            if (x.HasValue) x = Math.Round(x.Value, 1);
            if (y.HasValue) y = Math.Round(y.Value, 1);
            if (z.HasValue) z = Math.Round(z.Value, 1);
        }
        else
        {
            pWarnings.Add("未解析到玩家坐标 (Pos)");
        }

        // Health: 1.6-1.8 HealF (float), 1.9+ Health (float), 1.2.2-1.5.2 Health (short)
        double? health = player.GetFloat("HealF") ?? player.GetFloat("Health");
        if (health.HasValue) health = Math.Round(health.Value, 1);
        else pWarnings.Add("未解析到生命值 (Health/HealF)");

        var foodLevel = player.GetInt("foodLevel");
        var xpLevel = player.GetInt("XpLevel");
        var playerGameType = player.GetInt("playerGameType") ?? worldGameType;
        var gameModeLabel = FormatGameMode(playerGameType, worldHardcore);

        // Dimension: 1.16+ string ("minecraft:overworld"), 1.2.2–1.15.2 int (-1, 0, 1, or modded int ID)
        string? rawDim = null;
        string? dimLabel = null;
        var dimTag = player.Get("Dimension");
        if (dimTag is NbtString ds)
        {
            rawDim = ds.Value;
            dimLabel = FormatDimensionString(ds.Value);
        }
        else if (dimTag is NbtInt or NbtShort or NbtByte or NbtLong)
        {
            var dimId = player.GetInt("Dimension");
            rawDim = dimId?.ToString();
            dimLabel = FormatDimensionInt(dimId);
        }
        else
        {
            pWarnings.Add("未解析到维度字段 (Dimension)");
        }

        // Inventory & Equipment across 1.2.2 – 1.21.5+
        var equipment = new List<InventoryItemPreview>();
        var inventory = new List<InventoryItemPreview>();

        // 1.21.5+ equipment compound { head, chest, legs, feet, offhand, body }
        var equipComp = player.GetCompound("equipment");
        if (equipComp != null)
        {
            var equipSlots = new (string Key, string Label, int Order)[]
            {
                ("head", "头盔", 103),
                ("chest", "胸甲", 102),
                ("legs", "护腿", 101),
                ("feet", "靴子", 100),
                ("offhand", "副手", -106),
                ("body", "护甲/身体", 104)
            };
            foreach (var (key, label, order) in equipSlots)
            {
                var itemComp = equipComp.GetCompound(key);
                if (itemComp == null) continue;
                var parsed = ParseItemStack(itemComp, order, "equipment", label, fmlItemMap);
                if (parsed != null) equipment.Add(parsed);
            }
        }

        var invList = player.GetList("Inventory");
        if (invList != null)
        {
            foreach (var tag in invList.Items)
            {
                if (tag is not NbtCompound itemComp) continue;
                var slot = itemComp.GetInt("Slot") ?? 0;

                // Some versions store negative byte -106 as signed byte (-106) or unsigned (150)
                if (slot == -106 || slot == 150)
                {
                    var item = ParseItemStack(itemComp, -106, "offhand", "副手", fmlItemMap);
                    if (item != null) equipment.Add(item);
                }
                else if (slot is >= 100 and <= 103)
                {
                    var label = slot switch
                    {
                        103 => "头盔",
                        102 => "胸甲",
                        101 => "护腿",
                        _ => "靴子"
                    };
                    var item = ParseItemStack(itemComp, slot, "equipment", label, fmlItemMap);
                    if (item != null) equipment.Add(item);
                }
                else if (slot is >= 0 and <= 8)
                {
                    var item = ParseItemStack(itemComp, slot, "hotbar", $"快捷栏 {slot + 1}", fmlItemMap);
                    if (item != null) inventory.Add(item);
                }
                else
                {
                    var item = ParseItemStack(itemComp, slot, "inventory", $"背包格 {slot}", fmlItemMap);
                    if (item != null) inventory.Add(item);
                }
            }
        }

        equipment = equipment.OrderByDescending(e => e.SlotIndex).ToList();
        inventory = inventory.OrderBy(i => i.SlotIndex).ToList();

        if (string.IsNullOrWhiteSpace(nameHint) && !string.IsNullOrWhiteSpace(uuidHint))
        {
            pWarnings.Add("未在本地缓存中找到该 UUID 对应的玩家名称，仅显示 UUID");
        }

        return new PlayerPreviewInfo(
            SourceLabel: sourceLabel,
            PlayerName: nameHint,
            Uuid: uuidHint,
            X: x,
            Y: y,
            Z: z,
            Health: health,
            FoodLevel: foodLevel,
            XpLevel: xpLevel,
            GameModeLabel: gameModeLabel,
            DimensionLabel: dimLabel,
            RawDimension: rawDim,
            Equipment: equipment,
            Inventory: inventory,
            Warnings: pWarnings
        );
    }

    private static InventoryItemPreview? ParseItemStack(
        NbtCompound itemComp,
        int slotIndex,
        string slotGroup,
        string slotLabel,
        Dictionary<int, string> fmlItemMap)
    {
        var idTag = itemComp.Get("id");
        string? itemId = null;
        if (idTag is NbtString s)
        {
            itemId = s.Value;
        }
        else if (idTag is NbtShort or NbtInt or NbtByte)
        {
            var numId = itemComp.GetInt("id");
            if (numId.HasValue)
            {
                if (fmlItemMap.TryGetValue(numId.Value, out var fmlName))
                {
                    itemId = fmlName;
                }
                else if (LegacyVanillaItemIds.TryGetValue(numId.Value, out var vanillaName))
                {
                    itemId = vanillaName;
                }
                else
                {
                    itemId = $"#{numId.Value}";
                }
            }
        }

        if (string.IsNullOrWhiteSpace(itemId)) return null;

        // 1.20.5+ lowercase int "count", <=1.20.4 byte "Count"
        var count = itemComp.GetInt("count") ?? itemComp.GetInt("Count") ?? 1;
        if (count < 0) count = count & 0xFF; // Unsigned byte safety for old stacks > 127

        // Damage: 1.20.5+ components["minecraft:damage"] -> 1.13-1.20.4 tag.Damage -> <=1.12 Damage
        var components = itemComp.GetCompound("components");
        var tagComp = itemComp.GetCompound("tag");
        int? damage = components?.GetInt("minecraft:damage")
                      ?? tagComp?.GetInt("Damage")
                      ?? itemComp.GetInt("Damage");
        if (damage == 0) damage = null;

        // Custom name
        var customName = components?.GetString("minecraft:custom_name")
                         ?? tagComp?.GetCompound("display")?.GetString("Name");

        // Enchantments
        var enchants = new List<string>();
        var compEnch = components?.GetCompound("minecraft:enchantments");
        if (compEnch != null)
        {
            var levels = compEnch.GetCompound("levels") ?? compEnch;
            foreach (var kv in levels.Entries)
            {
                if (kv.Value is NbtInt or NbtShort or NbtByte)
                {
                    var lvl = levels.GetInt(kv.Key);
                    enchants.Add($"{kv.Key} Lv.{lvl}");
                }
            }
        }
        else
        {
            var enchList = tagComp?.GetList("Enchantments") ?? tagComp?.GetList("ench");
            if (enchList != null)
            {
                foreach (var et in enchList.Items)
                {
                    if (et is not NbtCompound ec) continue;
                    var eid = ec.GetString("id") ?? (ec.GetInt("id") is int n ? $"ench#{n}" : null);
                    var elvl = ec.GetInt("lvl") ?? 1;
                    if (!string.IsNullOrEmpty(eid)) enchants.Add($"{eid} Lv.{elvl}");
                }
            }
        }

        return new InventoryItemPreview(slotGroup, slotLabel, slotIndex, itemId, count, damage, customName, enchants);
    }

    private static Dictionary<int, string> ExtractFmlItemIdMap(NbtCompound levelRoot)
    {
        var map = new Dictionary<int, string>();
        try
        {
            var fml = levelRoot.GetCompound("FML");
            var itemData = fml?.GetList("ItemData");
            if (itemData == null) return map;
            foreach (var entry in itemData.Items)
            {
                if (entry is not NbtCompound c) continue;
                var k = c.GetString("K");
                var v = c.GetInt("V");
                if (!string.IsNullOrWhiteSpace(k) && v.HasValue)
                {
                    // FML 1.7.10 prefixes item keys with control byte 0x01 or 0x02
                    var cleanKey = k.TrimStart('\u0001', '\u0002', ' ');
                    map[v.Value] = cleanKey;
                }
            }
        }
        catch { }
        return map;
    }

    private Dictionary<string, string> LoadUsernameCaches()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // 1) Vanilla usercache.json: [{ "name": "Steve", "uuid": "..." }]
        var userCachePath = Path.Combine(_gtnhRoot, "usercache.json");
        if (File.Exists(userCachePath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(userCachePath, Encoding.UTF8));
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.TryGetProperty("uuid", out var u) && el.TryGetProperty("name", out var n))
                        {
                            var uuid = u.GetString();
                            var name = n.GetString();
                            if (!string.IsNullOrWhiteSpace(uuid) && !string.IsNullOrWhiteSpace(name))
                            {
                                map[uuid] = name;
                            }
                        }
                    }
                }
            }
            catch { }
        }

        // 2) Forge usernamecache.json: { "<uuid>": "Steve" }
        var forgeCachePath = Path.Combine(_gtnhRoot, "usernamecache.json");
        if (File.Exists(forgeCachePath))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(forgeCachePath, Encoding.UTF8));
                if (parsed != null)
                {
                    foreach (var kv in parsed)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
                        {
                            map[kv.Key] = kv.Value;
                        }
                    }
                }
            }
            catch { }
        }

        return map;
    }

    private static double? ExtractNumber(NbtTag tag) => tag switch
    {
        NbtDouble d => d.Value,
        NbtFloat f => f.Value,
        NbtInt i => i.Value,
        NbtLong l => l.Value,
        NbtShort s => s.Value,
        NbtByte b => b.Value,
        _ => null
    };

    private static string? FormatGameMode(int? gameType, bool hardcore)
    {
        var baseMode = gameType switch
        {
            0 => "生存",
            1 => "创造",
            2 => "冒险",
            3 => "旁观",
            _ => null
        };
        if (baseMode == null) return null;
        return hardcore ? $"{baseMode}（极限）" : baseMode;
    }

    private static string? FormatMinecraftDayClock(long? dayTimeTicks)
    {
        if (!dayTimeTicks.HasValue || dayTimeTicks.Value < 0) return null;
        var tickOfDay = dayTimeTicks.Value % 24000L;
        // 0 tick = 06:00, 6000 = 12:00, 12000 = 18:00, 18000 = 00:00
        var totalMinutes = (int)(((tickOfDay + 6000L) % 24000L) * 1440L / 24000L);
        var hh = totalMinutes / 60;
        var mm = totalMinutes % 60;
        var phase = tickOfDay switch
        {
            < 1000 => "黎明",
            < 12000 => "白天",
            < 13000 => "黄昏",
            < 23000 => "夜晚",
            _ => "拂晓"
        };
        return $"{hh:D2}:{mm:D2}（{phase}）";
    }

    private static string FormatDimensionInt(int? dim) => dim switch
    {
        0 => "主世界 (0)",
        -1 => "下界 (-1)",
        1 => "末地 (1)",
        int other => $"维度 ({other})",
        _ => "未知"
    };

    private static string FormatDimensionString(string dim) => dim.ToLowerInvariant() switch
    {
        "minecraft:overworld" => "主世界 (overworld)",
        "minecraft:the_nether" => "下界 (the_nether)",
        "minecraft:the_end" => "末地 (the_end)",
        _ => dim
    };

    private static WorldPreviewResponse EmptyError(string worldName, string message) =>
        new(false, worldName, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null, null,
            new List<PlayerPreviewInfo>(), new List<string> { "全部字段" }, new List<string> { message });

    // Compact vanilla numeric ID fallback for MC 1.2.2 – 1.7.10 when FML ItemData is absent
    private static readonly Dictionary<int, string> LegacyVanillaItemIds = new()
    {
        [1] = "minecraft:stone", [2] = "minecraft:grass", [3] = "minecraft:dirt", [4] = "minecraft:cobblestone",
        [5] = "minecraft:planks", [12] = "minecraft:sand", [13] = "minecraft:gravel", [14] = "minecraft:gold_ore",
        [15] = "minecraft:iron_ore", [16] = "minecraft:coal_ore", [17] = "minecraft:log", [20] = "minecraft:glass",
        [49] = "minecraft:obsidian", [50] = "minecraft:torch", [54] = "minecraft:chest", [56] = "minecraft:diamond_ore",
        [58] = "minecraft:crafting_table", [61] = "minecraft:furnace", [65] = "minecraft:ladder",
        [256] = "minecraft:iron_shovel", [257] = "minecraft:iron_pickaxe", [258] = "minecraft:iron_axe",
        [259] = "minecraft:flint_and_steel", [260] = "minecraft:apple", [261] = "minecraft:bow",
        [262] = "minecraft:arrow", [263] = "minecraft:coal", [264] = "minecraft:diamond",
        [265] = "minecraft:iron_ingot", [266] = "minecraft:gold_ingot", [267] = "minecraft:iron_sword",
        [268] = "minecraft:wooden_sword", [270] = "minecraft:wooden_pickaxe", [272] = "minecraft:stone_sword",
        [274] = "minecraft:stone_pickaxe", [276] = "minecraft:diamond_sword", [277] = "minecraft:diamond_shovel",
        [278] = "minecraft:diamond_pickaxe", [279] = "minecraft:diamond_axe", [280] = "minecraft:stick",
        [297] = "minecraft:bread", [298] = "minecraft:leather_helmet", [299] = "minecraft:leather_chestplate",
        [300] = "minecraft:leather_leggings", [301] = "minecraft:leather_boots",
        [306] = "minecraft:iron_helmet", [307] = "minecraft:iron_chestplate",
        [308] = "minecraft:iron_leggings", [309] = "minecraft:iron_boots",
        [310] = "minecraft:diamond_helmet", [311] = "minecraft:diamond_chestplate",
        [312] = "minecraft:diamond_leggings", [313] = "minecraft:diamond_boots",
        [314] = "minecraft:golden_helmet", [315] = "minecraft:golden_chestplate",
        [316] = "minecraft:golden_leggings", [317] = "minecraft:golden_boots",
        [320] = "minecraft:cooked_porkchop", [322] = "minecraft:golden_apple", [325] = "minecraft:bucket",
        [326] = "minecraft:water_bucket", [327] = "minecraft:lava_bucket", [331] = "minecraft:redstone",
        [345] = "minecraft:compass", [347] = "minecraft:clock", [355] = "minecraft:bed",
        [364] = "minecraft:cooked_beef", [366] = "minecraft:cooked_chicken", [368] = "minecraft:ender_pearl"
    };
}
