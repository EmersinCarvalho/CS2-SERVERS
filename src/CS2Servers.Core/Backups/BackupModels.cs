namespace CS2Servers.Core.Backups;

[Flags]
public enum BackupComponents
{
    None = 0,
    ManagerSettings = 1,
    Instances = 2,
    ServerCfgs = 4,
    Extensions = 8,
    MapsAndRotations = 16,
    Automations = 32,
    LogsAndHistory = 64,
    DefaultFull = ManagerSettings | Instances | ServerCfgs | Extensions | MapsAndRotations | Automations
}

public enum BackupMode
{
    Full,
    SingleInstance,
    Custom
}

public enum BackupPortabilityMode
{
    LocalProtected,
    PortableNoCredentials,
    PortableEncryptedCredentials
}

public enum BackupIntegrityState
{
    Unverified,
    Verified,
    Corrupted,
    IncompatibleVersion
}

public sealed record BackupFileEntry(
    string ArchivePath,
    BackupComponents Component,
    long SizeBytes,
    string Sha256);

public sealed record BackupManifest(
    string Id,
    string Name,
    string Description,
    DateTimeOffset CreatedAtUtc,
    string ManagerVersion,
    int FormatVersion,
    BackupMode Mode,
    BackupPortabilityMode Portability,
    BackupComponents Components,
    IReadOnlyList<string> InstanceIds,
    bool IsRecoveryPoint,
    string? RecoveryTrigger,
    long TotalUncompressedBytes,
    IReadOnlyList<BackupFileEntry> Files,
    IReadOnlyList<string> CredentialsRequiringReconfiguration);

public sealed record BackupCatalogEntry(
    string Id,
    string FilePath,
    string Name,
    string Description,
    DateTimeOffset CreatedAtUtc,
    BackupMode Mode,
    BackupPortabilityMode Portability,
    BackupComponents Components,
    IReadOnlyList<string> InstanceIds,
    long ArchiveSizeBytes,
    bool IsProtected,
    bool IsRecoveryPoint,
    string? RecoveryTrigger,
    BackupIntegrityState IntegrityState,
    DateTimeOffset? LastVerifiedUtc,
    string? LastVerificationMessage);

public sealed record BackupRetentionPolicy(
    int? MaxCount,
    int? MaxAgeDays,
    long? MaxTotalBytes);

public sealed record BackupSettings(
    string StorageDirectory,
    BackupComponents DefaultScheduledComponents,
    BackupRetentionPolicy Retention,
    bool AutoRecoveryPointsEnabled,
    long? MaxExtractedBytes = null);

public sealed record BackupHistoryEntry(
    string Id,
    DateTimeOffset StartedUtc,
    DateTimeOffset FinishedUtc,
    string Operation,
    string BackupName,
    string Status,
    long SizeBytes,
    string Message)
{
    public TimeSpan Duration => FinishedUtc >= StartedUtc ? FinishedUtc - StartedUtc : TimeSpan.Zero;
}

public sealed record CreateBackupRequest(
    string Name,
    string Description,
    BackupMode Mode,
    BackupComponents Components,
    BackupPortabilityMode Portability,
    string? TargetInstanceId = null,
    string? DestinationDirectory = null,
    string? Passphrase = null,
    bool IsProtected = false,
    bool IsRecoveryPoint = false,
    string? RecoveryTrigger = null);

public sealed record BackupVerificationResult(
    BackupIntegrityState State,
    BackupManifest? Manifest,
    IReadOnlyList<string> Errors,
    string Summary);

public sealed record RestoreConflict(
    string Kind,
    string Target,
    string Detail);

public sealed record RestorePreview(
    BackupVerificationResult Verification,
    IReadOnlyList<BackupFileEntry> FilesToRestore,
    IReadOnlyList<string> AffectedInstanceIds,
    IReadOnlyList<string> ActiveBlockingInstances,
    IReadOnlyList<RestoreConflict> Conflicts,
    IReadOnlyList<string> CredentialsRequiringReconfiguration,
    bool CanProceed);

public sealed record RestoreOptions(
    BackupComponents SelectedComponents,
    string? SingleInstanceId = null,
    bool ImportAsNewInstance = false,
    string? NewInstanceId = null,
    int? NewInstancePort = null,
    string? Passphrase = null,
    bool CreateRecoveryPointBeforeRestore = true,
    bool ForceOverwriteExisting = true);

public sealed record RestoreResult(
    bool Succeeded,
    bool RolledBack,
    string? RecoveryPointPath,
    IReadOnlyList<string> RestoredPaths,
    IReadOnlyList<string> CredentialsRequiringReconfiguration,
    string Message);
