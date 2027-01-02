namespace CS2Servers.Contracts;

public enum SystemHealthState
{
    Operational,
    OperationalWithWarnings,
    MaintenanceInProgress,
    AttentionRequired,
    CriticalFailure,
    WorkerUnavailable,
    Unknown
}

public sealed record SystemHealthSummaryDto(
    SystemHealthState State,
    string Title,
    string Reason,
    int ActiveCriticalCount,
    int ActiveErrorCount,
    int ActiveWarningCount,
    int UnreadNotificationsCount,
    string RecommendedTarget,
    DateTimeOffset DataCapturedAtUtc);

public enum NotificationCategory
{
    Info,
    Success,
    Warning,
    Error,
    Critical
}

public enum NotificationSource
{
    Worker,
    Cs2Server,
    AutoRecovery,
    Cs2Base,
    SteamCmd,
    Frameworks,
    Plugins,
    Workshop,
    Backups,
    Maintenance,
    Updater,
    Security,
    Integrations
}

public enum AlertResolutionState
{
    NotApplicable,
    Active,
    Resolved
}

public sealed record NotificationItemDto(
    string Id,
    string Title,
    string Description,
    NotificationSource Source,
    NotificationCategory Category,
    string DeduplicationKey,
    DateTimeOffset FirstOccurrenceUtc,
    DateTimeOffset LastOccurrenceUtc,
    int OccurrenceCount,
    string? InstanceOrComponentId,
    string CorrelationId,
    bool IsRead,
    bool IsArchived,
    AlertResolutionState ResolutionState,
    DateTimeOffset? ResolvedAtUtc,
    string? TargetModule,
    string? ErrorCode = null,
    string? DisplaySourceName = null,
    string? IntegrationId = null);

public sealed record NotificationRetentionSettingsDto(
    int MaxRetainedNotifications = 500,
    int RetentionDays = 30,
    bool ShowDesktopToastBadges = true);

public sealed record NotificationQueryRequest(
    NotificationCategory? Category = null,
    NotificationSource? Source = null,
    bool UnreadOnly = false,
    bool IncludeArchived = false,
    string? SearchText = null,
    int Page = 1,
    int PageSize = 50,
    string? StatusFilter = null);

public sealed record NotificationQueryResponse(
    IReadOnlyList<NotificationItemDto> Items,
    int TotalCount,
    int UnreadCount,
    int ActiveCriticalCount,
    int ActiveErrorCount,
    int ActiveWarningCount,
    int Page,
    int PageSize,
    int TotalPages,
    int ActiveProblemsCount = 0);

public sealed record NotificationActionRequest(
    string Action,
    string? NotificationId = null,
    string? DeduplicationKey = null,
    NotificationRetentionSettingsDto? Retention = null);

public sealed record UnifiedHistoryItemDto(
    string Id,
    DateTimeOffset TimestampUtc,
    string EventType,
    string Origin,
    string Component,
    string? InstanceId,
    string? PreviousVersion,
    string? NewVersion,
    double? DurationSeconds,
    string Outcome,
    string? FailureReason,
    string CorrelationId,
    string SourceStore,
    string Details,
    DateTimeOffset? StartedAtUtc = null,
    DateTimeOffset? CompletedAtUtc = null);

public sealed record UnifiedHistoryQueryRequest(
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    string? EventType = null,
    string? Component = null,
    string? InstanceId = null,
    string? Outcome = null,
    string? Origin = null,
    string? Version = null,
    string? SearchText = null,
    int Page = 1,
    int PageSize = 50,
    string? StatusFilter = null);

public sealed record UnifiedHistoryQueryResponse(
    IReadOnlyList<UnifiedHistoryItemDto> Items,
    int TotalCount,
    int Page,
    int PageSize,
    int TotalPages,
    int ActiveProblemsCount = 0);

public sealed record HistoryExportRequest(
    string Format,
    UnifiedHistoryQueryRequest? Filter = null);

public sealed record HistoryExportResponse(
    string Format,
    int ExportedCount,
    string SuggestedFileName,
    string Content);

public enum AutonomousOperationProfile
{
    Manual,
    Assisted,
    ConservativeAutonomous,
    Custom
}

public enum ConnectedPlayersMaintenancePolicy
{
    DeferUntilEmpty,
    WarnAndProceedWhenUrgent,
    BlockAlways,
    WarnAndDefer,
    ExecuteOnSchedule
}

public sealed record InstanceOperationPolicyDto(
    string InstanceId,
    bool AutoStartWithManager = false,
    string? MaintenanceWindowStartLocal = null,
    string? MaintenanceWindowEndLocal = null,
    ConnectedPlayersMaintenancePolicy? ConnectedPlayersPolicyOverride = null,
    bool NotifyOnFailure = true);

public sealed record OperationScheduleStatusDto(
    AutonomousOperationProfile ActiveProfile,
    bool IsAutomationPaused,
    string? PauseReason,
    DateTimeOffset? NextScheduledActionUtc,
    string NextScheduledActionLabel,
    string? ActiveDeferralReason,
    int PendingConfirmationCount,
    string? PendingConfirmationSummary);

public sealed record AutomationPauseRequest(
    bool Paused,
    string? Reason = null);

public sealed record ConfirmPendingMaintenanceRequest(
    string? OperationId = null);

public sealed record MaintenancePolicyConfigDto(
    bool OnlyWhenNoHumanPlayers,
    bool NeverAssumeUnknownPlayersZero,
    bool RequireExplicitAuthorizationForDestructive,
    IReadOnlyList<DayOfWeek> AllowedDaysOfWeek,
    string? WindowStartLocal,
    string? WindowEndLocal,
    string? TimeZoneId,
    int MaxDeferMinutes,
    ConnectedPlayersMaintenancePolicy ConnectedPlayersPolicy,
    bool AllowUrgentSecurityBypass,
    int MaxAttempts,
    int BaseBackoffMinutes,
    int MaxBackoffMinutes,
    IReadOnlyList<int> WarningScheduleSeconds,
    string WarningMessageTemplate);

public sealed record ExternalAlertSettingsDto(
    bool Enabled = false,
    string ChannelType = "DiscordWebhook",
    string? ProtectedWebhookUrl = null,
    string? MaskedWebhookDisplay = null,
    bool NotifyCriticalAlerts = true,
    bool NotifyServerFailures = true,
    bool NotifyRecoveries = true,
    bool NotifyUpdatesCompleted = true,
    bool NotifyRollbacks = true,
    bool NotifyBackupFailures = true,
    int MinIntervalSeconds = 30);

public sealed record GovernanceSettingsDto(
    AutonomousOperationProfile SelectedProfile,
    MaintenancePolicyConfigDto MaintenancePolicy,
    NotificationRetentionSettingsDto NotificationRetention,
    ExternalAlertSettingsDto ExternalAlerts,
    string? WorkerLogRetentionPolicySummary = null,
    IReadOnlyList<InstanceOperationPolicyDto>? InstancePolicies = null,
    bool IsAutomationPaused = false,
    DateTimeOffset? AutomationPausedAtUtc = null,
    string? AutomationPauseReason = null,
    bool HasExplicitProfileChoice = false,
    OperationScheduleStatusDto? ScheduleStatus = null);

public sealed record AutonomousProfileDiffEntryDto(
    string Area,
    string SettingName,
    string BeforeValue,
    string AfterValue,
    string? SecurityNote = null);

public sealed record AutonomousProfilePreviewDto(
    AutonomousOperationProfile TargetProfile,
    string Summary,
    bool RequiresConfirmation,
    IReadOnlyList<AutonomousProfileDiffEntryDto> Changes,
    IReadOnlyList<string>? AutomaticActionsSummary = null,
    IReadOnlyList<string>? ManualActionsSummary = null);

public sealed record ApplyAutonomousProfileRequest(
    AutonomousOperationProfile TargetProfile,
    bool Confirmed,
    string? Reason = null,
    bool? ApplyWindowsAutostart = null,
    IReadOnlyList<InstanceOperationPolicyDto>? InstancePolicies = null);

public sealed record CentralDiagnosticsReportDto(
    DateTimeOffset GeneratedAtUtc,
    string DesktopVersion,
    string WorkerVersion,
    string UpdaterVersion,
    int IpcProtocolVersion,
    bool WorkerOnline,
    string WatchdogStatus,
    string AutostartStatus,
    string DataDirectory,
    IReadOnlyList<string> Cs2BasesSummary,
    string DiskSpaceSummary,
    string FrameworksSummary,
    string QueuesSummary,
    string DistributionChannelSummary,
    IReadOnlyList<WorkerServiceHealthDto> WorkerServices,
    IReadOnlyList<string> RecentFailures,
    string SanitizedReportText);
