using System.Collections.ObjectModel;
using CS2Servers.Core.Maintenance;

namespace CS2Servers.Core.Updates;

public enum ManagedComponentKind
{
    Cs2Base,
    SteamCmd,
    MetamodSource,
    CounterStrikeSharp,
    Cs2Fixes,
    Plugins,
    Workshop
}

public enum ComponentUpdateState
{
    UpToDate,
    UpdateAvailable,
    Checking,
    Downloading,
    WaitingForMaintenance,
    Updating,
    Validating,
    Incompatible,
    Failed,
    Restored,
    Unknown
}

public enum ComponentCompatibilityState
{
    Unknown,
    Compatible,
    Warning,
    Incompatible,
    DependencyMissing
}

public enum ComponentUpdatePolicy
{
    Manual,
    Automatic,
    Pinned
}

public static class ComponentUpdateLabels
{
    public static string ToDisplayName(this ManagedComponentKind kind) => kind switch
    {
        ManagedComponentKind.Cs2Base => "Base CS2",
        ManagedComponentKind.SteamCmd => "SteamCMD",
        ManagedComponentKind.MetamodSource => "Metamod:Source",
        ManagedComponentKind.CounterStrikeSharp => "CounterStrikeSharp",
        ManagedComponentKind.Cs2Fixes => "CS2Fixes",
        ManagedComponentKind.Plugins => "Plugins",
        ManagedComponentKind.Workshop => "Steam Workshop",
        _ => kind.ToString()
    };

    public static string ToOfficialSource(this ManagedComponentKind kind) => kind switch
    {
        ManagedComponentKind.Cs2Base => "Valve SteamCMD (AppID 730)",
        ManagedComponentKind.SteamCmd => "Valve SteamCDN / SteamCMD",
        ManagedComponentKind.MetamodSource => "alliedmodders/metamod-source",
        ManagedComponentKind.CounterStrikeSharp => "roflmuffin/CounterStrikeSharp",
        ManagedComponentKind.Cs2Fixes => "Source2ZE/CS2Fixes",
        ManagedComponentKind.Plugins => "GitHub Releases (Plugins)",
        ManagedComponentKind.Workshop => "Steam Web API / Workshop 730",
        _ => ""
    };

    public static int GetDefaultCheckIntervalMinutes(this ManagedComponentKind kind) => kind switch
    {
        ManagedComponentKind.Cs2Base => 15,
        ManagedComponentKind.SteamCmd => 1440,
        ManagedComponentKind.MetamodSource => 60,
        ManagedComponentKind.CounterStrikeSharp => 60,
        ManagedComponentKind.Cs2Fixes => 60,
        ManagedComponentKind.Plugins => 60,
        ManagedComponentKind.Workshop => 60,
        _ => 60
    };

    public static bool SupportsPinning(this ManagedComponentKind kind) =>
        kind is not ManagedComponentKind.Cs2Base and not ManagedComponentKind.SteamCmd;

    public static bool SupportsOptionalPolicy(this ManagedComponentKind kind, ComponentUpdatePolicy policy) =>
        policy != ComponentUpdatePolicy.Pinned || kind.SupportsPinning();

    public static string ToDisplayLabel(this ComponentUpdateState state) => state switch
    {
        ComponentUpdateState.UpToDate => "Atualizado",
        ComponentUpdateState.UpdateAvailable => "Atualização disponível",
        ComponentUpdateState.Checking => "A verificar",
        ComponentUpdateState.Downloading => "A descarregar",
        ComponentUpdateState.WaitingForMaintenance => "Aguardando manutenção",
        ComponentUpdateState.Updating => "A atualizar",
        ComponentUpdateState.Validating => "A validar",
        ComponentUpdateState.Incompatible => "Incompatível",
        ComponentUpdateState.Failed => "Falhou",
        ComponentUpdateState.Restored => "Restaurado",
        ComponentUpdateState.Unknown => "Estado desconhecido",
        _ => state.ToString()
    };

    public static string ToDisplayLabel(this ComponentCompatibilityState compatibility) => compatibility switch
    {
        ComponentCompatibilityState.Compatible => "Compatível",
        ComponentCompatibilityState.Warning => "Com aviso",
        ComponentCompatibilityState.Incompatible => "Incompatível",
        ComponentCompatibilityState.DependencyMissing => "Dependência em falta",
        ComponentCompatibilityState.Unknown => "Desconhecida",
        _ => compatibility.ToString()
    };

    public static string ToDisplayLabel(this ComponentUpdatePolicy policy) => policy switch
    {
        ComponentUpdatePolicy.Manual => "Manual",
        ComponentUpdatePolicy.Automatic => "Automática",
        ComponentUpdatePolicy.Pinned => "Fixada",
        _ => policy.ToString()
    };

    public static MaintenanceOperationKind ToMaintenanceOperationKind(this ManagedComponentKind kind) => kind switch
    {
        ManagedComponentKind.Cs2Base => MaintenanceOperationKind.Cs2BaseUpdate,
        ManagedComponentKind.SteamCmd => MaintenanceOperationKind.SteamCmdUpdate,
        ManagedComponentKind.MetamodSource or ManagedComponentKind.CounterStrikeSharp or ManagedComponentKind.Cs2Fixes => MaintenanceOperationKind.FrameworkUpdate,
        ManagedComponentKind.Plugins => MaintenanceOperationKind.PluginUpdate,
        ManagedComponentKind.Workshop => MaintenanceOperationKind.WorkshopUpdate,
        _ => MaintenanceOperationKind.Cs2BaseUpdate
    };
}

public sealed record ComponentUpdateRecord(
    ManagedComponentKind ComponentKind,
    string BaseCanonicalKey,
    string BasePhysicalPath,
    string DisplayName,
    string OfficialSource,
    string? InstalledVersion,
    string? LatestAvailableVersion,
    ComponentCompatibilityState CompatibilityState,
    string? CompatibilityDetail,
    ComponentUpdatePolicy Policy,
    string? PinnedVersion,
    bool AutomaticEnabled,
    int CheckIntervalMinutes,
    ComponentUpdateState State,
    bool UpdatePending,
    DateTimeOffset? LastCheckUtc,
    DateTimeOffset? NextCheckUtc,
    DateTimeOffset? LastUpdateUtc,
    string? LastResultSummary,
    int FailureCount,
    DateTimeOffset? BackoffUntilUtc,
    string? RecoveryState,
    bool RequiresUserAuthorization = true,
    IReadOnlyDictionary<string, string>? ExtraMetadata = null)
{
    public static ComponentUpdateRecord CreateInitial(
        ManagedComponentKind kind,
        string baseCanonicalKey,
        string basePhysicalPath,
        DateTimeOffset? nowUtc = null)
    {
        int interval = kind.GetDefaultCheckIntervalMinutes();
        return new ComponentUpdateRecord(
            ComponentKind: kind,
            BaseCanonicalKey: baseCanonicalKey,
            BasePhysicalPath: basePhysicalPath,
            DisplayName: kind.ToDisplayName(),
            OfficialSource: kind.ToOfficialSource(),
            InstalledVersion: null,
            LatestAvailableVersion: null,
            CompatibilityState: ComponentCompatibilityState.Unknown,
            CompatibilityDetail: "Ainda não verificado.",
            Policy: ComponentUpdatePolicy.Manual,
            PinnedVersion: null,
            AutomaticEnabled: false,
            CheckIntervalMinutes: interval,
            State: ComponentUpdateState.Unknown,
            UpdatePending: false,
            LastCheckUtc: null,
            NextCheckUtc: nowUtc,
            LastUpdateUtc: null,
            LastResultSummary: "Ainda não verificado.",
            FailureCount: 0,
            BackoffUntilUtc: null,
            RecoveryState: null,
            RequiresUserAuthorization: true,
            ExtraMetadata: new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)));
    }
}

public sealed record BaseUpdateSettings(
    string BaseCanonicalKey,
    bool AutomaticUpdatesEnabled = false,
    bool HasPriorityAlert = false,
    string? PriorityAlertMessage = null,
    DateTimeOffset? PriorityAlertUtc = null);

public sealed record ComponentUpdateHistoryEntry(
    string Id,
    ManagedComponentKind ComponentKind,
    string BaseCanonicalKey,
    string Action,
    ComponentUpdateState ResultingState,
    string? FromVersion,
    string? ToVersion,
    DateTimeOffset TimestampUtc,
    bool Succeeded,
    string Summary,
    bool RollbackTriggered = false,
    string? BackupReference = null);

public sealed record ComponentUpdateStoreDocument(
    int SchemaVersion,
    IReadOnlyDictionary<string, BaseUpdateSettings> BaseSettings,
    IReadOnlyList<ComponentUpdateRecord> Components,
    IReadOnlyList<ComponentUpdateHistoryEntry> RecentHistory);

public sealed record DashboardUpdateSummary(
    string BaseCs2Text,
    ComponentUpdateState BaseCs2State,
    string FrameworksText,
    ComponentUpdateState FrameworksState,
    string PluginsText,
    ComponentUpdateState PluginsState,
    string WorkshopText,
    ComponentUpdateState WorkshopState,
    int PendingUpdatesCount,
    bool IsMaintenanceActive,
    string? ActiveMaintenanceText,
    bool HasPriorityAlert,
    string? PriorityAlertText,
    DateTimeOffset? LastCheckedUtc,
    string LastCheckedDisplayText,
    int? ConfirmedPendingItemsCount = null,
    ComponentUpdateState? VerifiedFrameworksState = null,
    bool WorkshopHasAvailabilityWarning = false);
