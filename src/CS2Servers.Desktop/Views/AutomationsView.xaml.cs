using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Operations;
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

    private IReadOnlyList<AutomationTaskDefinition> allTasks = [];
    private IReadOnlyList<AutomationHistoryEntry> allHistory = [];
    private IReadOnlySet<string> runningIds = new HashSet<string>(StringComparer.Ordinal);
    private bool loadingPolicy;
    private bool disposed;
    private int refreshQueued;

    public AutomationsView(
        AutomationSchedulerService scheduler,
        AutoRecoveryCoordinator autoRecovery,
        InstanceLifecycleManager? lifecycle,
        Func<IReadOnlyList<(string Id, string Label)>> resolveInstances,
        Func<bool> isProfileModeActive,
        Action onAutomationsChanged)
    {
        InitializeComponent();
        this.scheduler = scheduler;
        this.autoRecovery = autoRecovery;
        this.lifecycle = lifecycle;
        this.resolveInstances = resolveInstances;
        this.isProfileModeActive = isProfileModeActive;
        this.onAutomationsChanged = onAutomationsChanged;

        scheduler.TasksChanged += OnSchedulerUpdated;
        scheduler.HistoryChanged += OnSchedulerUpdated;
        scheduler.RunningTasksChanged += OnSchedulerUpdated;
        autoRecovery.StateChanged += OnRecoveryStateChanged;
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
        SchedulerStatusText.Text = profileMode
            ? "Agendador central ativo apenas enquanto o gestor permanecer aberto (nenhum serviço Windows separado)."
            : "Modo de demonstração ativo: é possível visualizar, mas automatizações reais permanecem bloqueadas.";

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
            await scheduler.UpsertTaskAsync(dialog.Result);
            onAutomationsChanged();
            RefreshAllViews();
        }
    }

    private async void ToggleTaskClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AutomationTaskDefinition task }) return;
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
            var entry = await scheduler.RunTaskNowAsync(task.Id);
            if (!disposed)
            {
                SchedulerStatusText.Text = $"Execução manual '{task.Name}': {entry.Status} — {entry.Message}";
                onAutomationsChanged();
                RefreshAllViews();
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ArgumentException)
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
        await scheduler.DuplicateTaskAsync(task.Id);
        onAutomationsChanged();
        RefreshAllViews();
    }

    private async void DeleteTaskClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AutomationTaskDefinition task }) return;
        if (MessageBox.Show(OwnerWindow, $"Remover a tarefa '{task.Name}'?", "Remover automatização", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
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
        await scheduler.SetRecoveryPolicyAsync(new AutoRecoveryPolicy(
            id,
            RecoveryEnabledCheck.IsChecked == true,
            delay,
            max,
            win,
            RecoveryBackoffCheck.IsChecked == true,
            prev.IsCircuitBroken));

        SchedulerStatusText.Text = $"Política de recuperação automática guardada para {id}.";
        RefreshMonitoringTab();
    }

    private async void ResetCircuitBreakerClick(object sender, RoutedEventArgs e)
    {
        string? id = SelectedRecoveryInstanceId;
        if (string.IsNullOrEmpty(id)) return;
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
        TasksList.ItemsSource = null;
        RunningTasksList.ItemsSource = null;
        UpcomingTasksList.ItemsSource = null;
        RecoveryStatesList.ItemsSource = null;
        AlertsList.ItemsSource = null;
        HistoryList.ItemsSource = null;
        allTasks = [];
        allHistory = [];
        ActiveOperationCompleted = null;
    }
}
