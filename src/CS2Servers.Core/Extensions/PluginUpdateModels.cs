namespace CS2Servers.Core.Extensions;

public enum PluginUpdateQueueState
{
    Available,
    Downloading,
    Validating,
    AwaitingMaintenance,
    CreatingBackup,
    Updating,
    ValidatingLoad,
    Completed,
    Failed,
    Restoring,
    Restored,
    Quarantined,
    Cancelled
}

public enum PluginUpdateOrigin
{
    Manual,
    Automatic
}

public static class PluginUpdateStateLabels
{
    public static string ToDisplayLabel(this PluginUpdateQueueState state) => state switch
    {
        PluginUpdateQueueState.Available => "Disponível",
        PluginUpdateQueueState.Downloading => "A descarregar",
        PluginUpdateQueueState.Validating => "Em validação",
        PluginUpdateQueueState.AwaitingMaintenance => "Aguardando manutenção",
        PluginUpdateQueueState.CreatingBackup => "A criar backup",
        PluginUpdateQueueState.Updating => "A atualizar",
        PluginUpdateQueueState.ValidatingLoad => "A validar carregamento",
        PluginUpdateQueueState.Completed => "Concluída",
        PluginUpdateQueueState.Failed => "Falhou",
        PluginUpdateQueueState.Restoring => "A restaurar",
        PluginUpdateQueueState.Restored => "Restaurada",
        PluginUpdateQueueState.Quarantined => "Em quarentena",
        PluginUpdateQueueState.Cancelled => "Cancelada",
        _ => state.ToString()
    };

    public static bool IsTerminal(this PluginUpdateQueueState state) =>
        state is PluginUpdateQueueState.Completed
            or PluginUpdateQueueState.Failed
            or PluginUpdateQueueState.Restored
            or PluginUpdateQueueState.Quarantined
            or PluginUpdateQueueState.Cancelled;

    public static bool IsInProgress(this PluginUpdateQueueState state) =>
        state is PluginUpdateQueueState.Downloading
            or PluginUpdateQueueState.Validating
            or PluginUpdateQueueState.CreatingBackup
            or PluginUpdateQueueState.Updating
            or PluginUpdateQueueState.ValidatingLoad
            or PluginUpdateQueueState.Restoring;
}

public sealed record PluginUpdateQueueItem(
    string Id,
    string PluginId,
    string PluginName,
    string Repository,
    string CurrentVersion,
    string TargetVersion,
    string AssetName,
    string DownloadUrl,
    string? ExpectedSha256,
    PluginUpdatePolicy Policy,
    PluginUpdateQueueState State,
    DateTimeOffset IdentifiedUtc,
    int AttemptCount,
    string? LastError,
    DateTimeOffset? NextAttemptUtc,
    string BaseDirectory,
    string? DeferReason = null,
    string? StagingDirectory = null,
    string? SnapshotDirectory = null,
    string? GameDataSnapshotDirectory = null,
    string? ConfigBackupDirectory = null,
    IReadOnlyList<string>? PreviouslyActiveInstanceIds = null,
    bool PreviouslyEnabled = true,
    PluginUpdateOrigin Origin = PluginUpdateOrigin.Automatic,
    PluginScopeKind Scope = PluginScopeKind.LegacyShared,
    string? TargetInstanceId = null,
    string? ScopeLabel = null);

public sealed record QuarantinedPluginVersion(
    string PluginId,
    string PluginName,
    string Repository,
    string Version,
    string? PackageSha256,
    string Reason,
    DateTimeOffset QuarantinedAtUtc,
    string RollbackResult,
    bool ManuallyReauthorized = false,
    PluginScopeKind Scope = PluginScopeKind.LegacyShared,
    string? TargetInstanceId = null,
    string? ScopeLabel = null);

public sealed record PluginUpdateHistoryEntry(
    string Id,
    string PluginId,
    string PluginName,
    string PreviousVersion,
    string TargetVersion,
    DateTimeOffset TimestampUtc,
    PluginUpdateOrigin Origin,
    string? PackageSha256,
    IReadOnlyList<string> AffectedInstanceIds,
    TimeSpan Duration,
    string Result,
    string? BackupDirectory,
    bool RollbackTriggered,
    string? RollbackResult,
    string? FailureReason,
    PluginScopeKind Scope = PluginScopeKind.LegacyShared,
    string? TargetInstanceId = null,
    string? ScopeLabel = null);

public sealed record PluginAutoUpdateSettings(
    int CheckIntervalMinutes = 60,
    bool OnlyUpdateWhenEmptyOrStopped = true,
    DateTimeOffset? LastCheckUtc = null,
    DateTimeOffset? NextCheckUtc = null,
    string? LastCheckSummary = null,
    string? PriorityAlert = null)
{
    public static readonly int[] SupportedIntervalsMinutes = [15, 30, 60, 180, 360, 720, 1440];

    public static int NormalizeInterval(int minutes) =>
        SupportedIntervalsMinutes.Contains(minutes)
            ? minutes
            : SupportedIntervalsMinutes.OrderBy(m => Math.Abs(m - minutes)).First();
}

public sealed record PluginUpdateStoreDocument(
    int SchemaVersion,
    PluginAutoUpdateSettings Settings,
    IReadOnlyList<PluginUpdateQueueItem> Queue,
    IReadOnlyList<QuarantinedPluginVersion> Quarantine,
    IReadOnlyList<PluginUpdateHistoryEntry> History);
