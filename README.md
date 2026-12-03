# Minecraft时光机 (Minecraft Time Machine)

Minecraft Java 版单人存档的备份与恢复工具，支持 1.2.2 ~ 1.21+ 和多种启动器。

## Download

前往 [Releases](../../releases) 下载 `Minecraft时光机.exe`（Windows 10/11 64 位，无需安装 .NET）。

## 功能

- **备份**：默认完整 ZIP 备份；可选 CAS 增量备份，基于 SHA-256 去重，每个时间点都能独立恢复，删除旧备份时按引用计数回收。
- **时间线**：按日期分组显示备份，标注完整 / 增量 / 手动 / 自动 / 回档前快照，支持筛选和备注。
- **NBT 预览**：只读解析存档的世界信息、种子、版本、玩家坐标、生命值、维度和背包。
- **存档对比**：对比任意两个备份（或备份与当前存档），按区块、玩家数据、模组数据、世界配置分类显示差异，不修改原始文件。
- **安全保护**：恢复前识别并关闭运行中的 Minecraft 进程；校验 ZIP CRC32 和 SHA-256；CAS 支持自动修复；回档前检查磁盘空间；记录事务日志，断电或崩溃后可恢复。
- **静默守护**：托盘常驻，检测到游戏启动后自动备份；支持启动器联动参数 `--silent --watch-once`，游戏退出后自动备份。

## 使用

1. 将程序放在游戏版本目录（含 `saves` 的那一层或上一级），双击运行，自动识别，并且可以在启动游戏时自启自动备份的功能（需要提前开启）。
2. 也可放在任意位置，在设置中指定目录，或通过启动器联动命令使用。
3. 目录配置冲突时，使用设置中的「一键重置目录」，或生成重置快捷方式（`--reset-config`）。

默认备份位置：各游戏实例下的 `MinecraftBackups/`。

## 兼容性

- **游戏版本**：Minecraft Java 1.2.2 ~ 1.21+（原版、Forge、NeoForge、Fabric、Quilt、ModLoader、整合包）
- **启动器**：官方启动器、PCL、HMCL、PrismLauncher、MultiMC、CurseForge
- **可读取的备份来源**：本工具、原版 `backups/`、ServerUtilities、FTB Backups 1/2、Simple Backups、AromaBackup、Textile Backup
