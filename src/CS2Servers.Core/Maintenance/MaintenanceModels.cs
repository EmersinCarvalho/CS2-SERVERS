using CS2Servers.Contracts;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Maintenance;

public enum MaintenanceOperationKind
{
    Cs2BaseUpdate,
    Cs2IntegrityCheck,
    SteamCmdUpdate,
    FrameworkInstall,
    FrameworkUpdate,
    PluginInstall,
    PluginUpdate,
    PluginRemove,
    PluginScopeChange,
    WorkshopUpdate,
    Backup,
    Restore,
    ScheduledRestart,
    AutoRecovery,
    ManagerSelfUpdate,
    InstanceStart,
    InstanceStop,
    InstanceRestart
}

public enum MaintenanceOperationOrigin
{
    Manual,
    Automatic
}

public enum MaintenancePriority
{
    InterruptedRecovery = 100,
    ServerRecovery = 90,
    AuthorizedMaintenance = 80,
    ManualOperation = 70,
    ScheduledUpdate = 50,
    BackupAndCheck = 30
}

public enum MaintenanceOperationState
{
    Pending,
    WaitingForMaintenance,
    Preparing,
    BackingUp,
    StoppingServers,
    Applying,
    RestartingServers,
    Validating,
    Completed,
    Deferred,
    Failed,
    RollingBack,
    RolledBack,
    Quarantined,
    Cancelled,
    RecoveryRequired
}

public enum MaintenanceAccessClass
{
    ReadOnly,
    StagingPreparation,
    ProcessControl,
    ExclusiveBaseWrite
}

public sealed record MaintenanceProgressInfo(
    string PhaseLabel,
    double? Percent,
    string? Detail);

public sealed record InstanceMaintenanceSnapshot(
    string InstanceId,
    string InstanceName,
    int? ProcessId,
    Guid? RunId,
    long Generation,
    InstanceLifecycleState PreState,
    bool WasActive,
    bool WasStoppedManually,
    bool AutoRecoveryEnabled);

public sealed record MaintenancePolicy(
    bool OnlyWhenNoHumanPlayers = true,
    bool NeverAssumeUnknownPlayersZero = true,
    bool RequireExplicitAuthorizationForDestructive = true,
    IReadOnlyList<DayOfWeek>? AllowedDaysOfWeek = null,
    TimeOnly? WindowStartLocal = null,
    TimeOnly? WindowEndLocal = null,
    int MaxAttempts = 5,
    int BaseBackoffMinutes = 5,
    int MaxBackoffMinutes = 60,
    int AntiStarvationAgeBoostMinutes = 30,
    int NotifyBeforeStopSeconds = 0,
    string? TimeZoneId = null,
    int MaxDeferMinutes = 1440,
    ConnectedPlayersMaintenancePolicy ConnectedPlayersPolicy = ConnectedPlayersMaintenancePolicy.DeferUntilEmpty,
    bool AllowUrgentSecurityBypass = false,
    IReadOnlyList<int>? WarningScheduleSeconds = null,
    string? WarningMessageTemplate = null);

public sealed record MaintenanceOperationRequest(
    MaintenanceOperationKind Kind,
    MaintenanceOperationOrigin Origin,
    string Title,
    string BasePath,
    IReadOnlyList<string> AffectedInstanceIds,
    MaintenancePriority? PriorityOverride = null,
    IReadOnlyList<string>? Dependencies = null,
    string? DeduplicationKey = null,
    string? PayloadJson = null,
    bool? RequiresValidationOverride = null,
    bool ForceAuthorization = false,
    bool AllowNestedWithinActiveLease = false,
    bool IsInstanceScopedOnly = false);

public sealed record MaintenanceOperationRecord(
    string Id,
    string DeduplicationKey,
    MaintenanceOperationKind Kind,
    MaintenanceOperationOrigin Origin,
    string Title,
    string BasePathNormalized,
    string DisplayBasePath,
    IReadOnlyList<string> AffectedInstanceIds,
    MaintenancePriority Priority,
    MaintenanceOperationState State,
    IReadOnlyList<string> Dependencies,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? CompletedUtc,
    int AttemptCount,
    int MaxAttempts,
    DateTimeOffset? NextAttemptUtc,
    MaintenanceProgressInfo Progress,
    string? ResultSummary,
    string? FailureReason,
    string? DeferReason,
    string? BackupReference,
    string? RecoveryReference,
    string? BatchGroupId,
    IReadOnlyList<InstanceMaintenanceSnapshot>? PreMaintenanceInstances,
    string? PayloadJson,
    bool RequiresValidation,
    bool IsInstanceScopedOnly = false);

public sealed record MaintenanceStoreDocument(
    int SchemaVersion,
    MaintenancePolicy Policy,
    IReadOnlyList<MaintenanceOperationRecord> Queue,
    IReadOnlyList<MaintenanceOperationRecord> History,
    IReadOnlyDictionary<string, string> BlockedBasesRequiringRecovery);

public sealed record NormalizedBasePath(
    string CanonicalKey,
    string PhysicalPath,
    bool HadReparsePoints);

public sealed record CoordinatedMaintenanceBatch(
    string BatchGroupId,
    string BasePathCanonical,
    string BasePathPhysical,
    IReadOnlyList<MaintenanceOperationRecord> Operations,
    IReadOnlyList<string> CombinedAffectedInstanceIds,
    bool RequiresServerStop);

public sealed class MaintenanceExecutionContext : IAsyncDisposable
{
    private readonly Func<ValueTask> onDisposeAsync;
    private readonly Action<string>? authorizeInstanceStart;
    private int disposed;

    internal MaintenanceExecutionContext(
        string operationId,
        string baseCanonicalKey,
        string basePhysicalPath,
        IReadOnlyList<InstanceMaintenanceSnapshot> preSnapshots,
        IReadOnlyList<string> previouslyActiveInstanceIds,
        IReadOnlySet<string> authorizedStartInstanceIds,
        Func<MaintenanceOperationState, string, double?, string?, CancellationToken, Task> reportPhaseAsync,
        Func<CancellationToken, Task<IDisposable?>> acquirePhysicalLockAsync,
        Func<ValueTask> onDisposeAsync,
        Action<string>? authorizeInstanceStart = null)
    {
        OperationId = operationId;
        BaseCanonicalKey = baseCanonicalKey;
        BasePhysicalPath = basePhysicalPath;
        PreSnapshots = preSnapshots;
        PreviouslyActiveInstanceIds = previouslyActiveInstanceIds;
        AuthorizedStartInstanceIds = authorizedStartInstanceIds;
        ReportPhaseAsync = reportPhaseAsync;
        AcquirePhysicalLockAsync = acquirePhysicalLockAsync;
        this.onDisposeAsync = onDisposeAsync;
        this.authorizeInstanceStart = authorizeInstanceStart;
    }

    public void AuthorizeInstanceStart(string instanceId) => authorizeInstanceStart?.Invoke(instanceId);

    public string OperationId { get; }
    public string BaseCanonicalKey { get; }
    public string BasePhysicalPath { get; }
    public IReadOnlyList<InstanceMaintenanceSnapshot> PreSnapshots { get; }
    public IReadOnlyList<string> PreviouslyActiveInstanceIds { get; }
    public IReadOnlySet<string> AuthorizedStartInstanceIds { get; }
    internal Func<MaintenanceOperationState, string, double?, string?, CancellationToken, Task> ReportPhaseAsync { get; }
    internal Func<CancellationToken, Task<IDisposable?>> AcquirePhysicalLockAsync { get; }

    public Task ReportStateAsync(
        MaintenanceOperationState state,
        string phaseLabel,
        double? percent = null,
        string? detail = null,
        CancellationToken token = default) =>
        ReportPhaseAsync(state, phaseLabel, percent, detail, token);

    public Task<IDisposable?> AcquirePhysicalWriteLockAsync(CancellationToken token = default) =>
        AcquirePhysicalLockAsync(token);

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return ValueTask.CompletedTask;
        return onDisposeAsync();
    }
}
