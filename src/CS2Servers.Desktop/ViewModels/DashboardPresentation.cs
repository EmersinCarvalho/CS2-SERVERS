using CS2Servers.Contracts;
using CS2Servers.Core.Updates;

namespace CS2Servers.Desktop.ViewModels;

public enum ShellStatus { Unknown, Unavailable, Healthy, Attention, Failure, Busy }

public sealed record ShellUpdateRow(string Label, string Icon, ShellStatus Status, string StateLabel, string Detail, string AutomationId)
{
    public string AccessibleName => $"{Label}: {StateLabel}. {Detail}";
}

public sealed partial class PanelViewModel
{
    private DashboardUpdateSummary? latestDashboardUpdateSummary;
    private IReadOnlyList<ShellUpdateRow> shellUpdateRows = [];
    private double? shellCpuPercent;
    private bool hasLocalMetrics;
    private string managerMetricsScopeText = "Gestor · A aguardar";
    private int? dashboardAlertCount;

    public string ManagerMetricsScopeText
    {
        get => managerMetricsScopeText;
        internal set => Set(ref managerMetricsScopeText, value);
    }

    public string ManagerCpuLabel => IsWorkerModeEnabled ? "CPU (Worker)" : "CPU (Gestor)";
    public string ManagerRamLabel => IsWorkerModeEnabled ? "RAM (Worker)" : "RAM (Gestor)";
    public string ManagerLatencyLabel => IsWorkerModeEnabled ? "Latência IPC" : "Latência UI";

    public bool HasActiveServersMetrics =>
        (IsWorkerConnected || !IsWorkerModeEnabled) &&
        (OnlineServersCount + StartingServersCount) > 0;

    public string ActiveServersMetricsSummaryText
    {
        get
        {
            var active = all
                .Where(s => s.LifecycleState is Core.Operations.InstanceLifecycleState.ProcessCreated or Core.Operations.InstanceLifecycleState.Ready)
                .ToArray();
            if (active.Length == 0)
                return "—";

            int cpuConfirmed = 0;
            double cpuSum = 0;
            int ramConfirmed = 0;
            double ramSum = 0;
            foreach (var s in active)
            {
                if (s.ConfirmedCpuPercent is double c)
                {
                    cpuConfirmed++;
                    cpuSum += c;
                }
                if (s.ConfirmedMemoryMb is double m)
                {
                    ramConfirmed++;
                    ramSum += m;
                }
            }

            string cpuPart = cpuConfirmed == 0
                ? "CPU —"
                : cpuConfirmed == active.Length ? $"CPU {cpuSum:F1}%" : $"CPU {cpuSum:F1}%+";
            string ramPart = ramConfirmed == 0
                ? "RAM —"
                : ramConfirmed == active.Length ? $"RAM {ramSum:F0} MiB" : $"RAM {ramSum:F0} MiB+";
            return $"{cpuPart} · {ramPart}";
        }
    }

    private void NotifyManagerScopeLabels()
    {
        Notify(nameof(ManagerCpuLabel));
        Notify(nameof(ManagerRamLabel));
        Notify(nameof(ManagerLatencyLabel));
    }

    private void NotifyActiveServersMetrics()
    {
        Notify(nameof(HasActiveServersMetrics));
        Notify(nameof(ActiveServersMetricsSummaryText));
    }

    public double? ShellCpuPercent
    {
        get => shellCpuPercent;
        internal set => Set(ref shellCpuPercent, value is double n && double.IsFinite(n) && n >= 0 ? n : null);
    }

    public bool HasLocalMetrics
    {
        get => hasLocalMetrics;
        internal set
        {
            if (Set(ref hasLocalMetrics, value))
                NotifyShellHealth();
        }
    }

    private string? ShellLocalHealth => HasLocalMetrics
        ? AttentionServersCount > 0 ? "Atenção" : "Operacional"
        : null;

    public string ShellHealthLabel => SystemHealthState switch
    {
        SystemHealthState.Operational => "Operacional",
        SystemHealthState.OperationalWithWarnings or SystemHealthState.AttentionRequired => "Atenção",
        SystemHealthState.MaintenanceInProgress => "Manutenção",
        SystemHealthState.CriticalFailure => "Falha",
        SystemHealthState.WorkerUnavailable => "Indisponível",
        _ => ShellLocalHealth ?? "Desconhecido"
    };

    public ShellStatus ShellHealthStatus => SystemHealthState switch
    {
        SystemHealthState.Operational => ShellStatus.Healthy,
        SystemHealthState.OperationalWithWarnings or SystemHealthState.AttentionRequired => ShellStatus.Attention,
        SystemHealthState.MaintenanceInProgress => ShellStatus.Busy,
        SystemHealthState.CriticalFailure => ShellStatus.Failure,
        SystemHealthState.WorkerUnavailable => ShellStatus.Unavailable,
        _ => ShellLocalHealth switch
        {
            "Operacional" => ShellStatus.Healthy,
            "Atenção" => ShellStatus.Attention,
            _ => ShellStatus.Unknown
        }
    };

    public string ShellHealthDetails => ShellLocalHealth is not null && SystemHealthState == SystemHealthState.Unknown
        ? $"{ShellHealthLabel} · Monitorização local"
        : $"{SystemHealthTitle}\n{SystemHealthReason}\n{SystemHealthFreshnessText}";

    public string ShellWorkerLabel => IsWorkerConnected ? "Online"
        : WorkerStatus is not null ? "Offline"
        : IsWorkerModeEnabled ? "Indisponível" : "Modo local";

    public ShellStatus ShellWorkerStatus => IsWorkerConnected ? ShellStatus.Healthy
        : WorkerStatus is not null ? ShellStatus.Failure : ShellStatus.Unavailable;

    public string ShellAlertValue => IsMaintenanceActive ? "Manutenção"
        : dashboardAlertCount?.ToString() ?? (IsWorkerModeEnabled && !IsWorkerConnected ? "Indisponível" : "Sem dados");

    public string ShellAlertDetails => string.Join("\n", new[]
    {
        DashboardMaintAlertsSummaryText,
        ActiveMaintenanceStatusText,
        DashboardMaintAlertsSubtitle,
        UpdatePriorityAlertText
    }.Where(text => !string.IsNullOrWhiteSpace(text)));

    public string ShellOnlineValue => FormatServerCount(OnlineServersCount);
    public string ShellOfflineValue => FormatServerCount(all.Count(server => server.IsConfirmedOffline));
    public string ShellPlayersValue
    {
        get
        {
            string players = PlayersAggregateText;
            if (players == "Desconhecido")
                return "—";

            if (all.Any(server => server.IsCardStateUnknown))
                return OnlineServersCount + StartingServersCount == 0 ? "—"
                    : players.EndsWith("(+?)", StringComparison.Ordinal) ? players : $"{players}+";

            return players;
        }
    }

    private string FormatServerCount(int count) => all.Any(server => server.IsCardStateUnknown)
        ? count == 0 ? "—" : $"{count}+"
        : count.ToString();

    public string ShellServerCountDetails => all.Any(server => server.IsCardStateUnknown)
        ? $"{all.Count(server => server.IsCardStateUnknown)} sem estado confirmado. O total pode aumentar."
        : "Estado conhecido para todas as instâncias do catálogo.";

    public IReadOnlyList<ShellUpdateRow> ShellUpdateRows
    {
        get => shellUpdateRows;
        private set => Set(ref shellUpdateRows, value);
    }

    public bool ShellAllUpdated => !HasUpdatePriorityAlert && !IsMaintenanceActive &&
        ShellPendingUpdates == 0 && ShellUpdateRows.Count > 0 &&
        ShellUpdateRows.All(row => row.Status == ShellStatus.Healthy);

    public int ShellPendingUpdates => (latestDashboardUpdateSummary?.ConfirmedPendingItemsCount ??
        latestDashboardUpdateSummary?.PendingUpdatesCount ?? 0) + (IsManagerUpdatePending(LatestSelfUpdateStatus) ? 1 : 0);

    public bool ShellHasPendingUpdates => ShellPendingUpdates > 0;
    public string ShellUpdatesValue => IsCheckingUpdates ? "Em curso"
        : ShellHasPendingUpdates ? ShellPendingUpdates.ToString()
        : ShellAllUpdated ? "Atualizado"
        : ShellUpdateRows.Any(row => row.Status == ShellStatus.Failure) ? "Atenção"
        : IsMaintenanceActive ? "Manutenção"
        : ShellUpdateRows.Any(row => row.Status == ShellStatus.Busy) ? "Em curso"
        : IsWorkerModeEnabled && !IsWorkerConnected ? "Indisponível" : "Por verificar";

    public string ShellPendingLabel => latestDashboardUpdateSummary is { ConfirmedPendingItemsCount: null, PendingUpdatesCount: > 0 }
        ? $"{ShellPendingUpdates} componentes com pendências"
        : ShellPendingUpdates == 1 ? "1 atualização pendente" : $"{ShellPendingUpdates} atualizações pendentes";

    public IReadOnlyList<ActivityItem> DashboardRecentActivities => ActivityFeed.Take(5).ToArray();

    private void NotifyShellHealth()
    {
        Notify(nameof(ShellHealthLabel));
        Notify(nameof(ShellHealthStatus));
        Notify(nameof(ShellHealthDetails));
    }

    private void NotifyShellWorker()
    {
        Notify(nameof(ShellWorkerLabel));
        Notify(nameof(ShellWorkerStatus));
    }

    private void NotifyShellAlerts()
    {
        Notify(nameof(ShellAlertValue));
        Notify(nameof(ShellAlertDetails));
    }

    private void RefreshShellUpdates()
    {
        var summary = latestDashboardUpdateSummary;
        var workshop = UpdateRow("Workshop", "Map", summary?.WorkshopState, summary?.WorkshopText, "RightUpdWorkshop");
        if (summary?.WorkshopHasAvailabilityWarning == true && workshop.Status == ShellStatus.Healthy)
            workshop = workshop with { Status = ShellStatus.Attention, StateLabel = "Itens indisponíveis", Detail = "Há itens Workshop removidos ou indisponíveis." };

        var rows = new[]
        {
            UpdateRow("Base CS2", "Game", summary?.BaseCs2State, summary?.BaseCs2Text, "RightUpdCs2"),
            UpdateRow("Frameworks", "Layers", IsCheckingUpdates ? ComponentUpdateState.Checking : (summary?.VerifiedFrameworksState ?? summary?.FrameworksState),
                IsCheckingUpdates ? "A verificar…" : summary?.FrameworksText, "RightUpdFrameworks"),
            UpdateRow("Plugins", "Plugin", IsCheckingUpdates ? ComponentUpdateState.Checking : summary?.PluginsState,
                IsCheckingUpdates ? "A verificar…" : summary?.PluginsText, "RightUpdPlugins"),
            workshop,
            ManagerUpdateRow(LatestSelfUpdateStatus)
        };

        if (!ShellUpdateRows.SequenceEqual(rows))
            ShellUpdateRows = rows;
        Notify(nameof(ShellAllUpdated));
        Notify(nameof(ShellHasPendingUpdates));
        Notify(nameof(ShellPendingLabel));
        Notify(nameof(ShellUpdatesValue));
    }

    private ShellUpdateRow UpdateRow(string label, string icon, ComponentUpdateState? state, string? detail, string automationId)
    {
        var status = state switch
        {
            ComponentUpdateState.UpToDate => ShellStatus.Healthy,
            ComponentUpdateState.UpdateAvailable or ComponentUpdateState.Restored => ShellStatus.Attention,
            ComponentUpdateState.Failed or ComponentUpdateState.Incompatible => ShellStatus.Failure,
            ComponentUpdateState.Checking or ComponentUpdateState.Downloading or ComponentUpdateState.WaitingForMaintenance or
                ComponentUpdateState.Updating or ComponentUpdateState.Validating => ShellStatus.Busy,
            _ => IsWorkerModeEnabled && !IsWorkerConnected ? ShellStatus.Unavailable : ShellStatus.Unknown
        };
        var stateLabel = state is null or ComponentUpdateState.Unknown
            ? status == ShellStatus.Unavailable ? "Indisponível" : "Não verificado"
            : state.Value.ToDisplayLabel();
        return new(label, icon, status, stateLabel, detail ?? stateLabel, automationId);
    }

    private static bool IsSameVersion(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        string a = left.Trim().TrimStart('v', 'V');
        string b = right.Trim().TrimStart('v', 'V');
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsManagerUpdatePending(SelfUpdateStatusDto? status) =>
        status is { AvailableVersion.Length: > 0, OperationState: SelfUpdateOperationState.Available or
            SelfUpdateOperationState.Prepared or SelfUpdateOperationState.WaitingForMaintenance } &&
        !IsSameVersion(status.AvailableVersion, status.InstalledVersion);

    private ShellUpdateRow ManagerUpdateRow(SelfUpdateStatusDto? status)
    {
        (ShellStatus mark, string label) = status switch
        {
            null when IsWorkerModeEnabled && !IsWorkerConnected => (ShellStatus.Unavailable, "Indisponível"),
            null => (ShellStatus.Unknown, "Não verificado"),
            { OperationState: SelfUpdateOperationState.Failed or SelfUpdateOperationState.Quarantined or SelfUpdateOperationState.RecoveryRequired } =>
                (ShellStatus.Failure, ManagerUpdateSummaryText),
            { SignatureStatus: SignatureStatus.ChannelNotConfigured } => (ShellStatus.Unavailable, "Canal não configurado"),
            { LastError.Length: > 0 } => (ShellStatus.Failure, "Falha na verificação"),
            { OperationState: SelfUpdateOperationState.Available or SelfUpdateOperationState.Prepared or SelfUpdateOperationState.RolledBack }
                when !IsSameVersion(status.AvailableVersion, status.InstalledVersion) =>
                (ShellStatus.Attention, ManagerUpdateSummaryText),
            { OperationState: SelfUpdateOperationState.Available or SelfUpdateOperationState.Prepared }
                when IsSameVersion(status.AvailableVersion, status.InstalledVersion) =>
                (ShellStatus.Healthy, "Atualizado"),
            { OperationState: SelfUpdateOperationState.Completed } => (ShellStatus.Healthy, "Atualizado"),
            { OperationState: SelfUpdateOperationState.Idle, LastCheckUtc: not null, SignatureStatus: SignatureStatus.Valid }
                when string.IsNullOrEmpty(status.AvailableVersion) || IsSameVersion(status.AvailableVersion, status.InstalledVersion) => (ShellStatus.Healthy, "Atualizado"),
            { OperationState: SelfUpdateOperationState.Idle } => (ShellStatus.Unknown, "Não confirmado"),
            _ => (ShellStatus.Busy, ManagerUpdateSummaryText)
        };
        return new("Gestor", "Panel", mark, label, status?.PhaseMessage ?? label, "RightUpdManager");
    }
}

