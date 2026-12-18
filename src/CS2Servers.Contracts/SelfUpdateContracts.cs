namespace CS2Servers.Contracts;

public enum UpdateChannel
{
    Stable,
    Preview
}

public enum SelfUpdatePolicy
{
    Manual,
    CheckAndNotify,
    Automatic
}

public enum SelfUpdateOperationState
{
    Idle,
    Available,
    Downloading,
    Verifying,
    Prepared,
    WaitingForMaintenance,
    StoppingComponents,
    Applying,
    StartingWorker,
    Validating,
    Completed,
    RollingBack,
    RolledBack,
    Failed,
    Quarantined,
    RecoveryRequired
}

public enum SignatureStatus
{
    NotVerified,
    Valid,
    InvalidSignature,
    UntrustedKey,
    MissingSignature,
    ChannelNotConfigured
}

public sealed record SelfUpdateSignatureInfo(
    string Algorithm,
    string KeyId,
    string SignatureBase64);

public sealed record SelfUpdateManifest(
    string ProductId,
    int ManifestSchemaVersion,
    string Version,
    UpdateChannel Channel,
    DateTimeOffset PublishedAtUtc,
    string Platform,
    string Architecture,
    string PackageUrl,
    long PackageSizeBytes,
    string Sha256,
    int IpcProtocolVersion,
    int DataSchemaVersion,
    string MinCompatibleVersion,
    bool RequiresServerStop,
    bool IrreversibleDataMigration,
    string ReleaseNotes,
    SelfUpdateSignatureInfo? Signature);

public sealed record SelfUpdateHistoryEntryDto(
    string TargetVersion,
    string PreviousVersion,
    SelfUpdateOperationState FinalState,
    SignatureStatus SignatureStatus,
    string Summary,
    DateTimeOffset TimestampUtc);

public sealed record SelfUpdateSettingsDto(
    SelfUpdatePolicy Policy,
    UpdateChannel Channel,
    int CheckIntervalHours,
    DateTimeOffset? LastCheckUtc,
    DateTimeOffset? NextCheckUtc,
    string? CachedETag,
    IReadOnlyList<string> QuarantinedVersions,
    IReadOnlyList<SelfUpdateHistoryEntryDto> History,
    string? ConfiguredChannelUrl = null);

public sealed record SelfUpdateStatusDto(
    string InstalledVersion,
    string InstallationDirectory,
    string? AvailableVersion,
    UpdateChannel Channel,
    string OfficialOriginLabel,
    bool IsProductionChannelAuthenticated,
    SelfUpdatePolicy Policy,
    int CheckIntervalHours,
    SignatureStatus SignatureStatus,
    SelfUpdateOperationState OperationState,
    string PhaseMessage,
    string? ReleaseNotes,
    bool RequiresServerStop,
    DateTimeOffset? LastCheckUtc,
    DateTimeOffset? NextCheckUtc,
    string? LastError,
    IReadOnlyList<string> QuarantinedVersions,
    bool CanRollback,
    string? RollbackTargetVersion,
    IReadOnlyList<SelfUpdateHistoryEntryDto> History,
    SelfUpdateManifest? LatestManifest);

public sealed record SelfUpdateActionRequest(
    string Action,
    string? TargetVersion = null,
    SelfUpdateSettingsDto? Settings = null,
    string? Reason = null);
