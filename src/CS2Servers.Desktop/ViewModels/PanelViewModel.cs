using System.IO;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop.ViewModels;

public sealed class AddServerCardTile
{
    private AddServerCardTile() { }
    public static AddServerCardTile Instance { get; } = new();
}

public sealed record ActivityItem(DateTimeOffset Timestamp, string Category, string Message, string? InstanceId = null)
{
    public string TimeLabel => Timestamp.ToLocalTime().ToString("dd/MM HH:mm:ss");
    public string HeaderLine => $"{Category} · {TimeLabel}";
    public string CompactTime => Timestamp.ToLocalTime().ToString("HH:mm");
    public string ShellIcon => Category switch
    {
        "Backup" => "Backup",
        "Base CS2" => "Game",
        "Extensões" => "Plugin",
        "Atualizações" or "Recuperação" => "Update",
        "Ligação" => "Link",
        "Automatização" or "Histórico" => "Clock",
        "Ciclo de vida" when Message.StartsWith("Arranque", StringComparison.Ordinal) => "Play",
        "Ciclo de vida" when Message.StartsWith("Paragem", StringComparison.Ordinal) => "Stop",
        "Ciclo de vida" when Message.StartsWith("Reinício", StringComparison.Ordinal) => "Update",
        "Ciclo de vida" => "Server",
        "RCON" => "Worker",
        _ => "Pulse"
    };
    public string CompactMessage => Message.StartsWith("Verificação integrada de atualizações concluída", StringComparison.Ordinal)
        || Message == "Verificação de atualizações concluída." ? "Atualizações verificadas." : Message;
    public string ShellDetails => $"{HeaderLine}\n{Message}";
}

public sealed record UnifiedConsoleLine(
    DateTimeOffset TimestampUtc,
    string Category,
    string FormattedText,
    string VisualKind);

public sealed partial class PanelViewModel : ObservableObject, IDisposable
{
    private const int MaxActivityFeedEntries = 24;
    private const int MaxUnifiedConsoleLines = 400;

    private readonly Func<string, CancellationToken, Task<CatalogReadResult>> read;
    private readonly MapArtworkService artworkService;
    private readonly bool ownsArtworkService;
    private CancellationTokenSource? current;
    private readonly Dictionary<string, InstanceViewModel> byId = new(StringComparer.Ordinal);
    private IReadOnlyList<InstanceViewModel> all = [];
    private InstanceViewModel? selected;
    private string query = "";
    private string emptyMessage = "";
    private string logQuery = "";
    private bool isLogsPaused;
    private IReadOnlyList<string> visibleLogs = [];
    private IReadOnlyList<InstanceLogEntry> rawLogEntries = [];
    private string logStatusText = "Sem mensagens";
    private string managerMetricsText = "";
    private string clipboardNotice = "";

    private string consoleQuery = "";
    private ConsoleFilterMode consoleFilterMode = ConsoleFilterMode.All;
    private bool isConsoleAutoScrollEnabled = true;
    private string consoleCommandInput = "";
    private string sayMessageInput = "";
    private bool isRconBusy;
    private IReadOnlyList<ConsoleEntry> consoleEntries = [];
    private IReadOnlyList<UnifiedConsoleLine> filteredConsoleLines = [];
    private IReadOnlyList<string> commandHistory = [];
    private int historyCursor = -1;
    private string draftBeforeHistory = "";
    private IReadOnlyList<string> availableCfgs = [];
    private string selectedCfg = "";
    private string selectedQuickMap = "de_mirage";

    private string playerSearchQuery = "";
    private PlayerTypeFilter playerTypeFilter = PlayerTypeFilter.All;
    private IReadOnlyList<ConnectedPlayer> filteredPlayers = [];

    private NavSection activeSection = NavSection.Dashboard;
    private NavSection serverDetailReturnSection = NavSection.Dashboard;
    private bool isSidebarCollapsed;
    private bool isRightPanelVisible = true;
    private string cs2BaseSummaryText = "Não verificado";
    private string cs2BaseRootText = "";
    private string cs2BaseStatusBadgeText = "Não verificado";
    private string cs2BaseBuildBadgeText = "";
    private bool isCs2BaseVerifiedState;
    private string frameworksSummaryText = "Não verificado";
    private string accessModeText = "Só de leitura";
    private readonly List<(ActivityItem Item, long Seq)> activityBuffer = [];
    private long activitySequence;
    private IReadOnlyList<ActivityItem> activityFeed = [];
    private IReadOnlyList<ActivityItem> selectedInstanceActivities = [];
    private IReadOnlyList<string> recentActivities = [];

    private string selectedNextAutomationText = "Nenhuma tarefa agendada";
    private string selectedLastBackupText = "Nenhum backup registado";
    private string selectedInstanceAlertsText = "Sem alertas ativos";

    private string dashboardQuery = "";
    private DashboardStatusFilter dashboardStatusFilter = DashboardStatusFilter.All;
    private DashboardSortMode dashboardSortMode = DashboardSortMode.Name;
    private DashboardViewMode dashboardViewMode = DashboardViewMode.Grid;
    private int dashboardColumns = 3;
    private int detailKpiColumns = 4;
    private int detailOverviewColumns = 2;
    private int detailSettingsColumns = 2;
    private IReadOnlyList<InstanceViewModel> dashboardInstances = [];
    private IReadOnlyList<object> dashboardGridItems = [AddServerCardTile.Instance];

    private string managerCpuText = "Desconhecido";
    private string managerRamText = "Desconhecido";
    private string managerUiLatencyText = "Desconhecido";
    private string systemHealthSummaryText = "Estável";

    private string updateCs2StatusText = "Não verificado";
    private string updateMetamodStatusText = "Não verificado";
    private string updateCssStatusText = "Não verificado";
    private string updateFrameworksStatusText = "Não verificado";
    private string updatePluginsStatusText = "Não verificado";
    private string updateWorkshopStatusText = "Não verificado";
    private string updatePendingSummaryText = "0 atualização(ões) pendente(s)";
    private int updatePendingCount;
    private bool isMaintenanceActive;
    private string activeMaintenanceStatusText = "";
    private bool hasUpdatePriorityAlert;
    private string updatePriorityAlertText = "";
    private string updatesLastCheckedText = "Ainda não verificado";
    private bool isCheckingUpdates;

    private bool isWorkerModeEnabled;
    private bool isWorkerConnected;
    private WorkerStatusDto? workerStatus;
    private AutonomousSettingsDto autonomousSettings = AutonomousSettingsStore.CreateDefaults();
    private double? workerIpcLatencyMs;
    private string workerStateBadgeText = "Modo local";
    private string managerUpdateSummaryText = "Não verificado";
    private SelfUpdateStatusDto? latestSelfUpdateStatus;

    private bool isNotificationCenterOpen;
    private int unreadNotificationsCount;
    private SystemHealthState systemHealthState = SystemHealthState.Unknown;
    private string systemHealthTitle = "Estado desconhecido";
    private string systemHealthReason = "A aguardar sincronização inicial com o Worker.";
    private string systemHealthFreshnessText = "Sem dados recentes";
    private string systemHealthTargetModule = "Settings";
    private string dashboardWorkerSummaryText = "Desconhecido";
    private string dashboardWorkerSubtitle = "A aguardar ligação ao Worker";
    private string dashboardUpdatesSummaryText = "Desconhecido";
    private string dashboardUpdatesSubtitle = "Sem verificação recente";
    private string dashboardMaintAlertsSummaryText = "Sem dados";
    private string dashboardMaintAlertsSubtitle = "Sem janela configurada";
    private string dashboardLastBackupSummaryText = "Desconhecido";
    private string dashboardLastBackupSubtitle = "Nenhum backup registado";
    private GovernanceSettingsDto? latestGovernanceSettings;
    private ComponentUpdateStoreDocument? latestComponentUpdatesDocument;

    public event Action? GovernanceStateUpdated;

    public PanelViewModel() : this((path, token) =>
        Task.Run(() => InstanceCatalogReader.ReadAsync(path, token), token), null) { }

    public PanelViewModel(Func<string, CancellationToken, Task<CatalogReadResult>> read, MapArtworkService? artworkService = null)
    {
        this.read = read;
        ownsArtworkService = artworkService is null;
        RefreshShellUpdates();
        this.artworkService = artworkService ?? new MapArtworkService();
    }

    public MapArtworkService ArtworkService => artworkService;

    public IReadOnlyList<InstanceViewModel> AllInstances => all;
    public IReadOnlyList<InstanceViewModel> VisibleInstances { get; private set; } = [];
    public IReadOnlyList<InstanceViewModel> DashboardInstances
    {
        get => dashboardInstances;
        private set => Set(ref dashboardInstances, value);
    }

    public IReadOnlyList<object> DashboardGridItems
    {
        get => dashboardGridItems;
        private set => Set(ref dashboardGridItems, value);
    }

    public IReadOnlyList<CatalogDiagnostic> Diagnostics { get; private set; } = [];
    public string Source { get; private set; } = "Demonstração";
    public bool IsDemo { get; private set; } = true;
    public string Notice { get; private set; } = "";
    public string Placeholder => all.Count == 0 ? emptyMessage : "Sem resultados para a pesquisa.";
    public string Count => VisibleInstances.Count == all.Count
        ? all.Count.ToString() : $"{VisibleInstances.Count} / {all.Count}";

    public IReadOnlyList<string> QuickMaps { get; } =
    [
        "de_dust2", "de_mirage", "de_inferno", "de_nuke", "de_ancient", "de_anubis", "de_vertigo"
    ];

    public event Action? SelectedChanged;
    public event Action? ConsoleFilterChanged;

    public InstanceViewModel? Selected
    {
        get => selected;
        set
        {
            if (Set(ref selected, value))
            {
                historyCursor = -1;
                draftBeforeHistory = "";
                if (value is not null)
                    SelectedQuickMap = value.Data.Map;
                RebuildFilteredPlayers();
                RebuildSelectedInstanceActivities();
                Notify(nameof(ActiveSectionTitle));
                Notify(nameof(ActiveSectionSubtitle));
                SelectedChanged?.Invoke();
            }
        }
    }

    public void OpenServerDetail(InstanceViewModel instance, NavSection returnTo)
    {
        if (returnTo != NavSection.ServerDetail)
            ServerDetailReturnSection = returnTo;
        Selected = instance;
        ActiveSection = NavSection.ServerDetail;
    }

    public void ReturnFromServerDetail()
    {
        ActiveSection = ServerDetailReturnSection == NavSection.ServerDetail
            ? NavSection.Servers
            : ServerDetailReturnSection;
    }

    public string Query
    {
        get => query;
        set
        {
            if (Set(ref query, value))
                Filter();
        }
    }

    public string DashboardQuery
    {
        get => dashboardQuery;
        set
        {
            if (Set(ref dashboardQuery, value))
                ApplyDashboardFilterAndSort();
        }
    }

    public DashboardStatusFilter DashboardStatusFilter
    {
        get => dashboardStatusFilter;
        set
        {
            if (Set(ref dashboardStatusFilter, value))
                ApplyDashboardFilterAndSort();
        }
    }

    public DashboardSortMode DashboardSortMode
    {
        get => dashboardSortMode;
        set
        {
            if (Set(ref dashboardSortMode, value))
                ApplyDashboardFilterAndSort();
        }
    }

    public DashboardViewMode DashboardViewMode
    {
        get => dashboardViewMode;
        set
        {
            if (Set(ref dashboardViewMode, value))
            {
                Notify(nameof(IsDashboardGridMode));
                Notify(nameof(IsDashboardListMode));
            }
        }
    }

    public bool IsDashboardGridMode => DashboardViewMode == DashboardViewMode.Grid;
    public bool IsDashboardListMode => DashboardViewMode == DashboardViewMode.List;

    public int DashboardColumns
    {
        get => dashboardColumns;
        set => Set(ref dashboardColumns, Math.Max(1, value));
    }

    public int DetailKpiColumns
    {
        get => detailKpiColumns;
        set => Set(ref detailKpiColumns, Math.Max(1, value));
    }

    public int DetailOverviewColumns
    {
        get => detailOverviewColumns;
        set => Set(ref detailOverviewColumns, Math.Max(1, value));
    }

    public int DetailSettingsColumns
    {
        get => detailSettingsColumns;
        set => Set(ref detailSettingsColumns, Math.Max(1, value));
    }

    public bool HasDashboardFilteredEmpty => all.Count > 0 && DashboardInstances.Count == 0;
    public string DashboardFilterSummary => DashboardInstances.Count == all.Count
        ? $"{all.Count} servidor(es)"
        : $"{DashboardInstances.Count} de {all.Count}";

    public string LogQuery
    {
        get => logQuery;
        set
        {
            if (Set(ref logQuery, value))
                SelectedChanged?.Invoke();
        }
    }

    public bool IsLogsPaused
    {
        get => isLogsPaused;
        set
        {
            if (Set(ref isLogsPaused, value))
                Notify(nameof(PauseLogsLabel));
        }
    }

    public string PauseLogsLabel => IsLogsPaused ? "Retomar" : "Pausar";

    public IReadOnlyList<string> VisibleLogs
    {
        get => visibleLogs;
        private set => Set(ref visibleLogs, value);
    }

    public string LogStatusText
    {
        get => logStatusText;
        private set => Set(ref logStatusText, value);
    }

    public string ManagerMetricsText
    {
        get => managerMetricsText;
        internal set => Set(ref managerMetricsText, value);
    }

    public string ManagerCpuText
    {
        get => managerCpuText;
        internal set => Set(ref managerCpuText, value);
    }

    public string ManagerRamText
    {
        get => managerRamText;
        internal set => Set(ref managerRamText, value);
    }

    public string ManagerUiLatencyText
    {
        get => managerUiLatencyText;
        internal set => Set(ref managerUiLatencyText, value);
    }

    public string SystemHealthSummaryText
    {
        get => systemHealthSummaryText;
        internal set => Set(ref systemHealthSummaryText, value);
    }

    public string UpdateCs2StatusText
    {
        get => updateCs2StatusText;
        internal set => Set(ref updateCs2StatusText, value);
    }

    public string UpdateMetamodStatusText
    {
        get => updateMetamodStatusText;
        internal set => Set(ref updateMetamodStatusText, value);
    }

    public string UpdateCssStatusText
    {
        get => updateCssStatusText;
        internal set => Set(ref updateCssStatusText, value);
    }

    public string UpdatePluginsStatusText
    {
        get => updatePluginsStatusText;
        internal set => Set(ref updatePluginsStatusText, value);
    }

    public string UpdateFrameworksStatusText
    {
        get => updateFrameworksStatusText;
        internal set => Set(ref updateFrameworksStatusText, value);
    }

    public string UpdateWorkshopStatusText
    {
        get => updateWorkshopStatusText;
        internal set => Set(ref updateWorkshopStatusText, value);
    }

    public string UpdatePendingSummaryText
    {
        get => updatePendingSummaryText;
        internal set => Set(ref updatePendingSummaryText, value);
    }

    public int UpdatePendingCount
    {
        get => updatePendingCount;
        internal set => Set(ref updatePendingCount, value);
    }

    public bool IsMaintenanceActive
    {
        get => isMaintenanceActive;
        internal set => Set(ref isMaintenanceActive, value);
    }

    public string ActiveMaintenanceStatusText
    {
        get => activeMaintenanceStatusText;
        internal set => Set(ref activeMaintenanceStatusText, value);
    }

    public bool HasUpdatePriorityAlert
    {
        get => hasUpdatePriorityAlert;
        internal set => Set(ref hasUpdatePriorityAlert, value);
    }

    public string UpdatePriorityAlertText
    {
        get => updatePriorityAlertText;
        internal set => Set(ref updatePriorityAlertText, value);
    }

    public bool IsNotificationCenterOpen
    {
        get => isNotificationCenterOpen;
        set => Set(ref isNotificationCenterOpen, value);
    }

    public int UnreadNotificationsCount
    {
        get => unreadNotificationsCount;
        internal set
        {
            if (Set(ref unreadNotificationsCount, value))
                Notify(nameof(HasUnreadNotifications));
        }
    }

    public bool HasUnreadNotifications => UnreadNotificationsCount > 0;

    public SystemHealthState SystemHealthState
    {
        get => systemHealthState;
        internal set
        {
            if (Set(ref systemHealthState, value))
            {
                Notify(nameof(IsSystemHealthOperational));
                Notify(nameof(IsSystemHealthWarning));
                Notify(nameof(IsSystemHealthCritical));
                Notify(nameof(IsSystemHealthMaintenance));
                Notify(nameof(IsSystemHealthUnknown));
            }
        }
    }

    public bool IsSystemHealthOperational => SystemHealthState == SystemHealthState.Operational;
    public bool IsSystemHealthWarning => SystemHealthState is SystemHealthState.OperationalWithWarnings or SystemHealthState.AttentionRequired;
    public bool IsSystemHealthCritical => SystemHealthState is SystemHealthState.CriticalFailure or SystemHealthState.WorkerUnavailable;
    public bool IsSystemHealthMaintenance => SystemHealthState == SystemHealthState.MaintenanceInProgress;
    public bool IsSystemHealthUnknown => SystemHealthState == SystemHealthState.Unknown;

    public string SystemHealthTitle
    {
        get => systemHealthTitle;
        internal set => Set(ref systemHealthTitle, value);
    }

    public string SystemHealthReason
    {
        get => systemHealthReason;
        internal set => Set(ref systemHealthReason, value);
    }

    public string SystemHealthFreshnessText
    {
        get => systemHealthFreshnessText;
        internal set => Set(ref systemHealthFreshnessText, value);
    }

    public string SystemHealthTargetModule
    {
        get => systemHealthTargetModule;
        internal set => Set(ref systemHealthTargetModule, value);
    }

    public string DashboardWorkerSummaryText
    {
        get => dashboardWorkerSummaryText;
        internal set => Set(ref dashboardWorkerSummaryText, value);
    }

    public string DashboardWorkerSubtitle
    {
        get => dashboardWorkerSubtitle;
        internal set => Set(ref dashboardWorkerSubtitle, value);
    }

    public string DashboardUpdatesSummaryText
    {
        get => dashboardUpdatesSummaryText;
        internal set => Set(ref dashboardUpdatesSummaryText, value);
    }

    public string DashboardUpdatesSubtitle
    {
        get => dashboardUpdatesSubtitle;
        internal set => Set(ref dashboardUpdatesSubtitle, value);
    }

    public string DashboardMaintAlertsSummaryText
    {
        get => dashboardMaintAlertsSummaryText;
        internal set => Set(ref dashboardMaintAlertsSummaryText, value);
    }

    public string DashboardMaintAlertsSubtitle
    {
        get => dashboardMaintAlertsSubtitle;
        internal set => Set(ref dashboardMaintAlertsSubtitle, value);
    }

    public string DashboardLastBackupSummaryText
    {
        get => dashboardLastBackupSummaryText;
        internal set => Set(ref dashboardLastBackupSummaryText, value);
    }

    public string DashboardLastBackupSubtitle
    {
        get => dashboardLastBackupSubtitle;
        internal set => Set(ref dashboardLastBackupSubtitle, value);
    }

    public GovernanceSettingsDto? LatestGovernanceSettings
    {
        get => latestGovernanceSettings;
        internal set
        {
            if (Set(ref latestGovernanceSettings, value))
                GovernanceStateUpdated?.Invoke();
        }
    }

    public ComponentUpdateStoreDocument? LatestComponentUpdatesDocument
    {
        get => latestComponentUpdatesDocument;
        internal set
        {
            if (Set(ref latestComponentUpdatesDocument, value))
                GovernanceStateUpdated?.Invoke();
        }
    }

    public void ApplySystemHealth(SystemHealthSummaryDto? summary, bool isDataFresh = true)
    {
        if (summary is null)
        {
            SystemHealthState = IsWorkerModeEnabled && !IsWorkerConnected
                ? SystemHealthState.WorkerUnavailable
                : SystemHealthState.Unknown;
            SystemHealthTitle = SystemHealthState == SystemHealthState.WorkerUnavailable
                ? "Worker indisponível"
                : "Estado desconhecido";
            SystemHealthReason = SystemHealthState == SystemHealthState.WorkerUnavailable
                ? "Sem ligação IPC ao serviço autónomo."
                : "Ainda não existem dados operacionais recentes.";
            SystemHealthFreshnessText = "Sem dados recentes";
            SystemHealthTargetModule = "Settings";
            SystemHealthSummaryText = SystemHealthTitle;
            NotifyShellHealth();
            return;
        }

        SystemHealthState = summary.State;
        SystemHealthTitle = summary.Title;
        SystemHealthReason = summary.Reason;
        SystemHealthTargetModule = summary.RecommendedTarget;
        UnreadNotificationsCount = summary.UnreadNotificationsCount;
        SystemHealthFreshnessText = isDataFresh
            ? $"Atualizado {summary.DataCapturedAtUtc.ToLocalTime():HH:mm:ss}"
            : $"Dados antigos ({summary.DataCapturedAtUtc.ToLocalTime():dd/MM HH:mm})";
        SystemHealthSummaryText = summary.Title;
        NotifyShellHealth();
    }

    public void ApplyNotificationSummary(NotificationQueryResponse? resp)
    {
        if (resp is null) return;
        UnreadNotificationsCount = resp.UnreadCount;
        int activeTotal = resp.ActiveCriticalCount + resp.ActiveErrorCount + resp.ActiveWarningCount;
        dashboardAlertCount = activeTotal;
        DashboardMaintAlertsSummaryText = IsMaintenanceActive
            ? "Manutenção ativa"
            : (activeTotal > 0 ? $"{activeTotal} alerta(s) ativo(s)" : "0 alertas ativos");
        NotifyShellAlerts();
    }

    public void ApplyUpdateSummary(DashboardUpdateSummary summary)
    {
        latestDashboardUpdateSummary = summary;
        UpdateCs2StatusText = summary.BaseCs2Text;
        UpdateFrameworksStatusText = summary.FrameworksText;
        UpdatePluginsStatusText = summary.PluginsText;
        UpdateWorkshopStatusText = summary.WorkshopText;
        UpdatePendingCount = summary.PendingUpdatesCount;
        UpdatePendingSummaryText = summary.PendingUpdatesCount > 0
            ? $"{summary.PendingUpdatesCount} atualização(ões) pendente(s)"
            : "Sem atualizações pendentes";
        IsMaintenanceActive = summary.IsMaintenanceActive;
        ActiveMaintenanceStatusText = summary.ActiveMaintenanceText ?? "";
        HasUpdatePriorityAlert = summary.HasPriorityAlert;
        UpdatePriorityAlertText = summary.PriorityAlertText ?? "";
        UpdatesLastCheckedText = summary.LastCheckedDisplayText;

        DashboardUpdatesSummaryText = summary.PendingUpdatesCount > 0
            ? $"{summary.PendingUpdatesCount} pendente(s)"
            : "Atualizado";
        DashboardUpdatesSubtitle = summary.HasPriorityAlert && !string.IsNullOrWhiteSpace(summary.PriorityAlertText)
            ? summary.PriorityAlertText
            : $"CS2: {summary.BaseCs2Text} · Ext: {summary.FrameworksText}";
        RefreshShellUpdates();
        NotifyShellAlerts();
    }

    public string UpdatesLastCheckedText
    {
        get => updatesLastCheckedText;
        internal set => Set(ref updatesLastCheckedText, value);
    }

    public bool IsCheckingUpdates
    {
        get => isCheckingUpdates;
        internal set
        {
            if (Set(ref isCheckingUpdates, value))
            {
                Notify(nameof(CheckUpdatesButtonText));
                RefreshShellUpdates();
            }
        }
    }

    public string CheckUpdatesButtonText => IsCheckingUpdates ? "A verificar…" : "Verificar agora";

    public event Action? WorkerStateUpdated;
    public event Action? SelfUpdateStatusUpdated;

    public string ManagerUpdateSummaryText
    {
        get => managerUpdateSummaryText;
        internal set => Set(ref managerUpdateSummaryText, value);
    }

    public SelfUpdateStatusDto? LatestSelfUpdateStatus
    {
        get => latestSelfUpdateStatus;
        private set => Set(ref latestSelfUpdateStatus, value);
    }

    public void ApplySelfUpdateStatus(SelfUpdateStatusDto? status)
    {
        LatestSelfUpdateStatus = status;
        if (status is null)
        {
            ManagerUpdateSummaryText = IsWorkerModeEnabled && !IsWorkerConnected ? "Worker desligado" : "Não verificado";
        }
        else
        {
            ManagerUpdateSummaryText = status.OperationState switch
            {
                SelfUpdateOperationState.Available when !string.IsNullOrWhiteSpace(status.AvailableVersion) => $"v{status.AvailableVersion} disponível",
                SelfUpdateOperationState.Prepared when !string.IsNullOrWhiteSpace(status.AvailableVersion) => $"Preparada (v{status.AvailableVersion})",
                SelfUpdateOperationState.Downloading => "A descarregar…",
                SelfUpdateOperationState.Verifying => "A verificar…",
                SelfUpdateOperationState.WaitingForMaintenance => "A aguardar manutenção",
                SelfUpdateOperationState.StoppingComponents or SelfUpdateOperationState.Applying or SelfUpdateOperationState.StartingWorker or SelfUpdateOperationState.Validating => "A atualizar gestor…",
                SelfUpdateOperationState.RollingBack => "A reverter…",
                SelfUpdateOperationState.RolledBack => "Revertida",
                SelfUpdateOperationState.Quarantined => "Em quarentena",
                SelfUpdateOperationState.RecoveryRequired => "Recuperação pendente",
                SelfUpdateOperationState.Failed => "Falhou",
                _ => status.SignatureStatus == SignatureStatus.ChannelNotConfigured
                    ? "Canal não configurado"
                    : "Atualizado"
            };
        }
        RefreshShellUpdates();
        SelfUpdateStatusUpdated?.Invoke();
    }

    public bool IsWorkerModeEnabled
    {
        get => isWorkerModeEnabled;
        internal set
        {
            if (Set(ref isWorkerModeEnabled, value))
            {
                NotifyShellWorker();
                Notify(nameof(WorkerIpcChipText));
                Notify(nameof(IsWorkerIpcChipActive));
            }
        }
    }

    public bool IsWorkerConnected
    {
        get => isWorkerConnected;
        internal set
        {
            if (Set(ref isWorkerConnected, value))
            {
                Notify(nameof(WorkerIpcChipText));
                Notify(nameof(IsWorkerIpcChipActive));
            }
        }
    }

    public string WorkerIpcChipText => IsWorkerConnected
        ? "Worker IPC Ativo"
        : (IsWorkerModeEnabled ? "Worker IPC Offline" : "Modo local (sem Worker)");

    public bool IsWorkerIpcChipActive => IsWorkerConnected;

    public WorkerStatusDto? WorkerStatus
    {
        get => workerStatus;
        private set => Set(ref workerStatus, value);
    }

    public AutonomousSettingsDto AutonomousSettings
    {
        get => autonomousSettings;
        internal set => Set(ref autonomousSettings, value);
    }

    public double? WorkerIpcLatencyMs
    {
        get => workerIpcLatencyMs;
        internal set
        {
            if (Set(ref workerIpcLatencyMs, value))
                Notify(nameof(WorkerIpcLatencyText));
        }
    }

    public string WorkerIpcLatencyText => WorkerIpcLatencyMs is double ms ? $"{ms:F1} ms" : "Desconhecido";

    public string WorkerStateBadgeText
    {
        get => workerStateBadgeText;
        private set => Set(ref workerStateBadgeText, value);
    }

    public string ClipboardNotice
    {
        get => clipboardNotice;
        internal set => Set(ref clipboardNotice, value);
    }

    public NavSection ServerDetailReturnSection
    {
        get => serverDetailReturnSection;
        private set
        {
            if (Set(ref serverDetailReturnSection, value))
                Notify(nameof(BackButtonLabel));
        }
    }

    public NavSection ActiveSection
    {
        get => activeSection;
        set
        {
            if (Set(ref activeSection, value))
            {
                Notify(nameof(IsDashboardActive));
                Notify(nameof(IsServersActive));
                Notify(nameof(IsSettingsActive));
                Notify(nameof(IsServerDetailActive));
                Notify(nameof(IsCs2BaseActive));
                Notify(nameof(IsMapsWorkshopActive));
                Notify(nameof(IsExtensionsActive));
                Notify(nameof(HideGlobalRightPanel));
                Notify(nameof(IsAutomationsActive));
                Notify(nameof(IsBackupsActive));
                Notify(nameof(IsHistoryActive));
                Notify(nameof(IsIntegrationsActive));
                Notify(nameof(IsGlobalRightPanelActive));
                Notify(nameof(ActiveSectionTitle));
                Notify(nameof(ActiveSectionSubtitle));
                Notify(nameof(DashboardNavTag));
                Notify(nameof(ServersNavTag));
                Notify(nameof(Cs2BaseNavTag));
                Notify(nameof(MapsWorkshopNavTag));
                Notify(nameof(ExtensionsNavTag));
                Notify(nameof(AutomationsNavTag));
                Notify(nameof(BackupsNavTag));
                Notify(nameof(HistoryNavTag));
                Notify(nameof(IntegrationsNavTag));
                Notify(nameof(SettingsNavTag));
                Notify(nameof(BackButtonLabel));
            }
        }
    }

    public bool IsDashboardActive => ActiveSection == NavSection.Dashboard;
    public bool IsServersActive => ActiveSection == NavSection.Servers;
    public bool IsSettingsActive => ActiveSection == NavSection.Settings;
    public bool IsServerDetailActive => ActiveSection == NavSection.ServerDetail;
    public bool IsCs2BaseActive => ActiveSection == NavSection.Cs2Base;
    public bool IsMapsWorkshopActive => ActiveSection == NavSection.MapsWorkshop;
    public bool IsExtensionsActive => ActiveSection == NavSection.Extensions;
    public bool IsIntegrationsActive => ActiveSection == NavSection.Integrations;
    public bool HideGlobalRightPanel => IsExtensionsActive || IsCs2BaseActive || IsSettingsActive || IsIntegrationsActive;
    public bool IsAutomationsActive => ActiveSection == NavSection.Automations;
    public bool IsBackupsActive => ActiveSection == NavSection.Backups;
    public bool IsHistoryActive => ActiveSection == NavSection.History;
    public bool IsGlobalRightPanelActive => ActiveSection != NavSection.ServerDetail && ActiveSection != NavSection.Extensions && ActiveSection != NavSection.Integrations;

    public string AppVersionDisplayText => $"{AppMetadata.ProductName} · v{AppMetadata.Version} ({AppMetadata.Platform})";
    public string AppVersionShortBadgeText => $"v{AppMetadata.Version}";
    public string AppPlatformBadgeText => AppMetadata.Platform;
    public string ProfileDirectoryText => AppMetadata.GetProfileDirectory();

    public string BackButtonLabel => ServerDetailReturnSection == NavSection.Dashboard
        ? "Voltar ao Dashboard"
        : "Voltar aos servidores";

    public string? DashboardNavTag => IsDashboardActive ? "Active" : null;
    public string? ServersNavTag => (IsServersActive || IsServerDetailActive) ? "Active" : null;
    public string? Cs2BaseNavTag => IsCs2BaseActive ? "Active" : null;
    public string? MapsWorkshopNavTag => IsMapsWorkshopActive ? "Active" : null;
    public string? ExtensionsNavTag => IsExtensionsActive ? "Active" : null;
    public string? AutomationsNavTag => IsAutomationsActive ? "Active" : null;
    public string? BackupsNavTag => IsBackupsActive ? "Active" : null;
    public string? HistoryNavTag => IsHistoryActive ? "Active" : null;
    public string? IntegrationsNavTag => IsIntegrationsActive ? "Active" : null;
    public string? SettingsNavTag => IsSettingsActive ? "Active" : null;

    public string ActiveSectionTitle => ActiveSection switch
    {
        NavSection.Dashboard => "Dashboard",
        NavSection.Servers => "Servidores",
        NavSection.Settings => "Configurações",
        NavSection.ServerDetail => Selected?.Data.Name ?? "Gestão do servidor",
        NavSection.Cs2Base => "Base CS2 e SteamCMD",
        NavSection.MapsWorkshop => "Mapas e Steam Workshop",
        NavSection.Extensions => "Plugins e Extensões",
        NavSection.Automations => "Automatizações e Agendador",
        NavSection.Backups => "Backups e Recuperação",
        NavSection.History => "Histórico Unificado",
        NavSection.Integrations => "Integrações",
        _ => "CS2 Servers V2"
    };

    public string ActiveSectionSubtitle => ActiveSection switch
    {
        NavSection.Dashboard => "Visão geral dos servidores",
        NavSection.Servers => "Diretório de instâncias e acesso rápido à gestão",
        NavSection.Settings => "Centro unificado de autonomia, atualizações, manutenção, alertas e diagnósticos",
        NavSection.ServerDetail => "Administração individual, consola RCON, jogadores e configuração",
        NavSection.Cs2Base => "Instalação, atualização, integridade do AppID 730 e consola SteamCMD",
        NavSection.MapsWorkshop => "Catálogo de mapas, transferências Steam Workshop e rotações por instância",
        NavSection.Extensions => "Metamod:Source, CounterStrikeSharp, plugins partilhados e configurações",
        NavSection.Automations => "Agenda central de tarefas, monitorização e recuperação automática",
        NavSection.Backups => "Backups locais DPAPI, exportação encriptada AES-256-GCM e restauro",
        NavSection.History => "Auditoria cronológica de arranques, atualizações, manutenção, plugins e backups",
        NavSection.Integrations => "Sincronização automática de IP:porta e estado com o Dotrak e outros sites",
        _ => ""
    };

    public bool IsSidebarCollapsed
    {
        get => isSidebarCollapsed;
        set => Set(ref isSidebarCollapsed, value);
    }

    public bool IsRightPanelVisible
    {
        get => isRightPanelVisible;
        set => Set(ref isRightPanelVisible, value);
    }

    public string Cs2BaseSummaryText
    {
        get => cs2BaseSummaryText;
        internal set => Set(ref cs2BaseSummaryText, value);
    }

    public string Cs2BaseRootText
    {
        get => cs2BaseRootText;
        internal set
        {
            if (Set(ref cs2BaseRootText, value))
                Notify(nameof(CanOpenCs2BaseFolder));
        }
    }

    public string Cs2BaseStatusBadgeText
    {
        get => cs2BaseStatusBadgeText;
        internal set => Set(ref cs2BaseStatusBadgeText, value);
    }

    public string Cs2BaseBuildBadgeText
    {
        get => cs2BaseBuildBadgeText;
        internal set
        {
            if (Set(ref cs2BaseBuildBadgeText, value))
                Notify(nameof(HasCs2BaseBuildBadge));
        }
    }

    public bool IsCs2BaseVerifiedState
    {
        get => isCs2BaseVerifiedState;
        internal set => Set(ref isCs2BaseVerifiedState, value);
    }

    public bool HasCs2BaseBuildBadge => !string.IsNullOrWhiteSpace(cs2BaseBuildBadgeText);

    public bool CanOpenCs2BaseFolder =>
        !string.IsNullOrWhiteSpace(cs2BaseRootText) && System.IO.Path.IsPathFullyQualified(cs2BaseRootText);

    public bool CanOpenSourceFolder =>
        !string.IsNullOrWhiteSpace(Source) && System.IO.Path.IsPathFullyQualified(Source);

    public bool IsProfileModeActive =>
        !IsDemo && accessModeText.Contains("editável", StringComparison.OrdinalIgnoreCase);

    public bool IsCatalogModeActive => !IsDemo && !IsProfileModeActive;

    public string AccessModeBadgeText => IsProfileModeActive
        ? "Editável"
        : (IsDemo ? "Demonstração" : "Só de leitura");

    private void NotifySourceAndModeProperties()
    {
        Notify(nameof(CanOpenSourceFolder));
        Notify(nameof(IsProfileModeActive));
        Notify(nameof(IsCatalogModeActive));
        Notify(nameof(AccessModeBadgeText));
    }

    public string FrameworksSummaryText
    {
        get => frameworksSummaryText;
        internal set => Set(ref frameworksSummaryText, value);
    }

    public string AccessModeText
    {
        get => accessModeText;
        internal set
        {
            if (Set(ref accessModeText, value))
                NotifySourceAndModeProperties();
        }
    }

    public string SelectedNextAutomationText
    {
        get => selectedNextAutomationText;
        internal set => Set(ref selectedNextAutomationText, value);
    }

    public string SelectedLastBackupText
    {
        get => selectedLastBackupText;
        internal set => Set(ref selectedLastBackupText, value);
    }

    public string SelectedInstanceAlertsText
    {
        get => selectedInstanceAlertsText;
        internal set => Set(ref selectedInstanceAlertsText, value);
    }

    public IReadOnlyList<ActivityItem> ActivityFeed
    {
        get => activityFeed;
        private set => Set(ref activityFeed, value);
    }

    public IReadOnlyList<ActivityItem> SelectedInstanceActivities
    {
        get => selectedInstanceActivities;
        private set
        {
            if (Set(ref selectedInstanceActivities, value))
                Notify(nameof(HasNoInstanceActivities));
        }
    }

    public bool HasNoInstanceActivities => selectedInstanceActivities.Count == 0;

    public IReadOnlyList<string> RecentActivities
    {
        get => recentActivities;
        private set => Set(ref recentActivities, value);
    }

    public bool HasNoRecentActivities => activityFeed.Count == 0;
    public bool HasInstances => all.Count > 0;
    public bool HasNoInstances => all.Count == 0;

    public int TotalServersCount => all.Count;
    public int OnlineServersCount => all.Count(v => v.IsOnlineState);
    public int StartingServersCount => all.Count(v => v.IsStartingState);
    public int AttentionServersCount => all.Count(v => v.IsAttentionState);
    public int OfflineServersCount => Math.Max(0, all.Count - OnlineServersCount - StartingServersCount - AttentionServersCount);

    public string TotalServersSubtitle => all.Count == 0
        ? "Nenhuma instância"
        : (StartingServersCount > 0 ? $"{StartingServersCount} em transição" : "Instâncias ativas e configuradas");

    public string OnlineServersSubtitle => OnlineServersCount > 0
        ? (StartingServersCount > 0 ? $"+{StartingServersCount} a iniciar" : "Prontos a receber ligação")
        : (StartingServersCount > 0 ? $"{StartingServersCount} a iniciar" : "Nenhum servidor ativo");

    public string OfflineServersSubtitle => AttentionServersCount > 0
        ? $"{AttentionServersCount} falha ou conflito"
        : "Parados ou inativos";

    public string PlayersAggregateText
    {
        get
        {
            var active = all.Where(v => v.IsProfileMode && (v.IsOnlineState || v.IsStartingState)).ToArray();
            if (active.Length == 0)
                return all.Count == 0 ? "0" : (OnlineServersCount > 0 && IsDemo ? "Simulado" : "0");

            int confirmedSum = 0;
            int confirmedCount = 0;
            foreach (var inst in active)
            {
                if (inst.ConfirmedPlayersCount.HasValue)
                {
                    confirmedSum += inst.ConfirmedPlayersCount.Value;
                    confirmedCount++;
                }
            }

            if (confirmedCount == 0)
                return "Desconhecido";
            if (confirmedCount < active.Length)
                return $"{confirmedSum} (+?)";
            return confirmedSum.ToString();
        }
    }

    public string PlayersSubtitle
    {
        get
        {
            var active = all.Where(v => v.IsProfileMode && (v.IsOnlineState || v.IsStartingState)).ToArray();
            if (active.Length == 0)
                return IsDemo && OnlineServersCount > 0 ? "Modo demonstração" : "Sem servidores ativos";

            int confirmedCount = active.Count(inst => inst.ConfirmedPlayersCount.HasValue);
            if (confirmedCount == 0)
                return "A aguardar confirmação RCON";
            if (confirmedCount < active.Length)
                return $"{confirmedCount} de {active.Length} confirmados";
            return "Confirmado via RCON";
        }
    }

    public string ConsoleQuery
    {
        get => consoleQuery;
        set
        {
            if (Set(ref consoleQuery, value))
            {
                ConsoleFilterChanged?.Invoke();
                RebuildUnifiedConsoleLines();
            }
        }
    }

    public ConsoleFilterMode ConsoleFilterMode
    {
        get => consoleFilterMode;
        set
        {
            if (Set(ref consoleFilterMode, value))
                RebuildUnifiedConsoleLines();
        }
    }

    public bool IsConsoleAutoScrollEnabled
    {
        get => isConsoleAutoScrollEnabled;
        set => Set(ref isConsoleAutoScrollEnabled, value);
    }

    public string ConsoleCommandInput
    {
        get => consoleCommandInput;
        set => Set(ref consoleCommandInput, value);
    }

    public string SayMessageInput
    {
        get => sayMessageInput;
        set => Set(ref sayMessageInput, value);
    }

    public bool IsRconBusy
    {
        get => isRconBusy;
        private set => Set(ref isRconBusy, value);
    }

    public IReadOnlyList<ConsoleEntry> ConsoleEntries
    {
        get => consoleEntries;
        private set => Set(ref consoleEntries, value);
    }

    public IReadOnlyList<UnifiedConsoleLine> FilteredConsoleLines
    {
        get => filteredConsoleLines;
        private set => Set(ref filteredConsoleLines, value);
    }

    public string CommandHistorySummaryText => commandHistory.Count == 0
        ? "Histórico vazio"
        : $"{commandHistory.Count} comando(s) no histórico";

    public string PlayerSearchQuery
    {
        get => playerSearchQuery;
        set
        {
            if (Set(ref playerSearchQuery, value))
                RebuildFilteredPlayers();
        }
    }

    public PlayerTypeFilter PlayerTypeFilter
    {
        get => playerTypeFilter;
        set
        {
            if (Set(ref playerTypeFilter, value))
                RebuildFilteredPlayers();
        }
    }

    public IReadOnlyList<ConnectedPlayer> FilteredPlayers
    {
        get => filteredPlayers;
        private set
        {
            if (Set(ref filteredPlayers, value))
                Notify(nameof(HasFilteredPlayersEmpty));
        }
    }

    public bool HasFilteredPlayersEmpty => (Selected?.HasConnectedPlayers ?? false) && filteredPlayers.Count == 0;

    public IReadOnlyList<string> AvailableCfgs
    {
        get => availableCfgs;
        internal set
        {
            if (Set(ref availableCfgs, value))
            {
                if (value.Count > 0 && !value.Contains(selectedCfg, StringComparer.OrdinalIgnoreCase))
                    SelectedCfg = value[0];
            }
        }
    }

    public string SelectedCfg
    {
        get => selectedCfg;
        set => Set(ref selectedCfg, value);
    }

    public string SelectedQuickMap
    {
        get => selectedQuickMap;
        set => Set(ref selectedQuickMap, value);
    }

    public void AddActivity(string message, string category = "Gestor", string? instanceId = null)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        MergePersistedActivities([new ActivityItem(DateTimeOffset.UtcNow, category.Trim(), message.Trim(), instanceId)]);
    }

    public void MergePersistedActivities(IEnumerable<ActivityItem> items)
    {
        bool changed = false;
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Message)) continue;
            bool duplicate = activityBuffer.Any(existing =>
                string.Equals(existing.Item.Category, item.Category, StringComparison.Ordinal) &&
                string.Equals(existing.Item.Message, item.Message, StringComparison.Ordinal) &&
                string.Equals(existing.Item.InstanceId, item.InstanceId, StringComparison.Ordinal) &&
                Math.Abs((existing.Item.Timestamp - item.Timestamp).TotalSeconds) < 2);
            if (!duplicate)
            {
                activityBuffer.Add((item, ++activitySequence));
                changed = true;
            }
        }

        if (!changed) return;

        var ordered = activityBuffer
            .OrderByDescending(x => x.Item.Timestamp)
            .ThenByDescending(x => x.Seq)
            .Take(MaxActivityFeedEntries)
            .ToList();
        activityBuffer.Clear();
        activityBuffer.AddRange(ordered);

        var itemsOnly = ordered.Select(x => x.Item).ToArray();
        ActivityFeed = itemsOnly.Take(12).ToArray();
        RecentActivities = itemsOnly.Take(8).Select(x => $"[{x.TimeLabel}] {x.Category}: {x.Message}").ToArray();
        Notify(nameof(HasNoRecentActivities));
        Notify(nameof(DashboardRecentActivities));
        RebuildSelectedInstanceActivities();
    }

    private void RebuildSelectedInstanceActivities()
    {
        var sel = Selected;
        if (sel is null)
        {
            SelectedInstanceActivities = [];
            return;
        }

        string id = sel.Data.Id;
        string name = sel.Data.Name;
        SelectedInstanceActivities = activityBuffer
            .Select(x => x.Item)
            .Where(item =>
                string.Equals(item.InstanceId, id, StringComparison.Ordinal) ||
                item.Message.Contains(id, StringComparison.OrdinalIgnoreCase) ||
                item.Message.Contains(name, StringComparison.OrdinalIgnoreCase))
            .Take(10)
            .ToArray();
    }

    public void RefreshPlayersFilter() => RebuildFilteredPlayers();

    private void RebuildFilteredPlayers()
    {
        var sel = Selected;
        if (sel is null)
        {
            FilteredPlayers = [];
            return;
        }

        IEnumerable<ConnectedPlayer> list = sel.ConnectedPlayers;
        list = PlayerTypeFilter switch
        {
            PlayerTypeFilter.Humans => list.Where(p => !p.IsBot),
            PlayerTypeFilter.Bots => list.Where(p => p.IsBot),
            _ => list
        };

        string term = PlayerSearchQuery.Trim();
        if (term.Length > 0)
        {
            list = list.Where(p =>
                p.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                p.SteamIdDisplay.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                p.UserIdDisplay.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        FilteredPlayers = list.ToArray();
    }

    public void ApplyConsoleSnapshot(string instanceId, ConsoleSnapshot snap)
    {
        if (Selected?.Data.Id != instanceId) return;
        ConsoleEntries = snap.Entries;
        commandHistory = snap.CommandHistory;
        IsRconBusy = snap.IsBusy;
        if (historyCursor >= commandHistory.Count)
            historyCursor = -1;
        Notify(nameof(CommandHistorySummaryText));
        RebuildUnifiedConsoleLines();
    }

    public void ApplyRemoteConsoleLines(string instanceId, IReadOnlyList<string> lines)
    {
        if (Selected?.Data.Id != instanceId) return;
        var mapped = lines.Select(line =>
        {
            var kind = line.Contains("[ERR]", StringComparison.OrdinalIgnoreCase)
                ? ConsoleEntryKind.Error
                : (line.TrimStart().StartsWith('>') ? ConsoleEntryKind.Command : ConsoleEntryKind.Response);
            return new ConsoleEntry(DateTimeOffset.UtcNow, kind, line);
        }).ToArray();
        ConsoleEntries = mapped;
        IsRconBusy = false;
        Notify(nameof(CommandHistorySummaryText));
        RebuildUnifiedConsoleLines();
    }

    public void ApplyRemoteLogLines(string instanceId, InstanceLogsResponse logs)
    {
        if (Selected?.Data.Id != instanceId) return;
        IsLogsPaused = false;
        rawLogEntries = logs.Lines.Select(l => new InstanceLogEntry(DateTimeOffset.UtcNow, l.Contains("[ERR]", StringComparison.OrdinalIgnoreCase), l)).ToArray();
        VisibleLogs = logs.Lines.ToArray();
        LogStatusText = logs.StatusText;
        RebuildUnifiedConsoleLines();
    }

    public void ApplyRemotePlayers(string instanceId, PlayersSnapshotDto dto)
    {
        if (!byId.TryGetValue(instanceId, out var item)) return;
        var converted = dto.Players.Select(p =>
        {
            int? uid = int.TryParse(p.UserId, out var parsed) ? parsed : null;
            return new ConnectedPlayer(uid, p.Name, p.SteamId, p.ConnectedTime, p.PingMs, IsBot: false);
        }).ToArray();
        item.ApplyPlayerQueryResult(new PlayerQueryResult(
            converted,
            dto.Succeeded,
            "worker-ipc",
            dto.ErrorMessage ?? $"{converted.Length} jogador(es)"));
        if (Selected == item)
            RebuildFilteredPlayers();
    }

    public void ApplyWorkerStatus(WorkerStatusDto status, double? roundTripMs)
    {
        IsWorkerModeEnabled = true;
        IsWorkerConnected = status.IsOnline;
        WorkerStatus = status;
        WorkerIpcLatencyMs = roundTripMs;
        WorkerStateBadgeText = status.IsOnline
            ? $"Worker PID {status.ProcessId} · Online"
            : "Worker offline";

        string cpu = status.IsOnline && status.CpuPercent is double c ? $"{c:F1}%" : (status.IsOnline ? "—" : "Offline");
        string ram = status.IsOnline ? $"{status.PrivateMemoryMb:F1} MiB" : "—";
        string lat = status.IsOnline && roundTripMs is double ms ? $"{ms:F1} ms" : "—";
        ManagerCpuText = cpu;
        ShellCpuPercent = status.IsOnline ? status.CpuPercent : null;
        ManagerRamText = ram;
        ManagerUiLatencyText = lat;
        ManagerMetricsScopeText = status.IsOnline
            ? $"Gestor · Worker (PID {status.ProcessId})"
            : "Gestor · Worker offline";
        NotifyManagerScopeLabels();
        NotifyActiveServersMetrics();
        string serversSuffix = HasActiveServersMetrics ? $" Servidores CS2 ativos: {ActiveServersMetricsSummaryText}." : "";
        ManagerMetricsText = status.IsOnline
            ? $"Processo do gestor — Worker (PID {status.ProcessId}): CPU {cpu} · RAM privada {ram} · IPC {lat}. Não representa a CPU global do Windows; os servidores CS2 são medidos por instância.{serversSuffix}"
            : $"Worker offline (PID {status.ProcessId}).";

        IsMaintenanceActive = status.HasActiveNonInterruptibleMaintenance;
        ActiveMaintenanceStatusText = status.ActiveMaintenanceTitle ?? "";
        DashboardWorkerSummaryText = status.IsOnline
            ? $"Online · PID {status.ProcessId}"
            : "Offline";
        DashboardWorkerSubtitle = status.IsOnline
            ? $"Ativo {TimeSpan.FromSeconds(status.UptimeSeconds):dd\\.hh\\:mm\\:ss} · {(LatestGovernanceSettings?.SelectedProfile.ToString() ?? (AutonomousSettings.StartWithWindows ? "Autónomo" : "Sessão"))}"
            : "Worker parado";
        NotifyShellWorker();
        NotifyShellAlerts();
        Notify(nameof(ShellAllUpdated));
        WorkerStateUpdated?.Invoke();
    }

    public void ApplyWorkerOperationalSnapshot(OperationalSnapshotDto snap, double? roundTripMs)
    {
        AutonomousSettings = snap.Settings;
        ApplyWorkerStatus(snap.Worker, roundTripMs);

        foreach (var rt in snap.Instances)
            ApplyLifecycleSnapshot(WorkerBridgeService.ToRuntimeSnapshot(rt));
        foreach (var obs in snap.Observations)
            ApplyObservation(WorkerBridgeService.ToObservationSnapshot(obs));

        if (!string.IsNullOrWhiteSpace(snap.DashboardUpdateSummaryJson))
        {
            var summary = WorkerBridgeService.DeserializePayload<DashboardUpdateSummary>(snap.DashboardUpdateSummaryJson);
            if (summary is not null)
                ApplyUpdateSummary(summary);
        }

        if (!string.IsNullOrWhiteSpace(snap.ComponentUpdatesJson))
        {
            LatestComponentUpdatesDocument = WorkerBridgeService.DeserializePayload<ComponentUpdateStoreDocument>(snap.ComponentUpdatesJson);
        }

        if (!string.IsNullOrWhiteSpace(snap.SystemHealthJson))
        {
            var health = WorkerBridgeService.DeserializePayload<SystemHealthSummaryDto>(snap.SystemHealthJson);
            ApplySystemHealth(health, isDataFresh: true);
        }

        if (!string.IsNullOrWhiteSpace(snap.NotificationsSummaryJson))
        {
            var notif = WorkerBridgeService.DeserializePayload<NotificationQueryResponse>(snap.NotificationsSummaryJson);
            ApplyNotificationSummary(notif);
        }

        if (!string.IsNullOrWhiteSpace(snap.BackupCatalogJson))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(snap.BackupCatalogJson);
                System.Text.Json.JsonElement arr = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? doc.RootElement
                    : (doc.RootElement.TryGetProperty("Backups", out var bArr) ? bArr : default);

                if (arr.ValueKind == System.Text.Json.JsonValueKind.Array && arr.GetArrayLength() > 0)
                {
                    string bestName = "Backup";
                    DateTimeOffset? bestCreated = null;
                    foreach (var entry in arr.EnumerateArray())
                    {
                        DateTimeOffset? dt = entry.TryGetProperty("CreatedAtUtc", out var cEl) && cEl.TryGetDateTimeOffset(out var dParsed)
                            ? dParsed
                            : null;
                        if (bestCreated is null || (dt is not null && dt > bestCreated))
                        {
                            bestCreated = dt;
                            bestName = entry.TryGetProperty("Name", out var nEl) ? nEl.GetString() ?? "Backup" : "Backup";
                        }
                    }
                    DashboardLastBackupSummaryText = bestCreated is DateTimeOffset d ? $"{d.ToLocalTime():dd/MM HH:mm}" : "Registado";
                    DashboardLastBackupSubtitle = bestName;
                }
                else
                {
                    DashboardLastBackupSummaryText = "Sem backups";
                    DashboardLastBackupSubtitle = "Nenhum ponto registado";
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(snap.MaintenanceDocumentJson))
        {
            try
            {
                var doc = System.Text.Json.JsonDocument.Parse(snap.MaintenanceDocumentJson);
                var cfg = LatestGovernanceSettings?.MaintenancePolicy;
                var policyObj = cfg is null
                    ? new CS2Servers.Core.Maintenance.MaintenancePolicy()
                    : new CS2Servers.Core.Maintenance.MaintenancePolicy
                    {
                        OnlyWhenNoHumanPlayers = cfg.OnlyWhenNoHumanPlayers,
                        NeverAssumeUnknownPlayersZero = cfg.NeverAssumeUnknownPlayersZero,
                        AllowedDaysOfWeek = cfg.AllowedDaysOfWeek,
                        WindowStartLocal = TimeOnly.TryParse(cfg.WindowStartLocal, out var ws) ? ws : null,
                        WindowEndLocal = TimeOnly.TryParse(cfg.WindowEndLocal, out var we) ? we : null,
                        TimeZoneId = cfg.TimeZoneId
                    };
                DateTimeOffset? nextWindow = CS2Servers.Core.Maintenance.MaintenanceWindowEvaluator.ComputeNextWindowStartUtc(DateTimeOffset.UtcNow, policyObj);
                string winText = nextWindow is DateTimeOffset nw ? $"Próx. janela: {nw.ToLocalTime():dd/MM HH:mm}" : "Sem janela ativa";
                if (doc.RootElement.TryGetProperty("Operations", out var ops) && ops.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    int pendingOps = 0;
                    foreach (var op in ops.EnumerateArray())
                    {
                        if (op.TryGetProperty("State", out var st) && st.GetString() is "Queued" or "Running" or "WaitingWindow" or "WaitingPlayers")
                            pendingOps++;
                    }
                    DashboardMaintAlertsSubtitle = pendingOps > 0 ? $"{pendingOps} op(s) · {winText}" : winText;
                }
                else
                {
                    DashboardMaintAlertsSubtitle = winText;
                }
            }
            catch { }
        }

        NotifyShellAlerts();
        if (snap.RecentActivities.Count > 0)
            RecentActivities = snap.RecentActivities.ToArray();
        WorkerStateUpdated?.Invoke();
    }

    public void ApplyWorkerDisconnected(string reason)
    {
        IsWorkerConnected = false;
        WorkerStatus = null;
        WorkerIpcLatencyMs = null;
        WorkerStateBadgeText = reason;
        ManagerCpuText = "Offline";
        ManagerRamText = "Worker desligado";
        ManagerUiLatencyText = "Sem ligação";
        ManagerMetricsScopeText = "Gestor · Worker offline";
        ManagerMetricsText = reason;
        NotifyManagerScopeLabels();
        NotifyActiveServersMetrics();
        DashboardMaintAlertsSubtitle = reason;
        ApplySystemHealth(null, isDataFresh: false);
        DashboardWorkerSummaryText = "Desligado";
        DashboardWorkerSubtitle = reason;
        DashboardUpdatesSummaryText = "Desconhecido";
        DashboardUpdatesSubtitle = "Worker desligado";
        DashboardMaintAlertsSummaryText = "Worker desligado";
        DashboardLastBackupSummaryText = "Indisponível";
        DashboardLastBackupSubtitle = reason;
        ShellCpuPercent = null;
        dashboardAlertCount = null;
        latestDashboardUpdateSummary = null;
        IsMaintenanceActive = false;
        ActiveMaintenanceStatusText = "";
        HasUpdatePriorityAlert = false;
        UpdatePriorityAlertText = "";
        UpdatesLastCheckedText = "Sem ligação ao Worker";
        NotifyShellWorker();
        NotifyShellAlerts();
        ApplySelfUpdateStatus(null);
        ManagerUpdateSummaryText = "Worker desligado";

        // Never freeze stale live telemetry when Worker connection drops.
        foreach (var item in all)
        {
            item.ApplyLifecycleSnapshot(new InstanceRuntimeSnapshot(
                item.Data.Id,
                InstanceLifecycleState.Unknown,
                "Worker desligado",
                reason,
                null,
                0,
                null,
                null,
                null,
                null,
                false,
                false,
                null));
            item.ApplyObservation(new InstanceObservationSnapshot(
                item.Data.Id,
                null,
                ObservationConfidence.Unknown,
                null,
                ObservationConfidence.Unknown,
                null,
                ObservationConfidence.Unknown,
                new PlayerCountObservation(null, item.Data.MaxPlayers, ObservationConfidence.Unknown, "Desconhecido"),
                null,
                null,
                ObservationConfidence.Unknown,
                "Worker desligado"));
        }
        NotifySummaryProperties();
        WorkerStateUpdated?.Invoke();
    }

    public bool NavigateHistoryUp()
    {
        if (commandHistory.Count == 0) return false;
        if (historyCursor == -1)
        {
            draftBeforeHistory = ConsoleCommandInput;
            historyCursor = commandHistory.Count - 1;
        }
        else if (historyCursor > 0)
        {
            historyCursor--;
        }
        ConsoleCommandInput = commandHistory[historyCursor];
        return true;
    }

    public bool NavigateHistoryDown()
    {
        if (historyCursor == -1) return false;
        if (historyCursor < commandHistory.Count - 1)
        {
            historyCursor++;
            ConsoleCommandInput = commandHistory[historyCursor];
        }
        else
        {
            historyCursor = -1;
            ConsoleCommandInput = draftBeforeHistory;
        }
        return true;
    }

    public void ResetHistoryNavigation()
    {
        historyCursor = -1;
        draftBeforeHistory = "";
    }

    private void Filter()
    {
        var previous = Selected;
        string term = Query.Trim();
        VisibleInstances = term.Length == 0 ? all : all.Where(item => item.Matches(term)).ToArray();
        Notify(nameof(VisibleInstances));
        Notify(nameof(Count));
        Notify(nameof(Placeholder));
        Selected = previous is not null && VisibleInstances.Contains(previous)
            ? previous : VisibleInstances.FirstOrDefault();
    }

    private void ApplyDashboardFilterAndSort()
    {
        string term = DashboardQuery.Trim();
        IEnumerable<InstanceViewModel> queryable = all;

        if (term.Length > 0)
            queryable = queryable.Where(item => item.MatchesDashboardQuery(term));

        queryable = DashboardStatusFilter switch
        {
            DashboardStatusFilter.Online => queryable.Where(item => item.IsOnlineState),
            DashboardStatusFilter.Offline => queryable.Where(item => !item.IsOnlineState && !item.IsStartingState && !item.IsAttentionState),
            DashboardStatusFilter.Starting => queryable.Where(item => item.IsStartingState),
            DashboardStatusFilter.Attention => queryable.Where(item => item.IsAttentionState),
            _ => queryable
        };

        queryable = DashboardSortMode switch
        {
            DashboardSortMode.Status => queryable
                .OrderBy(item => item.StatusSortRank)
                .ThenBy(item => item.Data.Name, StringComparer.OrdinalIgnoreCase),
            DashboardSortMode.Players => queryable
                .OrderByDescending(item => item.PlayersSortValue)
                .ThenBy(item => item.StatusSortRank)
                .ThenBy(item => item.Data.Name, StringComparer.OrdinalIgnoreCase),
            _ => queryable.OrderBy(item => item.Data.Name, StringComparer.OrdinalIgnoreCase)
        };

        var filtered = queryable.ToArray();
        DashboardInstances = filtered;
        DashboardGridItems = filtered.Length == 0 && all.Count > 0
            ? []
            : [.. filtered, AddServerCardTile.Instance];
        Notify(nameof(HasDashboardFilteredEmpty));
        Notify(nameof(DashboardFilterSummary));
    }

    public async Task RefreshWorkshopArtworksAsync(string? installationRoot, CS2Servers.Core.Maps.SteamWorkshopService workshopService, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(installationRoot) || all.Count == 0 || token.IsCancellationRequested)
            return;

        IReadOnlyDictionary<string, CS2Servers.Core.Maps.WorkshopItemMetadata> library;
        try
        {
            library = await workshopService.LoadLibraryAsync(installationRoot, token);
        }
        catch
        {
            return;
        }

        if (library.Count == 0 || token.IsCancellationRequested) return;

        foreach (var item in all)
        {
            if (token.IsCancellationRequested) return;
            if (item.Data.WorkshopAddonIds.Count == 0 &&
                !CS2Servers.Core.Maps.SteamWorkshopService.IsValidWorkshopId(item.DisplayMapName))
                continue;

            var art = await artworkService.GetArtworkAsync(
                item.ConfirmedMapId,
                item.Data.Map,
                item.Data.WorkshopAddonIds,
                library,
                token);
            if (!token.IsCancellationRequested)
                item.MapArtwork = art;
        }
    }

    public Task UseDemoAsync() =>
        LoadAsync(Path.Combine(AppContext.BaseDirectory, "Demo", "instances-4.json"), true);

    public Task OpenAsync(string path) => LoadAsync(path, false);

    public void ShowProfile(
        string path,
        IReadOnlyList<CatalogInstance> instances,
        Func<string, InstanceRuntimeSnapshot>? snapshotLookup = null,
        Func<string, InstanceObservationSnapshot>? observationLookup = null,
        Func<int, LocalConnectionInfo>? localConnectionLookup = null,
        Func<string, bool>? hasPasswordLookup = null,
        Func<string, string?>? customOptionsLookup = null)
    {
        DisposeCurrent();
        IsDemo = false;
        Source = path;
        Notify(nameof(IsDemo));
        Notify(nameof(Source));
        NotifySourceAndModeProperties();
        Present(instances, [], "Perfil vazio. Crie ou importe uma instância.");
        foreach (var item in all)
        {
            item.ApplyLifecycleSnapshot(snapshotLookup?.Invoke(item.Data.Id) ?? InstanceRuntimeSnapshot.Initial(item.Data.Id));
            if (observationLookup is not null)
                item.ApplyObservation(observationLookup(item.Data.Id));
            if (localConnectionLookup is not null)
                item.ApplyLocalConnection(localConnectionLookup(item.Data.Port));
            if (hasPasswordLookup is not null)
                item.PasswordStatusText = hasPasswordLookup(item.Data.Id) ? "Definida (protegida por DPAPI)" : "Não definida";
            if (customOptionsLookup is not null)
                item.UpdateSafeConfigPreview(customOptionsLookup(item.Data.Id));
        }
        ApplyDashboardFilterAndSort();
        NotifySummaryProperties();
        RebuildFilteredPlayers();
        SelectedChanged?.Invoke();
    }

    public void ApplyLifecycleSnapshot(InstanceRuntimeSnapshot snapshot)
    {
        if (byId.TryGetValue(snapshot.InstanceId, out var item))
        {
            item.ApplyLifecycleSnapshot(snapshot);
            if (DashboardStatusFilter != DashboardStatusFilter.All || DashboardSortMode != DashboardSortMode.Name)
                ApplyDashboardFilterAndSort();
            if (Selected == item)
                RebuildFilteredPlayers();
            NotifySummaryProperties();
            NotifyActiveServersMetrics();
        }
    }

    public void ApplyObservation(InstanceObservationSnapshot observation)
    {
        if (byId.TryGetValue(observation.InstanceId, out var item))
        {
            string previousMapKey = item.DisplayMapName;
            item.ApplyObservation(observation);
            if (!string.Equals(previousMapKey, item.DisplayMapName, StringComparison.OrdinalIgnoreCase))
                item.MapArtwork = artworkService.GetVectorFallback(item.DisplayMapName);
            if (DashboardStatusFilter != DashboardStatusFilter.All || DashboardSortMode == DashboardSortMode.Players || !string.IsNullOrWhiteSpace(DashboardQuery))
                ApplyDashboardFilterAndSort();
            NotifySummaryProperties();
            NotifyActiveServersMetrics();
        }
    }

    public void ApplyLogSnapshot(string instanceId, InstanceLogSnapshot logSnapshot)
    {
        if (Selected?.Data.Id != instanceId) return;
        IsLogsPaused = logSnapshot.IsPaused;
        rawLogEntries = logSnapshot.Entries;
        VisibleLogs = logSnapshot.Entries.Select(e => e.Formatted).ToArray();

        var parts = new List<string> { $"{logSnapshot.Entries.Count} linha(s)" };
        if (logSnapshot.IsPaused)
            parts.Add(logSnapshot.PausedHiddenCount > 0 ? $"Em pausa (+{logSnapshot.PausedHiddenCount} novas)" : "Em pausa");
        if (logSnapshot.DroppedCount > 0)
            parts.Add($"{logSnapshot.DroppedCount} descartada(s) em rajada");
        LogStatusText = string.Join(" · ", parts);
        RebuildUnifiedConsoleLines();
    }

    private void RebuildUnifiedConsoleLines()
    {
        if (Selected is null)
        {
            FilteredConsoleLines = [];
            return;
        }

        string term = ConsoleQuery.Trim();
        var merged = new List<(DateTimeOffset Ts, int Tie, UnifiedConsoleLine Line)>(ConsoleEntries.Count + rawLogEntries.Count);
        int seq = 0;

        foreach (var entry in ConsoleEntries)
        {
            string visualKind = entry.Kind switch
            {
                ConsoleEntryKind.Command => "Command",
                ConsoleEntryKind.Error => "Error",
                ConsoleEntryKind.Info => IsWarningText(entry.Text) ? "Warning" : "Info",
                _ => "Response"
            };

            var line = new UnifiedConsoleLine(entry.TimestampUtc, "RCON", entry.Formatted, visualKind);
            if (MatchesConsoleFilter(line, isProcessLog: false, term))
                merged.Add((entry.TimestampUtc, seq++, line));
        }

        foreach (var log in rawLogEntries)
        {
            string visualKind = log.IsError
                ? "Error"
                : (IsWarningText(log.Text) ? "Warning" : "Log");

            var line = new UnifiedConsoleLine(log.TimestampUtc, log.IsError ? "STDERR" : "STDOUT", log.Formatted, visualKind);
            if (MatchesConsoleFilter(line, isProcessLog: true, term))
                merged.Add((log.TimestampUtc, seq++, line));
        }

        var ordered = merged
            .OrderBy(x => x.Ts)
            .ThenBy(x => x.Tie)
            .TakeLast(MaxUnifiedConsoleLines)
            .Select(x => x.Line)
            .ToArray();

        FilteredConsoleLines = ordered;
    }

    private bool MatchesConsoleFilter(UnifiedConsoleLine line, bool isProcessLog, string term)
    {
        bool kindMatch = ConsoleFilterMode switch
        {
            ConsoleFilterMode.Commands => line.VisualKind == "Command",
            ConsoleFilterMode.Responses => line.VisualKind == "Response",
            ConsoleFilterMode.InfoWarnings => line.VisualKind is "Info" or "Warning",
            ConsoleFilterMode.Errors => line.VisualKind == "Error",
            ConsoleFilterMode.ProcessLogs => isProcessLog,
            _ => true
        };

        if (!kindMatch) return false;
        return term.Length == 0 || line.FormattedText.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsWarningText(string text) =>
        text.Contains("aviso", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("warning", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("timeout", StringComparison.OrdinalIgnoreCase);

    private async Task LoadAsync(string path, bool demo)
    {
        DisposeCurrent();
        var request = current = new CancellationTokenSource();
        var token = request.Token;
        IsDemo = demo;
        Source = demo ? "Demonstração" : path;
        Notify(nameof(IsDemo));
        Notify(nameof(Source));
        NotifySourceAndModeProperties();
        query = "";
        Notify(nameof(Query));
        Present([], [], "A carregar o catálogo…");

        CatalogReadResult result;
        try
        {
            result = await read(path, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }

        if (current != request)
            return;

        string message = result.Status switch
        {
            CatalogReadStatus.Empty => "Catálogo vazio.",
            CatalogReadStatus.FileNotFound => "Ficheiro não encontrado.",
            CatalogReadStatus.ReadError => "Erro de leitura. Verifique o acesso ao ficheiro.",
            CatalogReadStatus.InvalidJson => "JSON inválido. Verifique o conteúdo do ficheiro.",
            CatalogReadStatus.InvalidFormat => "Formato inválido. O catálogo deve conter uma lista.",
            CatalogReadStatus.AllEntriesRejected => "Nenhuma entrada válida.",
            _ => ""
        };

        Present(result.Instances, result.Diagnostics, message);
        if (demo && all.Count > 0)
            _ = SimulateAsync(token);
    }

    private void Present(IReadOnlyList<CatalogInstance> instances,
        IReadOnlyList<CatalogDiagnostic> diagnostics, string message)
    {
        Diagnostics = diagnostics;
        int rejected = diagnostics.Select(d => d.EntryIndex).Distinct().Count();
        string summary = rejected == 1 ? "1 entrada rejeitada" : $"{rejected} entradas rejeitadas";
        Notice = rejected == 0 ? "" : instances.Count == 0
            ? summary : $"Catálogo parcialmente válido · {summary}";
        Notify(nameof(Notice));
        Notify(nameof(Diagnostics));

        emptyMessage = message;
        byId.Clear();
        all = instances.Select(data =>
        {
            var vm = new InstanceViewModel(data)
            {
                MapArtwork = artworkService.GetVectorFallback(data.Map)
            };
            return vm;
        }).ToArray();
        foreach (var item in all)
            byId.Add(item.Data.Id, item);
        Notify(nameof(AllInstances));
        Filter();
        ApplyDashboardFilterAndSort();
        NotifySummaryProperties();
    }

    private void NotifySummaryProperties()
    {
        Notify(nameof(HasInstances));
        Notify(nameof(HasNoInstances));
        Notify(nameof(TotalServersCount));
        Notify(nameof(OnlineServersCount));
        Notify(nameof(StartingServersCount));
        Notify(nameof(AttentionServersCount));
        Notify(nameof(OfflineServersCount));
        Notify(nameof(ShellOnlineValue));
        Notify(nameof(ShellOfflineValue));
        Notify(nameof(ShellPlayersValue));
        Notify(nameof(ShellServerCountDetails));
        if (HasLocalMetrics && IsSystemHealthUnknown)
            NotifyShellHealth();
        Notify(nameof(TotalServersSubtitle));
        Notify(nameof(OnlineServersSubtitle));
        Notify(nameof(OfflineServersSubtitle));
        Notify(nameof(PlayersAggregateText));
        Notify(nameof(PlayersSubtitle));
        Notify(nameof(SystemHealthSummaryText));
    }

    private async Task SimulateAsync(CancellationToken token)
    {
        ApplyDemoEvent("demo-01", "Online");
        ApplyDemoEvent("demo-02", "Online");
        ApplyDemoEvent("demo-03", "A iniciar");
        ApplyDemoEvent("demo-04", "Offline");

        (string Id, string Status)[] events =
        [
            ("demo-03", "Online"), ("demo-04", "A iniciar"), ("demo-04", "Online"),
            ("demo-03", "Offline"), ("demo-04", "Offline"), ("demo-03", "A iniciar")
        ];
        try
        {
            for (int i = 0; ; i = (i + 1) % events.Length)
            {
                await Task.Delay(TimeSpan.FromSeconds(6), token);
                token.ThrowIfCancellationRequested();
                ApplyDemoEvent(events[i].Id, events[i].Status);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private void ApplyDemoEvent(string id, string status)
    {
        if (byId.TryGetValue(id, out var item))
        {
            item.Status = status;
            if (DashboardStatusFilter != DashboardStatusFilter.All || DashboardSortMode != DashboardSortMode.Name)
                ApplyDashboardFilterAndSort();
            NotifySummaryProperties();
        }
    }

    private void DisposeCurrent()
    {
        current?.Cancel();
        current?.Dispose();
        current = null;
    }

    public void Dispose()
    {
        DisposeCurrent();
        if (ownsArtworkService)
            artworkService.Dispose();
    }
}
