using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;

namespace CS2Servers.Desktop.Views;

public partial class AutomationsView : UserControl, IModuleView
{
    private static readonly SolidColorBrush RunningBrush = FreezeBrush(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush EnabledBrush = FreezeBrush(0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush DisabledBrush = FreezeBrush(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush ErrorBrush = FreezeBrush(0xF8, 0x71, 0x71);

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    internal sealed class TaskRowItem
    {
        public TaskRowItem(AutomationTaskDefinition task, bool isRunning, bool canRunNow)
        {
            Task = task;
            IsRunning = isRunning;
            CanRunNow = canRunNow && !isRunning;
        }

        public AutomationTaskDefinition Task { get; }
        public bool IsRunning { get; }
        public string StateBadge => IsRunning ? "Em execução" : Task.IsEnabled ? "Ativa" : "Inativa";
        public Brush StateColor => IsRunning
            ? RunningBrush
            : Task.IsEnabled
                ? EnabledBrush
                : DisabledBrush;
        public string SubtitleLine => $"{Task.KindLabel} · Alvo: {(Task.TargetScope == AutomationTargetScope.SharedBase || Task.TargetInstanceIds.Count == 0 ? "Base partilhada" : string.Join(", ", Task.TargetInstanceIds))}";
        public string ScheduleSummary => Task.ScheduleMode == ScheduleMode.Interval
            ? $"A cada {Task.IntervalMinutes} min · Perdida: {(Task.MissedPolicy == MissedTaskPolicy.RunOnceOnStartup ? "Executar 1x ao abrir" : "Ignorar")}"
            : $"Diário às {(Task.TimeOfDay ?? new TimeOnly(6, 0)):HH:mm} ({(Task.DaysOfWeek.Count == 0 ? "Todos os dias" : string.Join(", ", Task.DaysOfWeek.Select(ShortDay)))}) · Perdida: {(Task.MissedPolicy == MissedTaskPolicy.RunOnceOnStartup ? "Executar 1x ao abrir" : "Ignorar")}";
        public string RunTimesSummary =>
            $"Última: {(Task.LastRunUtc.HasValue ? Task.LastRunUtc.Value.LocalDateTime.ToString("g") : "Nunca")} · Próxima: {(Task.NextRunUtc.HasValue ? Task.NextRunUtc.Value.LocalDateTime.ToString("g") : "—")}";
        public string LastMessageSummary => string.IsNullOrWhiteSpace(Task.LastMessage)
            ? ""
            : $"Último resultado ({Task.LastStatus}): {Task.LastMessage}";
        public string UpcomingLine =>
            $"{Task.Name} ({Task.KindLabel}) — {Task.NextRunUtc?.LocalDateTime.ToString("g") ?? "—"}";
        public string ToggleLabel => Task.IsEnabled ? "Desativar" : "Ativar";
        public bool CanRunNow { get; }
        public Visibility CancelVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;

        private static string ShortDay(DayOfWeek d) => d switch
        {
            DayOfWeek.Monday => "Seg",
            DayOfWeek.Tuesday => "Ter",
            DayOfWeek.Wednesday => "Qua",
            DayOfWeek.Thursday => "Qui",
            DayOfWeek.Friday => "Sex",
            DayOfWeek.Saturday => "Sáb",
            DayOfWeek.Sunday => "Dom",
            _ => d.ToString()
        };
    }

    internal sealed class MaintenanceRowItem
    {
        public MaintenanceRowItem(MaintenanceOperationRecord record)
        {
            Record = record;
            StateBadge = record.State.ToDisplayLabel();
            StateColor = record.State switch
            {
                MaintenanceOperationState.Completed or MaintenanceOperationState.RolledBack => EnabledBrush,
                MaintenanceOperationState.Failed or MaintenanceOperationState.Quarantined or MaintenanceOperationState.RecoveryRequired => ErrorBrush,
                MaintenanceOperationState.Deferred or MaintenanceOperationState.WaitingForMaintenance
                    or MaintenanceOperationState.Preparing or MaintenanceOperationState.BackingUp
                    or MaintenanceOperationState.StoppingServers or MaintenanceOperationState.Applying
                    or MaintenanceOperationState.RestartingServers or MaintenanceOperationState.Validating
                    or MaintenanceOperationState.RollingBack => RunningBrush,
                _ => DisabledBrush
            };

            string instText = record.AffectedInstanceIds.Count == 0 ? "Base partilhada" : string.Join(", ", record.AffectedInstanceIds);
            TargetLine = $"{record.Kind.ToKindDisplayLabel()} · Base: {record.DisplayBasePath} · Instâncias: {instText}";

            string nextText = record.NextAttemptUtc.HasValue ? $" · Próx. tentativa: {record.NextAttemptUtc.Value.LocalDateTime:g}" : "";
            string batchText = string.IsNullOrWhiteSpace(record.BatchGroupId) ? "" : $" · Lote {record.BatchGroupId}";
            TimingLine = $"Origem: {record.Origin} · Prioridade: {record.Priority} · Tentativas: {record.AttemptCount}/{record.MaxAttempts}{batchText}{nextText}";

            string? info = record.FailureReason ?? record.DeferReason ?? record.ResultSummary ?? record.Progress.Detail;
            DetailLine = info ?? "";
            DetailColor = record.State is MaintenanceOperationState.Failed or MaintenanceOperationState.Quarantined or MaintenanceOperationState.RecoveryRequired
                ? ErrorBrush
                : (string.IsNullOrWhiteSpace(record.DeferReason) ? DisabledBrush : RunningBrush);
            DetailVisibility = string.IsNullOrWhiteSpace(info) ? Visibility.Collapsed : Visibility.Visible;

            CancelVisibility = record.State.CanCancelSafely() ? Visibility.Visible : Visibility.Collapsed;
            RetryVisibility = record.State is MaintenanceOperationState.Failed or MaintenanceOperationState.Deferred
                ? Visibility.Visible : Visibility.Collapsed;
            ResolveRecoveryVisibility = record.State == MaintenanceOperationState.RecoveryRequired
                ? Visibility.Visible : Visibility.Collapsed;
        }

        public MaintenanceOperationRecord Record { get; }
        public string StateBadge { get; }
        public Brush StateColor { get; }
        public string TargetLine { get; }
        public string TimingLine { get; }
        public string DetailLine { get; }
        public Brush DetailColor { get; }
        public Visibility DetailVisibility { get; }
        public Visibility CancelVisibility { get; }
        public Visibility RetryVisibility { get; }
        public Visibility ResolveRecoveryVisibility { get; }
    }

    internal sealed class ComponentUpdateRowItem
    {
        public ComponentUpdateRowItem(ComponentUpdateRecord record)
        {
            Record = record;
            StateBadge = record.State.ToDisplayLabel();
            StateColor = record.State switch
            {
                ComponentUpdateState.UpToDate or ComponentUpdateState.Restored => EnabledBrush,
                ComponentUpdateState.Failed or ComponentUpdateState.Incompatible => ErrorBrush,
                ComponentUpdateState.UpdateAvailable or ComponentUpdateState.Checking or ComponentUpdateState.Downloading
                    or ComponentUpdateState.WaitingForMaintenance or ComponentUpdateState.Updating or ComponentUpdateState.Validating => RunningBrush,
                _ => DisabledBrush
            };

            CompatibilityBadge = record.CompatibilityState.ToDisplayLabel();
            CompatibilityColor = record.CompatibilityState switch
            {
                ComponentCompatibilityState.Compatible => EnabledBrush,
                ComponentCompatibilityState.Warning => RunningBrush,
                ComponentCompatibilityState.Incompatible or ComponentCompatibilityState.DependencyMissing => ErrorBrush,
                _ => DisabledBrush
            };

            string inst = string.IsNullOrWhiteSpace(record.InstalledVersion) ? "Não instalada/desconhecida" : record.InstalledVersion;
            string avail = string.IsNullOrWhiteSpace(record.LatestAvailableVersion) ? "Não consultada" : record.LatestAvailableVersion;
            VersionLine = $"Instalada: {inst} · Disponível: {avail} · Fonte: {record.OfficialSource}";

            string pin = record.Policy == ComponentUpdatePolicy.Pinned && !string.IsNullOrWhiteSpace(record.PinnedVersion)
                ? $" ({record.PinnedVersion})"
                : "";
            string lastC = record.LastCheckUtc.HasValue ? record.LastCheckUtc.Value.LocalDateTime.ToString("g") : "Nunca";
            string nextC = record.NextCheckUtc.HasValue ? record.NextCheckUtc.Value.LocalDateTime.ToString("g") : "—";
            PolicyTimingLine = $"Política: {record.Policy.ToDisplayLabel()}{pin} · A cada {record.CheckIntervalMinutes} min · Última: {lastC} · Próxima: {nextC}";

            string? detail = record.RecoveryState ?? record.LastResultSummary ?? record.CompatibilityDetail;
            DetailLine = detail ?? "";
            DetailColor = record.State is ComponentUpdateState.Failed or ComponentUpdateState.Incompatible ? ErrorBrush : DisabledBrush;
            DetailVisibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
            CanApplyNow = record.Policy != ComponentUpdatePolicy.Pinned && record.State != ComponentUpdateState.Incompatible;
        }

        public ComponentUpdateRecord Record { get; }
        public string StateBadge { get; }
        public Brush StateColor { get; }
        public string CompatibilityBadge { get; }
        public Brush CompatibilityColor { get; }
        public string VersionLine { get; }
        public string PolicyTimingLine { get; }
        public string DetailLine { get; }
        public Brush DetailColor { get; }
        public Visibility DetailVisibility { get; }
        public bool CanApplyNow { get; }
    }

    internal sealed class RecoveryStateItem(string headerLine, string detailLine, string circuitBadge, Brush circuitBrush)
    {
        public string HeaderLine { get; } = headerLine;
        public string DetailLine { get; } = detailLine;
        public string CircuitBadge { get; } = circuitBadge;
        public Brush CircuitBrush { get; } = circuitBrush;
    }

    private readonly AutomationSchedulerService scheduler;
    private readonly AutoRecoveryCoordinator autoRecovery;
    private readonly InstanceLifecycleManager? lifecycle;
    private readonly Func<IReadOnlyList<(string Id, string Label)>> resolveInstances;
    private readonly Func<bool> isProfileModeActive;
    private readonly Action onAutomationsChanged;
    private readonly MaintenanceOrchestratorService? orchestrator;
    private readonly CentralUpdateCoordinatorService? centralUpdates;
    private readonly WorkerBridgeService? workerBridge;
    private readonly Func<bool>? isWorkerModeActive;

    private bool ShouldDelegateToWorker => workerBridge is not null && isWorkerModeActive?.Invoke() == true && isProfileModeActive();

    private IReadOnlyList<AutomationTaskDefinition> allTasks = [];
    private IReadOnlyList<AutomationHistoryEntry> allHistory = [];
    private IReadOnlySet<string> runningIds = new HashSet<string>(StringComparer.Ordinal);
    private bool loadingPolicy;
    private bool loadingBaseAutoToggle;
    private bool disposed;
    private int refreshQueued;

    public AutomationsView(
        AutomationSchedulerService scheduler,
        AutoRecoveryCoordinator autoRecovery,
        InstanceLifecycleManager? lifecycle,
        Func<IReadOnlyList<(string Id, string Label)>> resolveInstances,
        Func<bool> isProfileModeActive,
        Action onAutomationsChanged,
        MaintenanceOrchestratorService? orchestrator = null,
        CentralUpdateCoordinatorService? centralUpdates = null,
        WorkerBridgeService? workerBridge = null,
        Func<bool>? isWorkerModeActive = null)
    {
        InitializeComponent();
        this.scheduler = scheduler;
        this.autoRecovery = autoRecovery;
        this.lifecycle = lifecycle;
        this.resolveInstances = resolveInstances;
        this.isProfileModeActive = isProfileModeActive;
        this.onAutomationsChanged = onAutomationsChanged;
        this.orchestrator = orchestrator;
        this.centralUpdates = centralUpdates;
        this.workerBridge = workerBridge;
        this.isWorkerModeActive = isWorkerModeActive;

        scheduler.TasksChanged += OnSchedulerUpdated;
        scheduler.HistoryChanged += OnSchedulerUpdated;
        scheduler.RunningTasksChanged += OnSchedulerUpdated;
        autoRecovery.StateChanged += OnRecoveryStateChanged;
        if (this.orchestrator is not null)
            this.orchestrator.StateChanged += OnOrchestratorUpdated;
        if (this.centralUpdates is not null)
            this.centralUpdates.StateChanged += OnCentralUpdatesUpdated;
    }

    public void SelectTab(string tabAutomationId)
    {
        if (AutomationsTabs is null) return;
        foreach (var item in AutomationsTabs.Items.OfType<TabItem>())
        {
            if (string.Equals(System.Windows.Automation.AutomationProperties.GetAutomationId(item), tabAutomationId, StringComparison.Ordinal))
            {
                AutomationsTabs.SelectedItem = item;
                break;
            }
        }
    }

    public bool HasActiveOperation => runningIds.Count > 0;
    public string ActiveOperationDescription => $"Automatização em curso ({runningIds.Count} tarefa(s))";
    public event Action? ActiveOperationCompleted;

    public void SaveUiState(ModuleUiStateCache cache)
    {
        cache.Save(NavSection.Automations, new ModuleUiState(
            SelectedTabIndex: AutomationsTabs.SelectedIndex,
            SearchQuery: TaskSearchBox.Text,
            FilterIndex: TaskFilterBox.SelectedIndex,
            SelectedInstanceId: SelectedRecoveryInstanceId,
            SecondarySearchQuery: HistorySearchBox.Text,
            SecondaryFilterIndex: HistoryFilterBox.SelectedIndex));
    }

    public void RestoreUiState(ModuleUiStateCache cache)
    {
        var st = cache.TryGet(NavSection.Automations);
        if (st is null) return;
        AutomationsTabs.SelectedIndex = Math.Clamp(st.SelectedTabIndex, 0, Math.Max(0, AutomationsTabs.Items.Count - 1));
        TaskSearchBox.Text = st.SearchQuery;
        if (st.FilterIndex >= 0 && st.FilterIndex < TaskFilterBox.Items.Count)
            TaskFilterBox.SelectedIndex = st.FilterIndex;
        HistorySearchBox.Text = st.SecondarySearchQuery;
        if (st.SecondaryFilterIndex >= 0 && st.SecondaryFilterIndex < HistoryFilterBox.Items.Count)
            HistoryFilterBox.SelectedIndex = st.SecondaryFilterIndex;
        if (!string.IsNullOrEmpty(st.SelectedInstanceId))
        {
            PopulateRecoveryInstances();
            for (int i = 0; i < RecoveryInstanceCombo.Items.Count; i++)
            {
                if ((RecoveryInstanceCombo.Items[i] as ComboBoxItem)?.Tag as string == st.SelectedInstanceId)
                {
                    RecoveryInstanceCombo.SelectedIndex = i;
                    break;
                }
            }
        }
    }

    public void OnNavigatedTo()
    {
        if (disposed) return;
        PopulateRecoveryInstances();
        RefreshAllViews();
    }

    public void OnNavigatedFrom()
    {
        // O agendador central continua ativo enquanto o gestor permanecer aberto.
    }

    public void ApplyResponsiveLayout(double centralWidth, double centralHeight)
    {
        AutomationsKpiGrid.Columns = centralWidth < 460 ? 1 : (centralWidth < 740 ? 2 : 4);
        MonitoringTopGrid.Columns = centralWidth < 760 ? 1 : 2;
        AutomationsRootGrid.Height = Math.Max(580, centralHeight);
    }

    public void CancelActiveOperation()
    {
        foreach (string id in runningIds.ToArray())
            scheduler.CancelTaskExecution(id);
    }

    private Window? OwnerWindow => Window.GetWindow(this);

    private void OnSchedulerUpdated()
    {
        if (disposed) return;
        if (Interlocked.Exchange(ref refreshQueued, 1) == 1) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref refreshQueued, 0);
            if (!disposed) RefreshAllViews();
        });
    }

    private void OnRecoveryStateChanged(AutoRecoveryRuntimeState _)
    {
        if (disposed) return;
        Dispatcher.BeginInvoke(() => { if (!disposed) RefreshMonitoringTab(); });
    }

    private void PopulateRecoveryInstances()
    {
        string? prev = SelectedRecoveryInstanceId;
        var list = resolveInstances();
        RecoveryInstanceCombo.Items.Clear();
        foreach (var item in list)
            RecoveryInstanceCombo.Items.Add(new ComboBoxItem { Tag = item.Id, Content = $"{item.Label} ({item.Id})" });

        if (RecoveryInstanceCombo.Items.Count > 0)
        {
            int idx = prev is null ? -1 : Enumerable.Range(0, RecoveryInstanceCombo.Items.Count)
                .FirstOrDefault(i => (RecoveryInstanceCombo.Items[i] as ComboBoxItem)?.Tag as string == prev, -1);
            RecoveryInstanceCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
    }

    public void RefreshAllViews()
    {
        if (disposed) return;
        bool profileMode = isProfileModeActive();
        SchedulerStatusText.Text = ShouldDelegateToWorker
            ? "Agendador central gerido pelo Worker autónomo 24/7 (continua ativo após fechar a interface)."
            : (profileMode
                ? "Agendador central ativo no modo autónomo local (sem processo Worker separado)."
                : "Modo de demonstração ativo: é possível visualizar, mas automatizações reais permanecem bloqueadas.");

        if (ShouldDelegateToWorker)
            _ = RefreshFromWorkerSnapshotAsync();

        bool hadRunning = runningIds.Count > 0;
        allTasks = scheduler.GetTasksSnapshot();
        allHistory = scheduler.GetHistorySnapshot();
        runningIds = scheduler.GetRunningTaskIdsSnapshot();
        if (hadRunning && runningIds.Count == 0)
            ActiveOperationCompleted?.Invoke();

        int enabledCount = allTasks.Count(t => t.IsEnabled);
        int succeededCount = allHistory.Count(h => h.Status == AutomationExecutionStatus.Succeeded);
        int failedCount = allHistory.Count(h => h.Status == AutomationExecutionStatus.Failed);
        int deferredCount = allHistory.Count(h => h.Status == AutomationExecutionStatus.SkippedOrDeferred);

        ActiveTasksKpi.Value = enabledCount.ToString();
        ActiveTasksKpi.Subtitle = $"Total de {allTasks.Count} tarefa(s)";
        SucceededKpi.Value = succeededCount.ToString();
        FailedKpi.Value = failedCount.ToString();
        DeferredKpi.Value = deferredCount.ToString();

        ApplyTaskFilter();
        RefreshMonitoringTab();
        ApplyHistoryFilter();
        RefreshMaintenanceCenter();
        RefreshComponentUpdatesTab();
    }

    private int workerSnapshotRefreshing;

    private async Task RefreshFromWorkerSnapshotAsync()
    {
        if (disposed || workerBridge is null || Interlocked.Exchange(ref workerSnapshotRefreshing, 1) == 1)
            return;
        try
        {
            var snap = await workerBridge.GetOperationalSnapshotAsync();
            if (disposed) return;
            var workerTasks = WorkerBridgeService.DeserializePayload<IReadOnlyList<AutomationTaskDefinition>>(snap.AutomationsJson);
            if (workerTasks is not null)
            {
                allTasks = workerTasks;
                ActiveTasksKpi.Value = allTasks.Count(t => t.IsEnabled).ToString();
                ActiveTasksKpi.Subtitle = $"Total de {allTasks.Count} tarefa(s)";
                ApplyTaskFilter();
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref workerSnapshotRefreshing, 0);
        }
    }

    private void OnCentralUpdatesUpdated()
    {
        if (disposed) return;
        if (Interlocked.Exchange(ref refreshQueued, 1) == 1) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref refreshQueued, 0);
            if (!disposed) RefreshComponentUpdatesTab();
        });
    }

    private void RefreshComponentUpdatesTab()
    {
        if (disposed || ComponentUpdatesList is null) return;
        if (centralUpdates is null)
        {
            UpdSummaryMonitoredText.Text = "Monitorizados: 0";
            UpdLastStatusText.Text = "Coordenador de atualizações indisponível neste modo.";
            ComponentUpdatesList.ItemsSource = Array.Empty<ComponentUpdateRowItem>();
            return;
        }

        var doc = centralUpdates.GetSnapshot();
        var records = doc.Components.ToArray();
        int available = records.Count(r => r.UpdatePending);
        int autoCount = records.Count(r => r.Policy == ComponentUpdatePolicy.Automatic && r.AutomaticEnabled);
        int alertCount = records.Count(r => r.State is ComponentUpdateState.Incompatible or ComponentUpdateState.Failed ||
                                            r.CompatibilityState is ComponentCompatibilityState.Incompatible or ComponentCompatibilityState.DependencyMissing);

        UpdSummaryMonitoredText.Text = $"Monitorizados: {records.Length}";
        UpdSummaryAvailableText.Text = $"Disponíveis: {available}";
        UpdSummaryAutoText.Text = $"Automáticas ativas: {autoCount}";
        UpdSummaryAlertsText.Text = $"Alertas/Incompat.: {alertCount}";

        var activeBs = doc.BaseSettings.Values.FirstOrDefault();
        loadingBaseAutoToggle = true;
        try
        {
            BaseAutoUpdatesCheck.IsChecked = activeBs?.AutomaticUpdatesEnabled == true;
            BaseAutoUpdatesCheck.IsEnabled = activeBs is not null && isProfileModeActive();
        }
        finally
        {
            loadingBaseAutoToggle = false;
        }

        if (activeBs?.HasPriorityAlert == true && !string.IsNullOrWhiteSpace(activeBs.PriorityAlertMessage))
        {
            UpdPriorityAlertText.Text = activeBs.PriorityAlertMessage;
            UpdPriorityAlertBanner.Visibility = Visibility.Visible;
        }
        else
        {
            UpdPriorityAlertBanner.Visibility = Visibility.Collapsed;
        }

        var httpStats = centralUpdates.GetAggregatedHttpStats();
        UpdHttpMetricsText.Text =
            $"Intervalos padrão: Base CS2 15m, SteamCMD 24h, Frameworks/Plugins/Workshop 60m · HTTP enviados: {httpStats.RequestsSent} · Cache 304: {httpStats.CacheHits304} · Rate limits: {httpStats.RateLimitHits}";

        var rows = records.Select(r => new ComponentUpdateRowItem(r)).ToArray();
        ComponentUpdatesList.ItemsSource = rows;
        var summary = centralUpdates.GetDashboardSummary();
        UpdLastStatusText.Text = summary.LastCheckedDisplayText;
        UpdCheckAllBtn.IsEnabled = isProfileModeActive();
        UpdApplyBatchBtn.IsEnabled = isProfileModeActive() && available > 0;
    }

    private async void BaseAutoUpdatesChanged(object sender, RoutedEventArgs e)
    {
        if (loadingBaseAutoToggle || centralUpdates is null || !isProfileModeActive()) return;
        var doc = centralUpdates.GetSnapshot();
        string? basePath = doc.Components.Select(c => c.BasePhysicalPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
        if (string.IsNullOrWhiteSpace(basePath)) return;
        try
        {
            await centralUpdates.SetBaseAutomaticUpdatesAsync(basePath, BaseAutoUpdatesCheck.IsChecked == true);
            RefreshComponentUpdatesTab();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Atualizações automáticas", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void DismissPriorityAlertClick(object sender, RoutedEventArgs e)
    {
        if (centralUpdates is null) return;
        string? basePath = centralUpdates.GetSnapshot().Components.Select(c => c.BasePhysicalPath).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
        if (!string.IsNullOrWhiteSpace(basePath))
            await centralUpdates.ClearBasePriorityAlertAsync(basePath);
        RefreshComponentUpdatesTab();
    }

    private async void UpdCheckAllClick(object sender, RoutedEventArgs e)
    {
        if (centralUpdates is null || !isProfileModeActive()) return;
        UpdCheckAllBtn.IsEnabled = false;
        UpdLastStatusText.Text = "A verificar todos os componentes nas fontes oficiais…";
        try
        {
            if (ShouldDelegateToWorker)
            {
                var resp = await workerBridge!.CheckAllUpdatesAsync();
                UpdLastStatusText.Text = resp.Summary;
            }
            else
            {
                await centralUpdates.CheckAllNowAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Verificar atualizações", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RefreshComponentUpdatesTab();
        }
    }

    private async void UpdApplyBatchClick(object sender, RoutedEventArgs e)
    {
        if (centralUpdates is null || !isProfileModeActive()) return;
        UpdApplyBatchBtn.IsEnabled = false;
        try
        {
            if (ShouldDelegateToWorker)
            {
                var resp = await workerBridge!.EnqueueGroupedUpdatesAsync();
                UpdLastStatusText.Text = resp.Summary;
            }
            else
            {
                int count = await centralUpdates.EnqueueGroupedPendingUpdatesAsync();
                UpdLastStatusText.Text = count > 0
                    ? $"Lote coordenado executado ({count} componente(s))."
                    : "Nenhuma atualização elegível pendente.";
            }
            onAutomationsChanged();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Atualização em lote", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RefreshComponentUpdatesTab();
            RefreshMaintenanceCenter();
        }
    }

    private async void UpdCheckSingleClick(object sender, RoutedEventArgs e)
    {
        if (centralUpdates is null || !isProfileModeActive() || sender is not Button { Tag: ManagedComponentKind kind }) return;
        try
        {
            if (ShouldDelegateToWorker)
                await workerBridge!.CheckComponentUpdateAsync(kind);
            else
                await centralUpdates.CheckComponentNowAsync(kind);
            RefreshComponentUpdatesTab();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Verificar componente", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void UpdApplySingleClick(object sender, RoutedEventArgs e)
    {
        if (centralUpdates is null || !isProfileModeActive() || sender is not Button { Tag: ManagedComponentKind kind }) return;
        try
        {
            if (ShouldDelegateToWorker)
                await workerBridge!.EnqueueComponentUpdateAsync(kind);
            else
                await centralUpdates.EnqueueUpdateNowAsync(kind);
            onAutomationsChanged();
            RefreshComponentUpdatesTab();
            RefreshMaintenanceCenter();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Atualizar componente", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void UpdConfigureSingleClick(object sender, RoutedEventArgs e)
    {
        if (centralUpdates is null || !isProfileModeActive() || sender is not Button { Tag: ComponentUpdateRecord rec }) return;
        var dlg = new ComponentUpdatePolicyDialog(OwnerWindow, rec);
        if (dlg.ShowDialog() == true)
        {
            try
            {
                await centralUpdates.UpdateComponentPolicyAsync(
                    rec.ComponentKind,
                    dlg.SelectedPolicy,
                    dlg.SelectedAutomaticEnabled,
                    dlg.SelectedIntervalMinutes,
                    dlg.SelectedPinnedVersion);
                RefreshComponentUpdatesTab();
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException)
            {
                MessageBox.Show(OwnerWindow, ex.Message, "Política de atualização", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void UpdOpenHistoryClick(object sender, RoutedEventArgs e)
    {
        SelectTab("AutoTabMaintenance");
    }

    private void OnOrchestratorUpdated()
    {
        if (disposed) return;
        if (Interlocked.Exchange(ref refreshQueued, 1) == 1) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            Interlocked.Exchange(ref refreshQueued, 0);
            if (!disposed) RefreshMaintenanceCenter();
        });
    }

    private void RefreshMaintenanceCenter()
    {
        if (disposed || MaintOperationsList is null) return;
        if (orchestrator is null)
        {
            MaintActiveTitleText.Text = "Orquestrador de manutenção indisponível neste modo.";
            MaintActiveProgressBar.IsIndeterminate = false;
            MaintActiveProgressBar.Value = 0;
            MaintOperationsList.ItemsSource = Array.Empty<MaintenanceRowItem>();
            MaintCountText.Text = "0 operação(ões)";
            return;
        }

        var doc = orchestrator.GetSnapshot();
        int pending = doc.Queue.Count(q => q.State is MaintenanceOperationState.Pending or MaintenanceOperationState.WaitingForMaintenance);
        int running = doc.Queue.Count(q => q.State.IsInProgress());
        int deferred = doc.Queue.Count(q => q.State == MaintenanceOperationState.Deferred);
        int completed = doc.History.Count(h => h.State is MaintenanceOperationState.Completed or MaintenanceOperationState.RolledBack);
        int failedRec = doc.Queue.Count(q => q.State is MaintenanceOperationState.Failed or MaintenanceOperationState.RecoveryRequired) +
                        doc.History.Count(h => h.State is MaintenanceOperationState.Failed or MaintenanceOperationState.Quarantined);

        MaintSummaryPendingText.Text = $"Pendentes: {pending}";
        MaintSummaryRunningText.Text = $"Em execução: {running}";
        MaintSummaryDeferredText.Text = $"Adiadas: {deferred}";
        MaintSummaryCompletedText.Text = $"Concluídas: {completed}";
        MaintSummaryFailedText.Text = $"Falhas/Recup.: {failedRec}";

        if (doc.BlockedBasesRequiringRecovery.Count > 0)
        {
            MaintRecoveryBannerText.Visibility = Visibility.Visible;
            MaintRecoveryBannerText.Text = $"Recuperação necessária ({doc.BlockedBasesRequiringRecovery.Count} base(s) bloqueada(s)): " +
                string.Join(" | ", doc.BlockedBasesRequiringRecovery.Values);
        }
        else
        {
            MaintRecoveryBannerText.Visibility = Visibility.Collapsed;
            MaintRecoveryBannerText.Text = "";
        }

        var featured = doc.Queue.FirstOrDefault(q => q.State.IsInProgress())
            ?? doc.Queue.FirstOrDefault(q => q.State == MaintenanceOperationState.RecoveryRequired)
            ?? doc.Queue.FirstOrDefault();

        if (featured is not null)
        {
            MaintActiveTitleText.Text = featured.Title;
            MaintActiveStateBadge.Text = featured.State.ToDisplayLabel();
            MaintActiveStateBadge.Foreground = featured.State.IsInProgress()
                ? RunningBrush
                : featured.State is MaintenanceOperationState.Failed or MaintenanceOperationState.RecoveryRequired
                    ? ErrorBrush
                    : DisabledBrush;
            string instLabel = featured.AffectedInstanceIds.Count == 0 ? "Base partilhada" : string.Join(", ", featured.AffectedInstanceIds);
            MaintActiveBaseText.Text = $"Base CS2: {featured.DisplayBasePath} · Instâncias afetadas: {instLabel}";
            MaintActivePhaseText.Text = $"Fase atual: {featured.Progress.PhaseLabel}" +
                (string.IsNullOrWhiteSpace(featured.Progress.Detail) ? "" : $" — {featured.Progress.Detail}");

            if (featured.Progress.Percent is double pct)
            {
                MaintActiveProgressBar.IsIndeterminate = false;
                MaintActiveProgressBar.Value = Math.Clamp(pct, 0, 100);
            }
            else if (featured.State.IsInProgress())
            {
                // Do not invent fake numeric percentages when service provides no deterministic percentage
                MaintActiveProgressBar.IsIndeterminate = true;
            }
            else
            {
                MaintActiveProgressBar.IsIndeterminate = false;
                MaintActiveProgressBar.Value = 0;
            }
        }
        else
        {
            var latestDone = doc.History.LastOrDefault();
            MaintActiveTitleText.Text = latestDone is not null
                ? $"Última concluída: {latestDone.Title} ({latestDone.State.ToDisplayLabel()})"
                : "Sem operações de manutenção em curso.";
            MaintActiveStateBadge.Text = latestDone is not null ? latestDone.State.ToDisplayLabel() : "Inativo";
            MaintActiveStateBadge.Foreground = latestDone?.State == MaintenanceOperationState.Completed ? EnabledBrush : DisabledBrush;
            MaintActiveBaseText.Text = latestDone is not null
                ? $"Base CS2: {latestDone.DisplayBasePath} · Resultado: {latestDone.ResultSummary ?? "—"}"
                : "Base CS2: — · Instâncias afetadas: —";
            MaintActivePhaseText.Text = "Fases: Preparação → Backup → Paragem → Aplicação → Reinício → Validação";
            MaintActiveProgressBar.IsIndeterminate = false;
            MaintActiveProgressBar.Value = latestDone?.State == MaintenanceOperationState.Completed ? 100 : 0;
        }

        int filterIdx = MaintFilterCombo.SelectedIndex;
        IEnumerable<MaintenanceOperationRecord> combined = doc.Queue.Concat(doc.History.Reverse());
        combined = filterIdx switch
        {
            1 => doc.Queue.Where(q => q.State.IsInProgress() || q.State is MaintenanceOperationState.Pending or MaintenanceOperationState.WaitingForMaintenance),
            2 => doc.Queue.Where(q => q.State == MaintenanceOperationState.Deferred),
            3 => combined.Where(o => o.State is MaintenanceOperationState.Failed or MaintenanceOperationState.Quarantined or MaintenanceOperationState.RecoveryRequired),
            4 => doc.History.Reverse().Where(h => h.State is MaintenanceOperationState.Completed or MaintenanceOperationState.RolledBack or MaintenanceOperationState.Cancelled),
            _ => combined
        };

        var rows = combined.Select(r => new MaintenanceRowItem(r)).ToArray();
        MaintOperationsList.ItemsSource = rows;
        MaintCountText.Text = $"{rows.Length} registo(s)";
        MaintProcessBtn.IsEnabled = orchestrator is not null && isProfileModeActive() &&
            doc.Queue.Any(q => q.State is MaintenanceOperationState.Pending or MaintenanceOperationState.WaitingForMaintenance or MaintenanceOperationState.Deferred or MaintenanceOperationState.Failed);
    }

    private void MaintFilterChanged(object sender, SelectionChangedEventArgs e) => RefreshMaintenanceCenter();

    private async void MaintProcessClick(object sender, RoutedEventArgs e)
    {
        if (orchestrator is null || !isProfileModeActive()) return;
        MaintProcessBtn.IsEnabled = false;
        try
        {
            if (ShouldDelegateToWorker)
                await workerBridge!.ProcessMaintenancePendingAsync();
            else
                await orchestrator.ProcessPendingAsync();
            RefreshMaintenanceCenter();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Central de manutenção", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            RefreshMaintenanceCenter();
        }
    }

    private void MaintDetailsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: MaintenanceOperationRecord rec }) return;
        string details =
            $"ID: {rec.Id}\n" +
            $"Tipo: {rec.Kind.ToKindDisplayLabel()} ({rec.Origin})\n" +
            $"Estado: {rec.State.ToDisplayLabel()}\n" +
            $"Base: {rec.DisplayBasePath}\n" +
            $"Instâncias: {(rec.AffectedInstanceIds.Count == 0 ? "Base partilhada" : string.Join(", ", rec.AffectedInstanceIds))}\n" +
            $"Prioridade: {rec.Priority} · Tentativas: {rec.AttemptCount}/{rec.MaxAttempts}\n" +
            $"Criada: {rec.CreatedUtc.LocalDateTime:g}\n" +
            $"Backup ref.: {rec.BackupReference ?? "—"}\n" +
            $"Recuperação ref.: {rec.RecoveryReference ?? "—"}\n" +
            $"Motivo adiamento: {rec.DeferReason ?? "—"}\n" +
            $"Erro: {rec.FailureReason ?? "—"}\n" +
            $"Resultado: {rec.ResultSummary ?? rec.Progress.Detail ?? "—"}";
        MessageBox.Show(OwnerWindow, details, $"Detalhes · {rec.Title}", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void MaintRetryClick(object sender, RoutedEventArgs e)
    {
        if (orchestrator is null || sender is not Button { Tag: MaintenanceOperationRecord rec }) return;
        try
        {
            if (ShouldDelegateToWorker)
                await workerBridge!.RetryMaintenanceAsync(rec.Id);
            else
                await orchestrator.RetryOperationAsync(rec.Id);
            RefreshMaintenanceCenter();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Repetir operação", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void MaintResolveRecoveryClick(object sender, RoutedEventArgs e)
    {
        if (orchestrator is null || sender is not Button { Tag: MaintenanceOperationRecord rec }) return;
        if (MessageBox.Show(OwnerWindow,
            $"Confirmar que a base '{rec.DisplayBasePath}' foi verificada e desbloquear novas operações?",
            "Resolver bloqueio de recuperação", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        await orchestrator.ResolveRecoveryRequiredAsync(rec.Id, "Resolvido manualmente pelo utilizador na Central de manutenção.");
        RefreshMaintenanceCenter();
    }

    private async void MaintCancelClick(object sender, RoutedEventArgs e)
    {
        if (orchestrator is null || sender is not Button { Tag: MaintenanceOperationRecord rec }) return;
        try
        {
            if (ShouldDelegateToWorker)
                await workerBridge!.CancelMaintenanceAsync(rec.Id);
            else
                await orchestrator.CancelOperationAsync(rec.Id);
            RefreshMaintenanceCenter();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Cancelar operação", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ApplyTaskFilter()
    {
        if (TaskSearchBox is null || TaskFilterBox is null || TasksList is null) return;
        string q = TaskSearchBox.Text.Trim();
        int f = TaskFilterBox.SelectedIndex;
        bool profileMode = isProfileModeActive();

        var filtered = allTasks.Where(t =>
        {
            bool matchFilter = f switch
            {
                1 => t.IsEnabled,
                2 => !t.IsEnabled,
                3 => t.Kind is AutomationKind.ServerStart or AutomationKind.ServerStop or AutomationKind.ServerRestart or AutomationKind.ServerRestartIfEmpty,
                4 => t.Kind is AutomationKind.CheckCs2Updates or AutomationKind.UpdateCs2Base or AutomationKind.CheckExtensionsUpdates or AutomationKind.CheckWorkshopUpdates or AutomationKind.CleanOldLogs or AutomationKind.CreateBackup,
                5 => t.Kind is AutomationKind.RconCommand or AutomationKind.RconSayMessage or AutomationKind.RconChangeMap or AutomationKind.RconExecCfg,
                _ => true
            };
            bool matchQuery = q.Length == 0
                || t.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || t.KindLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (t.Payload?.Contains(q, StringComparison.OrdinalIgnoreCase) == true);
            return matchFilter && matchQuery;
        }).Select(t => new TaskRowItem(t, runningIds.Contains(t.Id), profileMode)).ToArray();

        TasksList.ItemsSource = filtered;
        TasksCountText.Text = $"{filtered.Length} de {allTasks.Count} tarefa(s)";
    }

    private void RefreshMonitoringTab()
    {
        bool profileMode = isProfileModeActive();
        var runningItems = allTasks.Where(t => runningIds.Contains(t.Id))
            .Select(t => new TaskRowItem(t, true, profileMode))
            .ToArray();
        RunningTasksList.ItemsSource = runningItems;
        NoRunningText.Visibility = runningItems.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var upcoming = allTasks
            .Where(t => t.IsEnabled && t.NextRunUtc.HasValue)
            .OrderBy(t => t.NextRunUtc!.Value)
            .Take(8)
            .Select(t => new TaskRowItem(t, runningIds.Contains(t.Id), profileMode))
            .ToArray();
        UpcomingTasksList.ItemsSource = upcoming;
        NoUpcomingText.Visibility = upcoming.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var recStates = autoRecovery.GetRuntimeStatesSnapshot();
        var recPolicies = autoRecovery.GetPoliciesSnapshot();
        var stateCards = new List<RecoveryStateItem>();
        foreach (var p in recPolicies)
        {
            var st = recStates.FirstOrDefault(s => s.InstanceId == p.InstanceId);
            bool broken = p.IsCircuitBroken || st?.IsCircuitBroken == true;
            string policySummary = p.Enabled
                ? $"Ativa · atraso {p.RestartDelaySeconds}s · máx {p.MaxAttempts}/{p.FailureWindowMinutes} min · backoff: {(p.UseProgressiveBackoff ? "sim" : "não")}"
                : "Desativada";
            string runtimeSummary = st is null
                ? "Sem falhas registadas nesta sessão."
                : $"Tentativas na janela: {st.AttemptsInWindow} · {st.StatusMessage}";
            string badge = broken ? "CIRCUIT BREAKER ABERTO" : (p.Enabled ? "Ativa" : "Inativa");
            Brush badgeBrush = broken ? ErrorBrush : (p.Enabled ? EnabledBrush : DisabledBrush);
            stateCards.Add(new RecoveryStateItem($"{p.InstanceId} — {policySummary}", runtimeSummary, badge, badgeBrush));
        }
        RecoveryStatesList.ItemsSource = stateCards;

        var alerts = new List<string>();
        foreach (var item in resolveInstances())
        {
            var snap = lifecycle?.GetSnapshot(item.Id);
            if (snap?.State == InstanceLifecycleState.ExternalConflict)
                alerts.Add($"Conflito externo em {item.Id}: processo/porta externos não geridos pela V2.");
        }
        foreach (var st in recStates.Where(s => s.IsCircuitBroken))
            alerts.Add($"Recuperação automática bloqueada em {st.InstanceId}: {st.StatusMessage}");
        foreach (var h in allHistory.Reverse().Where(h => h.Status is AutomationExecutionStatus.Failed or AutomationExecutionStatus.SkippedOrDeferred).Take(5))
            alerts.Add($"[{h.FinishedUtc.LocalDateTime:g}] {h.TaskName} ({h.TargetLabel}): {h.Message}");

        AlertsList.ItemsSource = alerts;
        NoAlertsText.Visibility = alerts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        string? selId = SelectedRecoveryInstanceId;
        if (!string.IsNullOrEmpty(selId) && !loadingPolicy)
        {
            var selPol = autoRecovery.GetPolicy(selId);
            ResetCircuitBtn.IsEnabled = selPol.IsCircuitBroken || recStates.Any(s => s.InstanceId == selId && s.IsCircuitBroken);
        }
    }

    private void ApplyHistoryFilter()
    {
        if (HistorySearchBox is null || HistoryFilterBox is null || HistoryList is null) return;
        string q = HistorySearchBox.Text.Trim();
        int f = HistoryFilterBox.SelectedIndex;

        var items = allHistory.AsEnumerable().Reverse().Where(h =>
        {
            bool matchFilter = f switch
            {
                1 => h.Status == AutomationExecutionStatus.Succeeded,
                2 => h.Status == AutomationExecutionStatus.Failed,
                3 => h.Status == AutomationExecutionStatus.SkippedOrDeferred,
                4 => h.Status == AutomationExecutionStatus.Cancelled,
                _ => true
            };
            bool matchQuery = q.Length == 0
                || h.TaskName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || h.TargetLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                || h.Message.Contains(q, StringComparison.OrdinalIgnoreCase);
            return matchFilter && matchQuery;
        }).Select(h => $"[{h.FinishedUtc.LocalDateTime:g}] [{h.Status}] {h.TaskName} ({h.TargetLabel}, {h.Duration.TotalSeconds:0.0}s) — {h.Message}").ToArray();

        HistoryList.ItemsSource = items;
    }

    private void TaskFilterChanged(object sender, EventArgs e)
    {
        if (IsLoaded) ApplyTaskFilter();
    }

    private void HistoryFilterChanged(object sender, EventArgs e)
    {
        if (IsLoaded) ApplyHistoryFilter();
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => RefreshAllViews();

    private async void NewTaskClick(object sender, RoutedEventArgs e)
    {
        var dialog = new AutomationTaskDialog(OwnerWindow, resolveInstances());
        if (dialog.ShowDialog() == true && dialog.Result is not null)
        {
            if (ShouldDelegateToWorker)
                await workerBridge!.UpsertAutomationTaskAsync(dialog.Result);
            else
                await scheduler.UpsertTaskAsync(dialog.Result);
            onAutomationsChanged();
            RefreshAllViews();
        }
    }

    private async void EditTaskClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AutomationTaskDefinition task }) return;
        var dialog = new AutomationTaskDialog(OwnerWindow, resolveInstances(), task);
        if (dialog.ShowDialog() == true && dialog.Result is not null)
        {
            if (ShouldDelegateToWorker)
                await workerBridge!.UpsertAutomationTaskAsync(dialog.Result);
            else
                await scheduler.UpsertTaskAsync(dialog.Result);
            onAutomationsChanged();
            RefreshAllViews();
        }
    }

    private async void ToggleTaskClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AutomationTaskDefinition task }) return;
        if (ShouldDelegateToWorker)
            await workerBridge!.SetAutomationTaskEnabledAsync(task.Id, !task.IsEnabled);
        else
            await scheduler.SetTaskEnabledAsync(task.Id, !task.IsEnabled);
        onAutomationsChanged();
        RefreshAllViews();
    }

    private async void RunTaskNowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AutomationTaskDefinition task }) return;
        if (!isProfileModeActive())
        {
            MessageBox.Show(OwnerWindow, "Automatizações reais não podem ser executadas no modo de demonstração.", "Modo de demonstração", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            if (ShouldDelegateToWorker)
            {
                var resp = await workerBridge!.RunAutomationNowAsync(task.Id);
                if (!disposed)
                    SchedulerStatusText.Text = resp.Summary;
            }
            else
            {
                var entry = await scheduler.RunTaskNowAsync(task.Id);
                if (!disposed)
                    SchedulerStatusText.Text = $"Execução manual '{task.Name}': {entry.Status} — {entry.Message}";
            }
            if (!disposed)
            {
                onAutomationsChanged();
                RefreshAllViews();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException or TimeoutException)
        {
            MessageBox.Show(OwnerWindow, ex.Message, "Execução de tarefa", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CancelTaskClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AutomationTaskDefinition task }) return;
        scheduler.CancelTaskExecution(task.Id);
        RefreshAllViews();
    }

    private async void DuplicateTaskClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AutomationTaskDefinition task }) return;
        if (ShouldDelegateToWorker)
        {
            var copy = task with
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Name = task.Name + " (Cópia)",
                IsEnabled = false,
                LastRunUtc = null
            };
            await workerBridge!.UpsertAutomationTaskAsync(copy);
        }
        else
        {
            await scheduler.DuplicateTaskAsync(task.Id);
        }
        onAutomationsChanged();
        RefreshAllViews();
    }

    private async void DeleteTaskClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AutomationTaskDefinition task }) return;
        if (MessageBox.Show(OwnerWindow, $"Remover a tarefa '{task.Name}'?", "Remover automatização", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        if (ShouldDelegateToWorker)
            await workerBridge!.DeleteAutomationTaskAsync(task.Id);
        else
            await scheduler.DeleteTaskAsync(task.Id);
        onAutomationsChanged();
        RefreshAllViews();
    }

    private string? SelectedRecoveryInstanceId =>
        (RecoveryInstanceCombo.SelectedItem as ComboBoxItem)?.Tag as string;

    private void RecoveryInstanceChanged(object sender, SelectionChangedEventArgs e)
    {
        string? id = SelectedRecoveryInstanceId;
        if (string.IsNullOrEmpty(id)) return;
        loadingPolicy = true;
        try
        {
            var policy = autoRecovery.GetPolicy(id);
            RecoveryEnabledCheck.IsChecked = policy.Enabled;
            RecoveryDelayBox.Text = policy.RestartDelaySeconds.ToString();
            RecoveryMaxAttemptsBox.Text = policy.MaxAttempts.ToString();
            RecoveryWindowBox.Text = policy.FailureWindowMinutes.ToString();
            RecoveryBackoffCheck.IsChecked = policy.UseProgressiveBackoff;
            ResetCircuitBtn.IsEnabled = policy.IsCircuitBroken || autoRecovery.GetRuntimeStatesSnapshot().Any(s => s.InstanceId == id && s.IsCircuitBroken);
        }
        finally
        {
            loadingPolicy = false;
        }
    }

    private async void SaveRecoveryPolicyClick(object sender, RoutedEventArgs e)
    {
        if (loadingPolicy) return;
        string? id = SelectedRecoveryInstanceId;
        if (string.IsNullOrEmpty(id)) return;

        if (!int.TryParse(RecoveryDelayBox.Text.Trim(), out int delay) || delay < 1 || delay > 3600 ||
            !int.TryParse(RecoveryMaxAttemptsBox.Text.Trim(), out int max) || max < 1 || max > 20 ||
            !int.TryParse(RecoveryWindowBox.Text.Trim(), out int win) || win < 1 || win > 1440)
        {
            MessageBox.Show(OwnerWindow, "Verifique os valores numéricos (atraso 1–3600s, tentativas 1–20, janela 1–1440 min).", "Política inválida", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var prev = autoRecovery.GetPolicy(id);
        var nextPolicy = new AutoRecoveryPolicy(
            id,
            RecoveryEnabledCheck.IsChecked == true,
            delay,
            max,
            win,
            RecoveryBackoffCheck.IsChecked == true,
            prev.IsCircuitBroken);

        if (ShouldDelegateToWorker)
            await workerBridge!.SaveRecoveryPolicyAsync(nextPolicy);
        else
            await scheduler.SetRecoveryPolicyAsync(nextPolicy);

        SchedulerStatusText.Text = $"Política de recuperação automática guardada para {id}.";
        RefreshMonitoringTab();
    }

    private async void ResetCircuitBreakerClick(object sender, RoutedEventArgs e)
    {
        string? id = SelectedRecoveryInstanceId;
        if (string.IsNullOrEmpty(id)) return;
        if (ShouldDelegateToWorker)
            await workerBridge!.ResetCircuitBreakerAsync(id);
        else
            await scheduler.ResetRecoveryCircuitBreakerAsync(id);
        ResetCircuitBtn.IsEnabled = false;
        SchedulerStatusText.Text = $"Bloqueio de recuperação automática rearmado em {id}.";
        RefreshMonitoringTab();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        scheduler.TasksChanged -= OnSchedulerUpdated;
        scheduler.HistoryChanged -= OnSchedulerUpdated;
        scheduler.RunningTasksChanged -= OnSchedulerUpdated;
        autoRecovery.StateChanged -= OnRecoveryStateChanged;
        if (orchestrator is not null)
            orchestrator.StateChanged -= OnOrchestratorUpdated;
        if (centralUpdates is not null)
            centralUpdates.StateChanged -= OnCentralUpdatesUpdated;
        TasksList.ItemsSource = null;
        RunningTasksList.ItemsSource = null;
        UpcomingTasksList.ItemsSource = null;
        RecoveryStatesList.ItemsSource = null;
        AlertsList.ItemsSource = null;
        HistoryList.ItemsSource = null;
        if (MaintOperationsList is not null)
            MaintOperationsList.ItemsSource = null;
        if (ComponentUpdatesList is not null)
            ComponentUpdatesList.ItemsSource = null;
        allTasks = [];
        allHistory = [];
        ActiveOperationCompleted = null;
    }
}
