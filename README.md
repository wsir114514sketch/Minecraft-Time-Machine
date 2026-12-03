# Minecraft时光机 (Minecraft Time Machine)

Minecraft Java 版单人存档的备份与恢复工具，支持 1.2.2 ~ 1.21+ 和多种启动器。

## Download

- **国内直连下载（推荐）**：[MinecraftTimeMachine-latest.exe](https://app.layudown.cn/mc-time-machine/MinecraftTimeMachine-latest.exe)
- **GitHub 备用下载**：前往 [Releases](../../releases) 下载 `Minecraft时光机.exe`

Windows 10/11 64 位，无需安装 .NET；程序内置「检查更新」，支持一键校验 SHA-256 并自动更新到最新版。

## 功能

- **备份**：默认完整 ZIP 备份；可选 CAS 增量备份，基于 SHA-256 去重，每个时间点都能独立恢复，删除旧备份时按引用计数回收。
- **目录与启动器识别**：支持将程序放在游戏版本目录内任意深度，或直接放在 **PCL / HMCL / Prism / MultiMC / `.minecraft`** 等启动器总目录统一管理多个版本；全电脑扫描结果按启动器分类折叠展示。
- **时间线**：按日期分组显示备份，标注完整 / 增量 / 手动 / 自动 / 回档前快照，支持筛选和备注。
- **NBT 预览**：只读解析存档的世界信息、种子、版本、玩家坐标、生命值、维度和背包。
- **存档对比**：对比任意两个备份（或备份与当前存档），按区块、玩家数据、模组数据、世界配置分类显示差异，不修改原始文件。
- **安全保护**：恢复前识别并关闭运行中的 Minecraft 进程；校验 ZIP CRC32 和 SHA-256；CAS 支持自动修复；回档前检查磁盘空间；记录事务日志，断电或崩溃后可恢复。
- **静默守护**：托盘常驻，检测到游戏启动后自动切换对应版本并开启本局定时与退出备份；支持启动器联动参数 `--silent --watch-once`，游戏退出后自动备份。

## 使用

1. 将程序放在游戏版本目录内（无论哪一层！），或直接放在启动器总目录，双击运行即可自动识别；并在开启后台托盘守护或启动器联动后，可在启动游戏时自动开启本局自动备份。
2. 也可放在任意位置，通过按启动器分类的可折叠面板一键选择或指定目录。
3. 目录配置冲突时，使用设置中的「一键重置目录」，或生成重置快捷方式（`--reset-config`）。

默认备份位置：各游戏实例下的 `MinecraftBackups/`（多版本间严格独立，互不混用）。

## 兼容性

- **游戏版本**：Minecraft Java 1.2.2 ~ 1.21+（原版、Forge、NeoForge、Fabric、Quilt、ModLoader、整合包）
- **启动器**：官方启动器、PCL、HMCL、PrismLauncher、MultiMC、Modrinth App、CurseForge、BakaXL
- **可读取的备份来源**：本工具、原版 `backups/`、ServerUtilities、FTB Backups 1/2、Simple Backups、AromaBackup、Textile Backup
