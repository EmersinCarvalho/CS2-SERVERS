namespace CS2Servers.Contracts;

public sealed record IpcRequestEnvelope(
    int ProtocolVersion,
    string CorrelationId,
    string Command,
    string? PayloadJson,
    DateTimeOffset SentAtUtc);

public sealed record IpcResponseEnvelope(
    int ProtocolVersion,
    string CorrelationId,
    bool Succeeded,
    IpcErrorCode ErrorCode,
    string? ErrorMessage,
    string? PayloadJson,
    DateTimeOffset RespondedAtUtc);

public enum IpcEventKind
{
    SnapshotRefreshRequired,
    InstanceStateChanged,
    ObservationUpdated,
    LogBatchUpdated,
    ConsoleUpdated,
    MaintenanceUpdated,
    UpdatesChanged,
    AutomationsChanged,
    WorkerStatusChanged,
    Heartbeat,
    SelfUpdateChanged,
    NotificationsChanged,
    SystemHealthChanged,
    GovernanceSettingsChanged,
    SiteIntegrationsChanged,
    AutomaticRetakeChanged
}

public sealed record IpcEventEnvelope(
    int ProtocolVersion,
    IpcEventKind Kind,
    string? TargetId,
    string? PayloadJson,
    DateTimeOffset EmittedAtUtc);

public static class IpcCommands
{
    public const string Ping = "Ping";
    public const string GetOperationalSnapshot = "GetOperationalSnapshot";
    public const string GetWorkerStatus = "GetWorkerStatus";
    public const string GetDiagnostics = "GetDiagnostics";
    public const string ReloadProfiles = "ReloadProfiles";

    public const string StartInstance = "StartInstance";
    public const string StopInstance = "StopInstance";
    public const string RestartInstance = "RestartInstance";
    public const string GetInstanceLogs = "GetInstanceLogs";

    public const string SendRcon = "SendRcon";
    public const string GetConsoleHistory = "GetConsoleHistory";
    public const string QueryPlayers = "QueryPlayers";
    public const string KickPlayer = "KickPlayer";
    public const string BanPlayer = "BanPlayer";

    public const string GetMaps = "GetMaps";
    public const string ChangeMap = "ChangeMap";
    public const string WorkshopAction = "WorkshopAction";

    public const string GetExtensions = "GetExtensions";
    public const string ExtensionAction = "ExtensionAction";

    public const string GetAutomations = "GetAutomations";
    public const string AutomationAction = "AutomationAction";
    public const string SaveRecoveryPolicy = "SaveRecoveryPolicy";
    public const string ResetCircuitBreaker = "ResetCircuitBreaker";

    public const string GetBackups = "GetBackups";
    public const string BackupAction = "BackupAction";

    public const string GetMaintenance = "GetMaintenance";
    public const string MaintenanceAction = "MaintenanceAction";

    public const string GetUpdates = "GetUpdates";
    public const string ComponentUpdateAction = "ComponentUpdateAction";

    public const string SaveAutonomousSettings = "SaveAutonomousSettings";
    public const string SetAutostart = "SetAutostart";
    public const string ShutdownWorker = "ShutdownWorker";

    public const string GetSelfUpdateStatus = "GetSelfUpdateStatus";
    public const string SelfUpdateAction = "SelfUpdateAction";

    public const string GetSystemHealth = "GetSystemHealth";
    public const string GetNotifications = "GetNotifications";
    public const string NotificationAction = "NotificationAction";
    public const string QueryUnifiedHistory = "QueryUnifiedHistory";
    public const string ExportUnifiedHistory = "ExportUnifiedHistory";
    public const string GetCentralDiagnostics = "GetCentralDiagnostics";
    public const string GetGovernanceSettings = "GetGovernanceSettings";
    public const string SaveGovernanceSettings = "SaveGovernanceSettings";
    public const string PreviewAutonomousProfile = "PreviewAutonomousProfile";
    public const string ApplyAutonomousProfile = "ApplyAutonomousProfile";
    public const string TestExternalAlertChannel = "TestExternalAlertChannel";
    public const string SetAutomationPause = "SetAutomationPause";
    public const string ConfirmPendingMaintenance = "ConfirmPendingMaintenance";

    public const string GetSiteIntegrations = "GetSiteIntegrations";
    public const string SaveSiteIntegration = "SaveSiteIntegration";
    public const string DeleteSiteIntegration = "DeleteSiteIntegration";
    public const string SetSiteIntegrationPaused = "SetSiteIntegrationPaused";
    public const string TestSiteIntegration = "TestSiteIntegration";
    public const string SyncSiteIntegrationNow = "SyncSiteIntegrationNow";
    public const string RecoverSiteIntegrationSync = "RecoverSiteIntegrationSync";

    public const string GetAutomaticRetakeSnapshot = "GetAutomaticRetakeSnapshot";
    public const string SaveAutomaticRetakeConfig = "SaveAutomaticRetakeConfig";
    public const string ExecuteAutomaticRetakeAction = "ExecuteAutomaticRetakeAction";
    public const string ValidateAutomaticRetakeConfig = "ValidateAutomaticRetakeConfig";

    public static bool IsAllowed(string? command) => command is Ping
        or GetOperationalSnapshot
        or GetWorkerStatus
        or GetDiagnostics
        or ReloadProfiles
        or StartInstance
        or StopInstance
        or RestartInstance
        or GetInstanceLogs
        or SendRcon
        or GetConsoleHistory
        or QueryPlayers
        or KickPlayer
        or BanPlayer
        or GetMaps
        or ChangeMap
        or WorkshopAction
        or GetExtensions
        or ExtensionAction
        or GetAutomations
        or AutomationAction
        or SaveRecoveryPolicy
        or ResetCircuitBreaker
        or GetBackups
        or BackupAction
        or GetMaintenance
        or MaintenanceAction
        or GetUpdates
        or ComponentUpdateAction
        or SaveAutonomousSettings
        or SetAutostart
        or ShutdownWorker
        or GetSelfUpdateStatus
        or SelfUpdateAction
        or GetSystemHealth
        or GetNotifications
        or NotificationAction
        or QueryUnifiedHistory
        or ExportUnifiedHistory
        or GetCentralDiagnostics
        or GetGovernanceSettings
        or SaveGovernanceSettings
        or PreviewAutonomousProfile
        or ApplyAutonomousProfile
        or TestExternalAlertChannel
        or SetAutomationPause
        or ConfirmPendingMaintenance
        or GetSiteIntegrations
        or SaveSiteIntegration
        or DeleteSiteIntegration
        or SetSiteIntegrationPaused
        or TestSiteIntegration
        or SyncSiteIntegrationNow
        or RecoverSiteIntegrationSync
        or GetAutomaticRetakeSnapshot
        or SaveAutomaticRetakeConfig
        or ExecuteAutomaticRetakeAction
        or ValidateAutomaticRetakeConfig;
}

public sealed record WorkerLockMetadata(
    int Pid,
    int SessionId,
    string Version,
    string ProfileDirectory,
    string BasePathCanonical,
    string CommandPipeName,
    string EventPipeName,
    string UserSid,
    string WindowsAccount,
    DateTimeOffset StartedAtUtc);

public sealed record WorkerServiceHealthDto(
    string ServiceName,
    string HealthState,
    string Summary,
    DateTimeOffset CheckedAtUtc);

public sealed record WorkerStatusDto(
    bool IsOnline,
    string Version,
    int ProtocolVersion,
    int ProcessId,
    int WindowsSessionId,
    string SessionRunId,
    string WindowsAccount,
    string UserSid,
    string ProfileDirectory,
    string InstallationRoot,
    string? BasePathCanonical,
    DateTimeOffset StartedAtUtc,
    double UptimeSeconds,
    double? CpuPercent,
    double PrivateMemoryMb,
    double WorkingSetMb,
    int ManagedServersTotal,
    int ManagedServersActive,
    bool HasActiveNonInterruptibleMaintenance,
    string? ActiveMaintenanceTitle,
    DateTimeOffset? LastActivityUtc,
    bool AutostartEnabled,
    string AutostartScope,
    IReadOnlyList<WorkerServiceHealthDto> Services);

public sealed record AutonomousSettingsDto(
    bool StartWithWindows,
    bool ContinueAfterUiClose,
    bool RecoverWorkerAfterFailure,
    bool RestorePreviouslyActiveServers,
    bool AutoReconnectUi,
    int MaxWorkerRestartAttempts,
    int WorkerFailureWindowMinutes,
    DateTimeOffset UpdatedAtUtc);

public sealed record InstanceRuntimeDto(
    string InstanceId,
    string State,
    string StatusLabel,
    string Message,
    string? RunId,
    long Generation,
    int? ProcessId,
    DateTimeOffset? StartedAtUtc,
    int? ConfirmedPort,
    int? ConfirmedSlots,
    bool IsIdentityConfirmed,
    bool HasSlotMismatch,
    string Intent,
    string IntentReason);

public sealed record InstanceObservationDto(
    string InstanceId,
    string State,
    int? ProcessId,
    double? UptimeSeconds,
    double? CpuPercent,
    double? WorkingSetMb,
    double? PrivateMemoryMb,
    string CpuConfidence,
    string MemoryConfidence,
    bool? RconResponsive,
    string? ConfirmedMap,
    int? ConnectedPlayers,
    int? MaxPlayers,
    DateTimeOffset SampledAtUtc);

public sealed record ConnectedPlayerDto(
    string Name,
    string? SteamId,
    string? UserId,
    string? ConnectedTime,
    int? PingMs);

public sealed record PlayersSnapshotDto(
    string InstanceId,
    bool Succeeded,
    string? ErrorMessage,
    IReadOnlyList<ConnectedPlayerDto> Players,
    DateTimeOffset CapturedAtUtc);

public sealed record OperationalSnapshotDto(
    WorkerStatusDto Worker,
    AutonomousSettingsDto Settings,
    IReadOnlyList<InstanceRuntimeDto> Instances,
    IReadOnlyList<InstanceObservationDto> Observations,
    string? DashboardUpdateSummaryJson,
    string? ComponentUpdatesJson,
    string? MaintenanceDocumentJson,
    string? AutomationsJson,
    string? RecoveryStatesJson,
    string? BackupCatalogJson,
    IReadOnlyList<string> RecentActivities,
    DateTimeOffset CapturedAtUtc,
    string? SystemHealthJson = null,
    string? NotificationsSummaryJson = null);

public sealed record InstanceCommandRequest(string InstanceId, string? Reason = null);
public sealed record RconCommandRequest(string InstanceId, string Command);
public sealed record RconCommandResponse(string InstanceId, bool Succeeded, IReadOnlyList<string> Lines, string? ErrorMessage);
public sealed record KickPlayerRequest(string InstanceId, string Target, string? Reason);
public sealed record BanPlayerRequest(string InstanceId, string Target, int DurationMinutes, string? Reason);
public sealed record ChangeMapRequest(string InstanceId, string MapIdOrWorkshop);
public sealed record GenericActionRequest(string Action, string? TargetId, string? PayloadJson);
public sealed record GenericActionResponse(bool Succeeded, string Summary, string? DataJson = null);
public sealed record ShutdownWorkerRequest(bool StopServers, string? Reason = null);
public sealed record InstanceLogsResponse(string InstanceId, IReadOnlyList<string> Lines, string StatusText, bool HasRotatedHistory);
public sealed record ConsoleHistoryResponse(string InstanceId, IReadOnlyList<string> Lines);
public sealed record WorkerDiagnosticsDto(
    WorkerStatusDto Status,
    string IpcCommandPipe,
    string IpcEventPipe,
    string WorkerLogPath,
    string IpcLogPath,
    IReadOnlyList<string> RecentWorkerLogs,
    IReadOnlyList<string> RecentIpcLogs,
    int ActiveEventSubscribers,
    long TotalRequestsHandled,
    long RejectedRequests,
    DateTimeOffset CapturedAtUtc);
