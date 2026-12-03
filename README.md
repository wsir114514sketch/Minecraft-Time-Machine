# Minecraft 时光机 (Minecraft Time Machine)

Minecraft Java 版单人存档的备份与恢复工具，支持 1.2.2 至 1.21+ 版本及多种启动器。

## 下载

- 国内直连：[MinecraftTimeMachine-latest.exe](https://app.layudown.cn/mc-time-machine/MinecraftTimeMachine-latest.exe)
- GitHub：前往 [Releases](../../releases) 下载 `Minecraft时光机.exe`

运行环境为 Windows 10/11 64 位，无需另行安装 .NET。程序内置检查更新功能，更新时会校验 SHA-256 并自动替换为最新版本。

## 功能

### 备份

- 默认使用完整 ZIP 备份。
- 可选 CAS 增量备份：基于 SHA-256 去重，每个时间点均可独立恢复；删除旧备份时按引用计数回收不再使用的数据。

### 目录与启动器识别

- 程序可放置在游戏版本目录内的任意层级，或直接放在 PCL、HMCL、Prism、MultiMC、`.minecraft` 等启动器总目录下，统一管理多个版本。
- 全盘扫描的结果按启动器分类，以可折叠面板展示。

### 时间线

按日期分组显示备份记录，并标注备份类型：完整、增量、手动、自动、回档前快照。支持筛选与添加备注。

### NBT 预览

只读解析存档的世界信息、种子、游戏版本、玩家坐标、生命值、所在维度及背包内容。

### 存档对比

可对比任意两个备份，或备份与当前存档。差异按区块、玩家数据、模组数据、世界配置分类显示，对比过程不会修改原始文件。

### 安全保护

- 恢复前检测并关闭正在运行的 Minecraft 进程。
- 校验 ZIP 的 CRC32 与 SHA-256；CAS 备份支持自动修复。
- 回档前检查磁盘剩余空间，并自动保存当前状态的快照。
- 记录事务日志，在断电或程序崩溃后可据此恢复。

### 静默守护

- 程序可常驻系统托盘，检测到游戏启动后自动切换到对应版本，并开启本局的定时备份与退出备份。
- 支持启动器联动参数 `--silent --watch-once`：游戏退出后自动执行一次备份。

## 使用方法

1. 将程序放入游戏版本目录（任意层级均可），或放在启动器总目录，双击运行即可自动识别。启用托盘守护或启动器联动后，启动游戏时会自动开启本局的自动备份。
2. 也可将程序放在任意位置，通过按启动器分类的可折叠面板选择或手动指定目录。
3. 如出现目录配置冲突，可在设置中使用「一键重置目录」，或生成重置快捷方式（参数为 `--reset-config`）。

默认备份位置为各游戏实例下的 `MinecraftBackups/` 目录，不同版本之间相互独立。

## 兼容性

| 项目 | 支持范围 |
| --- | --- |
| 游戏版本 | Minecraft Java 版 1.2.2 至 1.21+（原版、Forge、NeoForge、Fabric、Quilt、ModLoader、整合包） |
| 启动器 | 官方启动器、PCL、HMCL、PrismLauncher、MultiMC、Modrinth App、CurseForge、BakaXL |
| 可读取的第三方备份 | 原版 `backups/`、ServerUtilities、FTB Backups 1/2、Simple Backups、AromaBackup、Textile Backup |
| 操作系统 | Windows 10/11 64 位 |

## 不支持的内容

- Minecraft 基岩版（Bedrock Edition）的存档。
- 服务器存档，包括专用服务器与局域网开放以外的多人服务器环境。本工具仅面向 Java 版单人存档。
- Windows 以外的操作系统。
