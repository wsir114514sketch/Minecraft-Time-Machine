namespace GtnhBackupManager;

public sealed record GameProcessInfo(
    int Pid,
    string ProcessName,
    string? WindowTitle
);

public sealed record GameStatusInfo(
    bool IsRunning,
    string Summary,
    List<string> Signals,
    List<int> Pids,
    List<GameProcessInfo>? MatchedProcesses = null
);

public sealed record LevelDatInfo(
    string? LevelName,
    long? LastPlayedMs,
    DateTimeOffset? LastPlayedAt,
    long? TimeTicks,
    int? InGameDays,
    int? GameType,
    string? GameTypeLabel,
    bool? Hardcore,
    string? McVersion
);

public sealed record BackupModules(
    bool World,
    bool Nei,
    bool JourneyMap,
    bool XaeroMap,
    bool VisualProspecting,
    bool TcNodeTracker,
    bool ServerUtilities
);

public sealed record LiveWorldInfo(
    string FolderName,
    string FullPath,
    long SizeBytes,
    int FileCount,
    DateTimeOffset LastModifiedAt,
    LevelDatInfo? LevelInfo,
    BackupModules AvailableModules
);

public sealed record BackupEntryInfo(
    string Id,
    string Name,
    string Note,
    string Source,
    string SourceLabel,
    string Kind,
    string Format,
    string Layout,
    string FullPath,
    string RelativePath,
    string WorldName,
    long SizeBytes,
    int FileCount,
    DateTimeOffset CreatedAt,
    LevelDatInfo? LevelInfo,
    BackupModules Modules,
    List<string> IncludedPaths,
    string StorageMode = "full_zip",
    long? LogicalSizeBytes = null,
    long? DeltaSizeBytes = null,
    int? AddedFiles = null,
    int? ModifiedFiles = null,
    int? DeletedFiles = null,
    int? ReusedFiles = null,
    string? SnapshotId = null,
    string? ParentSnapshotId = null,
    string? ConsistencyWarning = null,
    string? IntegrityStatus = null
);

public sealed record AutoBackupConfig(
    bool Enabled,
    int IntervalMinutes,
    int MaxKeepCount,
    bool BackupOnGameExit,
    string DuplicatePolicy = "skip",
    string StorageFormat = "zip"
);

public sealed record AutoBackupStatus(
    bool Enabled,
    int IntervalMinutes,
    int MaxKeepCount,
    bool BackupOnGameExit,
    string DuplicatePolicy,
    DateTimeOffset? LastAutoBackupAt,
    string LastMessage,
    DateTimeOffset? NextCheckAt,
    string StorageFormat = "zip"
);

public sealed record StorageComparisonInfo(
    int CasSnapshotCount,
    int CasUniqueBlobCount,
    int CasTotalFileReferences,
    long CasPhysicalBytes,
    long CasLogicalTotalBytes,
    long CasEstimatedFullZipBytes,
    long CasSavedBytes,
    double CasSavingsPercent,
    int TraditionalBackupCount,
    long TraditionalBackupBytes,
    long TotalActualDiskBytes
);

public sealed record OverviewResponse(
    bool IsConfigured,
    string GtnhRoot,
    string PrimaryBackupDir,
    GameStatusInfo GameStatus,
    long DriveFreeBytes,
    long DriveTotalBytes,
    string DriveName,
    long TotalBackupsBytes,
    List<LiveWorldInfo> LiveWorlds,
    List<BackupEntryInfo> Backups,
    JobState? ActiveJob,
    AutoBackupStatus AutoBackup,
    StorageComparisonInfo? StorageStats = null,
    string? RecoveryNotice = null,
    List<DetectedRootInfo>? NearbyRoots = null,
    string? AppVersion = null
);

public sealed class JobState
{
    public string Id { get; init; } = string.Empty;
    public string Type { get; init; } = string.Empty;
    public string Status { get; set; } = "running";
    public int Percent { get; set; }
    public string Stage { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public List<string> Logs { get; } = new();
    public string? ResultBackupId { get; set; }
    public string? PreRollbackBackupId { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? FinishedAt { get; set; }

    public JobState Clone()
    {
        lock (Logs)
        {
            var copy = new JobState
            {
                Id = Id,
                Type = Type,
                Status = Status,
                Percent = Percent,
                Stage = Stage,
                Message = Message,
                ResultBackupId = ResultBackupId,
                PreRollbackBackupId = PreRollbackBackupId,
                Error = Error,
                StartedAt = StartedAt,
                FinishedAt = FinishedAt
            };
            copy.Logs.AddRange(Logs);
            return copy;
        }
    }
}

public sealed record CreateBackupRequest(string WorldName, string? Note, string Format, string DuplicatePolicy = "overwrite");

public sealed record RestoreBackupRequest(string BackupId, string Mode, bool AutoCloseGame = true, bool AllowForceKill = false);

public sealed record StopGameRequest(bool Force = false);

public sealed record UpdateNoteRequest(string BackupId, string Note);

public sealed record OpenPathRequest(string Path, bool SelectItem);

public sealed record SettingsRequest(string GtnhRoot, string? PrimaryBackupDir);

public sealed record IntegrityCheckConfig(
    bool Enabled = true,
    int IntervalHours = 24,
    DateTimeOffset? LastCheckAt = null
);

public sealed record SilentDaemonConfig(
    bool RunAtStartup = false,
    bool AutoTrackConfiguredRoots = true,
    bool AutoBackupDetectedRoots = true
);

public sealed record SilentDaemonStatus(
    bool RunAtStartup,
    bool AutoTrackConfiguredRoots,
    bool IsDaemonActive,
    string ExePath,
    string WatchOnceCommand,
    bool AutoBackupDetectedRoots = true
);

public sealed record AppConfig(
    string? GtnhRoot,
    string? PrimaryBackupDir,
    Dictionary<string, AutoBackupConfig>? AutoBackupByRoot = null,
    IntegrityCheckConfig? IntegrityCheck = null,
    Dictionary<string, string>? PrimaryBackupDirByRoot = null,
    SilentDaemonConfig? SilentDaemon = null,
    string? UpdateFeedUrl = null
);

public sealed record DetectedRootInfo(
    string Path,
    string Label,
    int WorldCount,
    string Launcher = "其他目录",
    string VersionName = "",
    List<string>? WorldNames = null,
    DateTimeOffset? LastPlayedAt = null,
    bool IsNearby = false
);

public sealed record FsDriveInfo(string Path, string Label);

public sealed record FsDirEntry(
    string Name,
    string FullPath,
    bool HasSaves,
    int WorldCount,
    bool HasNestedMc,
    bool IsMcHint
);

public sealed record FsListResponse(
    string CurrentPath,
    string? ParentPath,
    bool CurrentIsValidGameRoot,
    string? CurrentNormalizedRoot,
    List<string> CurrentWorldNames,
    List<FsDriveInfo> Drives,
    List<DetectedRootInfo> DiscoveredRoots,
    List<FsDirEntry> Entries
);

public sealed record FsMkdirRequest(string ParentPath, string Name);

public sealed record SystemMetricsInfo(
    double CpuPercent,
    double RamPercent,
    double RamUsedGb,
    double RamTotalGb,
    bool VramAvailable,
    double VramPercent,
    double VramUsedGb,
    double VramTotalGb,
    string? GpuName
);

public sealed record DuplicateGroupInfo(
    string Fingerprint,
    BackupEntryInfo Keep,
    List<BackupEntryInfo> Duplicates,
    long ReclaimableBytes
);

public sealed record DuplicateScanResponse(
    int GroupCount,
    int DuplicateCount,
    long TotalReclaimableBytes,
    List<DuplicateGroupInfo> Groups
);

public sealed record DedupeDeleteRequest(List<string> BackupIds);

public sealed record BackupSidecarMeta(
    int Version,
    string Kind,
    string WorldName,
    string? Note,
    DateTimeOffset CreatedAt
);

public sealed record CasCorruptedItem(
    string SnapshotId,
    string RelPath,
    string ExpectedSha256,
    long ExpectedRawSize,
    string Reason
);

public sealed record CasVerifyResult(
    bool IsHealthy,
    int SnapshotCount,
    int CheckedFileRefs,
    int MissingOrCorruptedCount,
    List<CasCorruptedItem> CorruptedItems,
    List<string> Warnings
);

public sealed record CasRepairResponse(
    bool Ok,
    int RepairedCount,
    int RemainingBrokenCount,
    List<string> Messages
);

public sealed record RestorePreflightDriveInfo(
    string DriveName,
    long RequiredBytes,
    long FreeBytes,
    bool HasEnoughSpace
);

public sealed record RestorePreflightResponse(
    bool Ready,
    bool DependenciesOk,
    bool DiskSpaceOk,
    long BackupUncompressedBytes,
    long LiveWorldBytes,
    List<RestorePreflightDriveInfo> DriveChecks,
    List<string> Errors,
    List<string> Warnings
);

public sealed record UpdateManifest(
    string Version,
    string? PublishedAt,
    string? Changelog,
    string DownloadUrl,
    List<string>? MirrorUrls,
    string? Sha256,
    long? SizeBytes = null
);

public sealed record UpdateCheckResponse(
    string CurrentVersion,
    bool HasUpdate,
    string? LatestVersion,
    string? PublishedAt,
    string? Changelog,
    string? DownloadUrl,
    List<string>? MirrorUrls,
    string? Sha256,
    long? SizeBytes,
    string Source,
    string? Error = null,
    List<string>? TargetExePaths = null
);

public sealed record UpdateApplyStatus(
    string Status,
    int Percent,
    string Message,
    string? TargetVersion = null,
    string? Error = null
);
