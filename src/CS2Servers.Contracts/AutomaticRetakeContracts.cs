namespace CS2Servers.Contracts;

public enum AutomaticRetakeAutomationState
{
    Disabled = 0,
    Checking = 1,
    WaitingForPlayers = 2,
    WaitingForCaptains = 3,
    RetakeRunning = 4,
    CaptainsConfirmed = 5,
    RestartCountdown = 6,
    Stopping = 7,
    StartingCasual = 8,
    CasualRunning = 9,
    MatchActive = 10,
    WaitingRetake = 11,
    StartingRetake = 12,
    ConnectionLost = 13,
    Recovering = 14,
    Error = 15
}

public enum RetakeRuntimeProfileKind
{
    Original = 0,
    Retake = 1,
    CasualMix = 2
}

public enum RetakeModeEngineKind
{
    NativeCs2Retakes = 0,
    ExternalPlugin = 1
}

public enum RetakeManualActionKind
{
    CheckNow = 0,
    Pause = 1,
    Resume = 2,
    StartRetake = 3,
    RestoreCasual = 4,
    RestoreOriginal = 5
}

public enum RetakeBadgeTone
{
    Gray = 0,
    Green = 1,
    Blue = 2,
    Yellow = 3,
    Orange = 4,
    Purple = 5,
    Red = 6
}

public sealed record AutomaticRetakeInstanceConfigDto(
    string InstanceId,
    bool Enabled = false,
    RetakeModeEngineKind FreeModeEngine = RetakeModeEngineKind.NativeCs2Retakes,
    string FreeGameMode = "retakes",
    string ReservedGameMode = "",
    string BricsPluginName = "Brics",
    string ExternalRetakePluginName = "",
    string RetakeInitialMap = "de_mirage",
    string RetakeHostname = "[MIXCS2.PT] RETAKE | Portugal",
    int RetakeMaxPlayers = 10,
    string RetakePassword = "",
    string RetakeCustomOptions = "",
    bool WarnPlayersBeforeRestart = true,
    bool AutoReturnToRetake = true,
    int PollIntervalNoRoomSeconds = 15,
    int PollIntervalRoomActiveSeconds = 10,
    int PollIntervalRoomAlmostFullSeconds = 5,
    int PollIntervalRoomFullSeconds = 3,
    int RestartWarningSeconds = 10,
    int PostCloseWaitSeconds = 30,
    int MaxRecoveryAttempts = 3,
    int StartupTimeoutSeconds = 90,
    int RequiredReleaseConfirmations = 2)
{
    public static AutomaticRetakeInstanceConfigDto DefaultFor(string instanceId) => new(instanceId);
}

public sealed record AutomaticRetakeInstanceStatusDto(
    string InstanceId,
    string InstanceName,
    string? SiteId,
    int IntegrationId,
    bool Enabled,
    bool IsPaused,
    AutomaticRetakeAutomationState State,
    RetakeRuntimeProfileKind CurrentProfile,
    RetakeRuntimeProfileKind DesiredProfile,
    bool? BricsConfirmedLoaded,
    int? RoomId,
    int? PlayersInRoom,
    int? MaxRoomPlayers,
    int? CaptainsCount,
    bool? CaptainsSelected,
    string? RoomPhase,
    bool MatchActive,
    bool ServerReleased,
    bool ApiEndpointSupported,
    DateTimeOffset? LastCheckedAtUtc,
    DateTimeOffset? NextCheckAtUtc,
    DateTimeOffset? LastTransitionAtUtc,
    double? LastRestartDurationSeconds,
    int ConsecutiveReleaseConfirmations,
    int RecoveryAttempts,
    string? LastError,
    string ActiveProfileSummary,
    string BadgeText,
    RetakeBadgeTone BadgeTone,
    string HeadlineText,
    string SublineText);

public sealed record RetakeTransitionHistoryEntryDto(
    string Id,
    DateTimeOffset TimestampUtc,
    string InstanceId,
    string InstanceName,
    int IntegrationId,
    int? RoomId,
    RetakeRuntimeProfileKind PreviousProfile,
    RetakeRuntimeProfileKind NextProfile,
    string EventKind,
    string Reason,
    string Outcome,
    bool Succeeded,
    double? DurationSeconds = null);

public sealed record RetakeValidationResultDto(
    bool IsValid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    string Summary);

public sealed record AutomaticRetakeSnapshotDto(
    bool WorkerOnline,
    bool ApiEndpointSupported,
    string? ApiStatusSummary,
    IReadOnlyList<AutomaticRetakeInstanceConfigDto> Configs,
    IReadOnlyList<AutomaticRetakeInstanceStatusDto> Instances,
    IReadOnlyList<RetakeTransitionHistoryEntryDto> History,
    DateTimeOffset CapturedAtUtc);

public sealed record SaveAutomaticRetakeConfigRequest(
    AutomaticRetakeInstanceConfigDto Config,
    bool ValidateOnly = false);

public sealed record AutomaticRetakeActionRequest(
    string InstanceId,
    RetakeManualActionKind Action,
    bool ForceInterruptActiveMatch = false,
    string? Reason = null);

public sealed record AutomaticRetakeActionResultDto(
    bool Succeeded,
    string Message,
    RetakeValidationResultDto? Validation = null,
    AutomaticRetakeInstanceStatusDto? InstanceStatus = null,
    AutomaticRetakeSnapshotDto? Snapshot = null);
