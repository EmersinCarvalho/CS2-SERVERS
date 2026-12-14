namespace CS2Servers.Core.Automation;

public enum AutomationKind
{
    // Gestão de servidores
    ServerStart,
    ServerStop,
    ServerRestart,
    ServerRestartIfEmpty,

    // Manutenção
    CheckCs2Updates,
    UpdateCs2Base,
    CheckExtensionsUpdates,
    CheckWorkshopUpdates,
    CleanOldLogs,
    CreateBackup,

    // Comandos RCON
    RconCommand,
    RconSayMessage,
    RconChangeMap,
    RconExecCfg
}

public enum ScheduleMode
{
    DailyTime,
    Interval
}

public enum MissedTaskPolicy
{
    Ignore,
    RunOnceOnStartup
}

public enum AutomationTargetScope
{
    SharedBase,
    SpecificInstances
}

public enum AutomationExecutionStatus
{
    Running,
    Succeeded,
    Failed,
    SkippedOrDeferred,
    Cancelled
}

public sealed record AutomationTaskDefinition(
    string Id,
    string Name,
    AutomationKind Kind,
    bool IsEnabled,
    ScheduleMode ScheduleMode,
    TimeOnly? TimeOfDay,
    IReadOnlyList<DayOfWeek> DaysOfWeek,
    int IntervalMinutes,
    AutomationTargetScope TargetScope,
    IReadOnlyList<string> TargetInstanceIds,
    MissedTaskPolicy MissedPolicy,
    bool AllowAutomaticInstall,
    int WarnBeforeRestartSeconds,
    bool DelayIfPlayersConnected,
    string? Payload,
    DateTimeOffset? LastRunUtc,
    DateTimeOffset? NextRunUtc,
    AutomationExecutionStatus? LastStatus,
    string? LastMessage)
{
    public bool RequiresSharedMaintenance => Kind is AutomationKind.UpdateCs2Base or AutomationKind.CheckCs2Updates;
    public string KindLabel => Kind switch
    {
        AutomationKind.ServerStart => "Arranque agendado",
        AutomationKind.ServerStop => "Paragem agendada",
        AutomationKind.ServerRestart => "Reinício programado",
        AutomationKind.ServerRestartIfEmpty => "Reinício sem jogadores",
        AutomationKind.CheckCs2Updates => "Verificar atualizações CS2",
        AutomationKind.UpdateCs2Base => "Atualizar base CS2",
        AutomationKind.CheckExtensionsUpdates => "Verificar atualizações de extensões",
        AutomationKind.CheckWorkshopUpdates => "Verificar atualizações Workshop",
        AutomationKind.CleanOldLogs => "Limpeza de logs antigos",
        AutomationKind.CreateBackup => "Backup agendado",
        AutomationKind.RconCommand => "Comando RCON",
        AutomationKind.RconSayMessage => "Mensagem periódica (say)",
        AutomationKind.RconChangeMap => "Alterar mapa (RCON)",
        AutomationKind.RconExecCfg => "Executar CFG (RCON)",
        _ => Kind.ToString()
    };
}

public sealed record AutomationHistoryEntry(
    string Id,
    string TaskId,
    string TaskName,
    AutomationKind Kind,
    string TargetLabel,
    DateTimeOffset StartedUtc,
    DateTimeOffset FinishedUtc,
    AutomationExecutionStatus Status,
    string Message)
{
    public TimeSpan Duration => FinishedUtc >= StartedUtc ? FinishedUtc - StartedUtc : TimeSpan.Zero;
}

public sealed record AutoRecoveryPolicy(
    string InstanceId,
    bool Enabled,
    int RestartDelaySeconds,
    int MaxAttempts,
    int FailureWindowMinutes,
    bool UseProgressiveBackoff,
    bool IsCircuitBroken);

public sealed record AutoRecoveryRuntimeState(
    string InstanceId,
    int AttemptsInWindow,
    DateTimeOffset? WindowStartUtc,
    DateTimeOffset? PendingRestartAtUtc,
    bool IsCircuitBroken,
    string StatusMessage,
    DateTimeOffset UpdatedAtUtc);

public sealed record AutomationStoreDocument(
    int SchemaVersion,
    IReadOnlyList<AutomationTaskDefinition> Tasks,
    IReadOnlyList<AutoRecoveryPolicy> RecoveryPolicies,
    IReadOnlyList<AutomationHistoryEntry> History);
