namespace CS2Servers.Contracts;

public enum SitePublishHealthRule
{
    RequireCs2ReadyAndPublicIp = 0,
    RequireExternalReachabilityConfirmed = 1
}

public enum SiteConnectionState
{
    NotConfigured = 0,
    Active = 1,
    Paused = 2,
    Degraded = 3,
    AuthError = 4,
    Offline = 5
}

public enum SitePublishedInstanceStatus
{
    Offline = 0,
    Starting = 1,
    Unconfirmed = 2,
    Online = 3
}

public enum ExternalReachabilityState
{
    Unavailable = 0,
    Unverified = 1,
    CgnatLikely = 2,
    Confirmed = 3
}

public sealed record SiteInstanceMappingDto(
    string ManagerInstanceId,
    string ManagerInstanceName,
    int SiteServerId,
    bool Enabled,
    string? LastSentIp,
    int LastSentPort,
    string LastSentEndpoint,
    SitePublishedInstanceStatus LastSentStatus,
    bool LastProcessStarted,
    bool LastCs2Ready,
    ExternalReachabilityState LastExternalReachability,
    string? LastReason,
    DateTimeOffset? LastConfirmedAtUtc,
    string? LastError,
    int ManagerInstancePort = 0,
    bool RequiresIdMigration = false,
    long? LastAcceptedSequence = null,
    DateTimeOffset? LastServerObservedAtUtc = null,
    string? LastStaleReason = null,
    string? LastErrorCode = null,
    string? LastTechnicalDetail = null);

public sealed record SiteLegacyMappingTransitionItem(
    string ManagerInstanceId,
    int? ExpectedLegacySiteServerId,
    int NewSiteServerId);

public sealed record SiteSyncHistoryEntryDto(
    DateTimeOffset TimestampUtc,
    string Action,
    bool Succeeded,
    int? StatusCode,
    string Summary,
    int AppliedCount,
    int StaleCount,
    int RejectedCount);

public sealed record SiteIntegrationDto(
    string Id,
    string Name,
    string ApiUrl,
    string InstallationId,
    bool HasCredential,
    bool Enabled,
    bool IsPaused,
    SitePublishHealthRule HealthRule,
    int HeartbeatIntervalSeconds,
    SiteConnectionState ConnectionState,
    string ConnectionStatusLabel,
    DateTimeOffset? LastSyncAtUtc,
    DateTimeOffset? NextSyncAtUtc,
    string? LastError,
    int ConsecutiveFailures,
    long LastSequence,
    int PublishedInstancesCount,
    IReadOnlyList<SiteInstanceMappingDto> Mappings,
    IReadOnlyList<SiteSyncHistoryEntryDto> History,
    long LastSentSequence = 0,
    long? LastAcceptedSequence = null,
    DateTimeOffset? LastConfirmedAtUtc = null,
    string? LastStaleReason = null,
    string? LastFailureDetail = null,
    bool IsBuiltInMixCs2 = false,
    string? LastErrorCode = null);

public sealed record PublicIpSnapshotDto(
    string? CurrentIp,
    string? LastValidIp,
    ExternalReachabilityState Reachability,
    string StatusSummary,
    DateTimeOffset? LastCheckedAtUtc,
    bool IsUsingCachedFallback);

public sealed record SiteIntegrationsSnapshotDto(
    bool WorkerOnline,
    PublicIpSnapshotDto PublicIp,
    int DefaultHeartbeatTimeoutSeconds,
    IReadOnlyList<SiteIntegrationDto> Sites);

public sealed record SiteInstanceMappingInput(
    string ManagerInstanceId,
    int SiteServerId,
    bool Enabled);

public sealed record SaveSiteIntegrationRequest(
    string? Id,
    string Name,
    string ApiUrl,
    string InstallationId,
    string? NewCredential,
    bool Enabled,
    bool IsPaused,
    SitePublishHealthRule HealthRule,
    int HeartbeatIntervalSeconds,
    IReadOnlyList<SiteInstanceMappingInput> Mappings);

public sealed record SiteIntegrationActionRequest(
    string SiteId,
    bool? Paused = null,
    string? InstanceId = null);

public sealed record ValidateAndUpdateCredentialRequest(
    string SiteId,
    string ApiUrl,
    string InstallationId,
    string CandidateToken);

public sealed record SiteSyncActionResultDto(
    bool Succeeded,
    string Message,
    SiteIntegrationDto? Site,
    SiteIntegrationsSnapshotDto? Snapshot);
