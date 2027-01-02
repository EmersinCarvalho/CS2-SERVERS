using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Controls;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;

namespace CS2Servers.Desktop.Views;

public enum ExtensionsTabKind
{
    Installed = 0,
    Available = 1,
    Updates = 2,
    History = 3
}

public sealed record ExtensionUnifiedHistoryRow(
    DateTimeOffset TimestampUtc,
    string Kind,
    string Category,
    string Title,
    string Detail,
    Brush BadgeForeground,
    Brush BadgeBackground)
{
    public string TimestampText => TimestampUtc.LocalDateTime.ToString("g");
}

public partial class ExtensionsView : UserControl, IModuleView
{
    private static readonly SolidColorBrush BrushSuccess = Freeze(0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush BrushSuccessBg = Freeze(0x1F, 0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush BrushWarning = Freeze(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush BrushWarningBg = Freeze(0x1F, 0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush BrushError = Freeze(0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush BrushErrorBg = Freeze(0x1F, 0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush BrushInfo = Freeze(0x60, 0xA5, 0xFA);
    private static readonly SolidColorBrush BrushInfoBg = Freeze(0x1F, 0x60, 0xA5, 0xFA);
    private static readonly SolidColorBrush BrushMuted = Freeze(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush BrushMutedBg = Freeze(0x1A, 0x94, 0xA3, 0xB8);

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush Freeze(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly PanelViewModel panel;
    private readonly Func<Installation?> resolveInstallation;
    private readonly Func<string?>? resolveInstallationError;
    private readonly Action? onOpenCs2Base;
    private readonly RconService? rconService;
    private readonly Func<string, int, string, CancellationToken, Task<IReadOnlyList<string>>>? sendRconCommand;
    private readonly Func<bool> hasActiveInstances;
    private readonly Func<string, BackupComponents, Task>? createRecoveryPoint;
    private readonly Action onExtensionsChanged;

    private readonly ExtensionHistoryStore historyStore = new();
    private readonly FrameworkManagerService frameworkService;
    private readonly PluginManagerService pluginService;
    private readonly PluginAutoUpdateService? autoUpdateService;
    private readonly MaintenanceOrchestratorService? maintenanceOrchestrator;
    private readonly PluginConfigService configService = new();
    private string? activeViewInstanceId;
    private string? lastRconQueriedInstanceId;
    private bool suppressInstanceSwitcherEvent;
    private bool showingLayoutFeedback;
    private PluginLayoutDiagnosticReport? lastLayoutReport;

    private Dictionary<FrameworkKind, FrameworkReleaseInfo> latestReleases = new();
    private IReadOnlyList<FrameworkStatus> frameworkStatuses = [];
    private IReadOnlyList<InstalledPluginInfo> allPlugins = [];
    private IReadOnlyList<ExtensionComponentItem> allComponents = [];
    private IReadOnlyList<ExtensionHistoryEntry> allHistory = [];
    private IReadOnlyList<ExtensionUnifiedHistoryRow> allUnifiedHistory = [];
    private IReadOnlyList<string>? lastMetaVersionLines;
    private IReadOnlyList<string>? lastMetaListLines;
    private IReadOnlyList<string>? lastCssPluginsLines;

    private ExtensionsTabKind activeTab = ExtensionsTabKind.Installed;
    private string? selectedComponentId;
    private bool hasCheckedRemoteThisSession;
    private double lastAvailableWidth = 1080;
    private bool suppressSelectionEvents;
    private Action? pendingFeedbackAction;
    private Action? pendingEmptyStateAction;
    private ExtensionDetailsDialog? activeDetailsDialog;

    public static readonly DependencyProperty CardGridColumnsProperty = DependencyProperty.Register(
        nameof(CardGridColumns),
        typeof(int),
        typeof(ExtensionsView),
        new PropertyMetadata(3));

    public int CardGridColumns
    {
        get => (int)GetValue(CardGridColumnsProperty);
        set => SetValue(CardGridColumnsProperty, value);
    }

    public static int CalculateCardGridColumns(double availableWidth) =>
        availableWidth >= 980 ? 3 : availableWidth >= 620 ? 2 : 1;

    private readonly CancellationTokenSource lifetimeCts = new();
    private CancellationTokenSource? activeCts;
    private bool disposed;

    public ExtensionsView(
        PanelViewModel panel,
        Func<Installation?> resolveInstallation,
        RconService? rconService,
        Func<HttpClient?> resolveHttp,
        Func<bool> hasActiveInstances,
        Func<string, BackupComponents, Task>? createRecoveryPoint,
        Action onExtensionsChanged,
        PluginManagerService? sharedPluginService = null,
        FrameworkManagerService? sharedFrameworkService = null,
        PluginAutoUpdateService? autoUpdateService = null,
        MaintenanceOrchestratorService? maintenanceOrchestrator = null,
        Func<string, int, string, CancellationToken, Task<IReadOnlyList<string>>>? sendRconCommand = null,
        Func<string?>? resolveInstallationError = null,
        Action? onOpenCs2Base = null)
    {
        InitializeComponent();
        this.panel = panel;
        this.resolveInstallation = resolveInstallation;
        this.resolveInstallationError = resolveInstallationError;
        this.onOpenCs2Base = onOpenCs2Base;
        this.rconService = rconService;
        this.sendRconCommand = sendRconCommand;
        this.hasActiveInstances = hasActiveInstances;
        this.createRecoveryPoint = createRecoveryPoint;
        this.onExtensionsChanged = onExtensionsChanged;

        var http = resolveHttp() ?? FrameworkManagerService.CreateDefaultHttpClient();
        frameworkService = sharedFrameworkService ?? new FrameworkManagerService(http, historyStore);
        pluginService = sharedPluginService ?? new PluginManagerService(http, historyStore);
        this.autoUpdateService = autoUpdateService;
        this.maintenanceOrchestrator = maintenanceOrchestrator;
    }

    public bool HasActiveOperation => activeCts is not null;
    public string ActiveOperationDescription => "Gestão / transferência de frameworks, extensões e plugins";
    public event Action? ActiveOperationCompleted;
    public event Action<bool>? BusyStateChanged;

    public ExtensionsTabKind ActiveTab => activeTab;

    public static string FormatConditionalTabLabel(string baseLabel, int count) =>
        count > 0 ? $"{baseLabel} ({count})" : baseLabel;

    public static IReadOnlyList<ExtensionComponentItem> BuildUnifiedList(
        IReadOnlyList<FrameworkStatus> frameworks,
        IReadOnlyList<InstalledPluginInfo> plugins,
        string? associatedInstancesText = null,
        Func<FrameworkStatus, string?>? frameworkConfigSummary = null,
        Func<InstalledPluginInfo, string?>? pluginConfigSummary = null,
        bool groupPerInstanceByName = true)
    {
        var items = new List<ExtensionComponentItem>(frameworks.Count + plugins.Count);
        foreach (var fw in frameworks)
            items.Add(new ExtensionComponentItem(fw, associatedInstancesText, frameworkConfigSummary?.Invoke(fw)));

        if (groupPerInstanceByName)
        {
            var groupedPerInst = plugins
                .Where(p => p.Scope == PluginScopeKind.PerInstance)
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var group in groupedPerInst)
            {
                var entries = group.OrderBy(p => p.TargetInstanceId ?? string.Empty, StringComparer.OrdinalIgnoreCase).ToArray();
                items.Add(new ExtensionComponentItem(entries[0], associatedInstancesText, pluginConfigSummary?.Invoke(entries[0]), entries));
            }
            foreach (var plugin in plugins.Where(p => p.Scope != PluginScopeKind.PerInstance))
                items.Add(new ExtensionComponentItem(plugin, associatedInstancesText, pluginConfigSummary?.Invoke(plugin)));
        }
        else
        {
            foreach (var plugin in plugins)
                items.Add(new ExtensionComponentItem(plugin, associatedInstancesText, pluginConfigSummary?.Invoke(plugin)));
        }

        return items
            .OrderBy(i => i.SortGroup)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public void TriggerAddPlugin() => OpenSmartImportInternal();
    public void TriggerCheckAllUpdates() => CheckAllUpdatesInternal();
    public void FocusSearchBox()
    {
        ComponentSearchBox.Focus();
        ComponentSearchBox.SelectAll();
    }

    public void SaveUiState(ModuleUiStateCache cache)
    {
        cache.Save(NavSection.Extensions, new ModuleUiState(
            SelectedTabIndex: (int)activeTab,
            SearchQuery: ComponentSearchBox.Text,
            FilterIndex: StateFilterBox.SelectedIndex,
            SelectedInstanceId: (ExtInstanceSwitcher.SelectedItem as ServerViewItem)?.InstanceId ?? activeViewInstanceId,
            SecondarySearchQuery: selectedComponentId ?? string.Empty));
    }

    public void RestoreUiState(ModuleUiStateCache cache)
    {
        var st = cache.TryGet(NavSection.Extensions);
        if (st is null) return;

        activeTab = Enum.IsDefined(typeof(ExtensionsTabKind), st.SelectedTabIndex)
            ? (ExtensionsTabKind)st.SelectedTabIndex
            : ExtensionsTabKind.Installed;
        SetTabRadioChecked(activeTab);

        ComponentSearchBox.Text = st.SearchQuery;
        if (st.FilterIndex >= 0 && st.FilterIndex < StateFilterBox.Items.Count)
            StateFilterBox.SelectedIndex = st.FilterIndex;
        if (!string.IsNullOrEmpty(st.SecondarySearchQuery))
            selectedComponentId = st.SecondarySearchQuery;

        if (!string.IsNullOrEmpty(st.SelectedInstanceId))
        {
            activeViewInstanceId = st.SelectedInstanceId;
            SyncInstanceSwitcher();
        }
    }

    public void OnNavigatedTo()
    {
        if (disposed) return;
        SyncInstanceSwitcher();
        _ = RefreshAllAsync();
    }

    public void OnNavigatedFrom()
    {
        // Mantém operações de extensão ativas em segundo plano ao navegar entre páginas.
    }

    public void ApplyResponsiveLayout(double centralWidth, double centralHeight)
    {
        lastAvailableWidth = centralWidth;
        CardGridColumns = CalculateCardGridColumns(centralWidth);
    }

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0)
        {
            lastAvailableWidth = e.NewSize.Width;
            CardGridColumns = CalculateCardGridColumns(e.NewSize.Width);
        }
    }

    public void CancelActiveOperation() => activeCts?.Cancel();

    private sealed record ServerViewItem(string? InstanceId, string Label, InstanceViewModel? Instance)
    {
        public override string ToString() => Label;
    }

    public void OnInstancesOrWorkerStateChanged()
    {
        if (disposed || lifetimeCts.IsCancellationRequested) return;
        SyncInstanceSwitcher();
        _ = RefreshAllAsync();
    }

    private void SyncInstanceSwitcher()
    {
        suppressInstanceSwitcherEvent = true;
        try
        {
            var all = panel.AllInstances.ToArray();
            var nameCounts = all
                .GroupBy(i => i.Data.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

            var items = new List<ServerViewItem> { new(null, "Todas as instâncias", null) };
            foreach (var inst in all)
            {
                bool duplicated = nameCounts.TryGetValue(inst.Data.Name, out int c) && c > 1;
                string label = duplicated
                    ? $"{inst.Data.Name} (:{inst.Data.Port} · {inst.Data.Id})"
                    : $"{inst.Data.Name} (:{inst.Data.Port})";
                items.Add(new ServerViewItem(inst.Data.Id, label, inst));
            }

            ExtInstanceSwitcher.ItemsSource = items;
            var match = !string.IsNullOrEmpty(activeViewInstanceId)
                ? items.FirstOrDefault(x => string.Equals(x.InstanceId, activeViewInstanceId, StringComparison.OrdinalIgnoreCase))
                : null;
            ExtInstanceSwitcher.SelectedItem = match ?? items[0];
        }
        finally
        {
            suppressInstanceSwitcherEvent = false;
        }
    }

    private void OnInstanceViewChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressInstanceSwitcherEvent) return;
        string? nextId = (ExtInstanceSwitcher.SelectedItem as ServerViewItem)?.InstanceId;
        if (!string.Equals(nextId, activeViewInstanceId, StringComparison.OrdinalIgnoreCase))
        {
            activeViewInstanceId = nextId;
            if (!string.IsNullOrEmpty(nextId) && !string.Equals(nextId, lastRconQueriedInstanceId, StringComparison.OrdinalIgnoreCase))
            {
                lastRconQueriedInstanceId = null;
                lastMetaVersionLines = null;
                lastMetaListLines = null;
                lastCssPluginsLines = null;
            }
        }
        if (IsLoaded)
            ApplyActiveTabAndFilters();
    }

    public void SelectServerViewForTesting(string? instanceId)
    {
        activeViewInstanceId = instanceId;
        if (!string.IsNullOrEmpty(instanceId) && !string.Equals(instanceId, lastRconQueriedInstanceId, StringComparison.OrdinalIgnoreCase))
        {
            lastRconQueriedInstanceId = null;
            lastMetaVersionLines = null;
            lastMetaListLines = null;
            lastCssPluginsLines = null;
        }
        ApplyActiveTabAndFilters();
    }

    public void SyncInstanceSwitcherForTesting() => SyncInstanceSwitcher();

    public PluginLayoutDiagnosticReport? LastLayoutReport => lastLayoutReport;

    private InstanceViewModel? TargetRconInstance =>
        (ExtInstanceSwitcher.SelectedItem as ServerViewItem)?.Instance
        ?? panel.Selected
        ?? panel.AllInstances.FirstOrDefault();

    private IReadOnlyList<ScopeInstanceOption> BuildScopeInstanceOptions(InstalledPluginInfo? existingPlugin = null)
    {
        var assignedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (existingPlugin is { Scope: PluginScopeKind.PerInstance })
        {
            foreach (var p in allPlugins.Where(x => x.Scope == PluginScopeKind.PerInstance &&
                                                    string.Equals(x.Name, existingPlugin.Name, StringComparison.OrdinalIgnoreCase) &&
                                                    !string.IsNullOrWhiteSpace(x.TargetInstanceId)))
            {
                assignedSet.Add(p.TargetInstanceId!);
            }
        }

        return panel.VisibleInstances
            .Where(v => v.IsProfileMode)
            .Select(v => new ScopeInstanceOption(
                v.Data.Id,
                v.Data.Name,
                IsInstanceActive(v),
                assignedSet.Contains(v.Data.Id)))
            .ToArray();
    }

    private static bool IsInstanceActive(InstanceViewModel v) =>
        v.LifecycleState is InstanceLifecycleState.StartRequested
            or InstanceLifecycleState.ProcessCreated
            or InstanceLifecycleState.Ready
            or InstanceLifecycleState.Stopping;

    private IReadOnlyList<string> GetAllProfileInstanceIds() =>
        panel.VisibleInstances.Where(v => v.IsProfileMode).Select(v => v.Data.Id).ToArray();

    private IReadOnlyList<string> GetActiveProfileInstanceIds() =>
        panel.VisibleInstances.Where(v => v.IsProfileMode && IsInstanceActive(v)).Select(v => v.Data.Id).ToArray();

    private Window? OwnerWindow => Window.GetWindow(this);

    private string BuildAssociatedInstancesText()
    {
        var profileInstances = panel.VisibleInstances.Where(v => v.IsProfileMode).ToArray();
        if (profileInstances.Length == 0)
            return panel.IsDemo ? "Modo demonstração (sem instâncias reais)" : "Nenhuma instância configurada neste perfil";

        return string.Join(", ", profileInstances.Select(i => $"{i.Data.Name} ({i.CardStatusLabel})"));
    }

    private string? BuildPluginConfigSummary(Installation? installation, InstalledPluginInfo plugin)
    {
        if (installation is null) return null;
        try
        {
            int count = configService.DiscoverConfigs(installation, plugin.Name).Count;
            return count == 0
                ? "Nenhum ficheiro CFG/JSON encontrado para este plugin"
                : $"{count} ficheiro(s) de configuração encontrado(s)";
        }
        catch
        {
            return "Abrir editor para consultar configurações";
        }
    }

    private string? BuildFrameworkConfigSummary(Installation? installation, FrameworkStatus fw)
    {
        if (fw.Kind == FrameworkKind.MetamodSource)
        {
            if (!fw.IsInstalled) return "Será registado em gameinfo.gi ao instalar.";
            return fw.GameInfoConfigured ? "gameinfo.gi configurado corretamente." : "gameinfo.gi sem registo do Metamod.";
        }
        if (fw.Kind == FrameworkKind.CounterStrikeSharp)
            return fw.IsInstalled ? "Runtime em addons/counterstrikesharp." : "Configuração criada ao instalar.";
        if (fw.Kind == FrameworkKind.Cs2Fixes && installation is not null && fw.IsInstalled)
        {
            try
            {
                int count = configService.DiscoverConfigs(installation, "cs2fixes").Count;
                return count == 0 ? "Pasta addons/cs2fixes/cfg." : $"{count} ficheiro(s) de configuração encontrado(s).";
            }
            catch { }
        }
        return null;
    }

    public async Task RefreshAllAsync()
    {
        if (disposed || lifetimeCts.IsCancellationRequested) return;
        try
        {
            var installation = resolveInstallation();
            var serverStates = (lastMetaVersionLines is null && lastMetaListLines is null && lastCssPluginsLines is null)
                ? null
                : PluginManagerService.ParseServerLoadStates(lastMetaVersionLines, lastMetaListLines, lastCssPluginsLines);

            frameworkStatuses = await frameworkService.InspectAsync(installation, available: null, serverStates, lifetimeCts.Token);
            if (disposed || lifetimeCts.IsCancellationRequested) return;

            var scanned = await pluginService.ScanPluginsAsync(
                installation,
                frameworkStatuses,
                lastMetaListLines,
                lastCssPluginsLines,
                lifetimeCts.Token,
                rconInstanceId: lastRconQueriedInstanceId);

            if (autoUpdateService is not null)
            {
                await autoUpdateService.ReloadSnapshotFromDiskAsync(lifetimeCts.Token);
                if (disposed || lifetimeCts.IsCancellationRequested) return;
                allPlugins = autoUpdateService.AnnotatePlugins(scanned);
            }
            else
            {
                allPlugins = scanned;
            }
            if (disposed || lifetimeCts.IsCancellationRequested) return;

            lastLayoutReport = InstancePluginRuntimeMaterializer.InspectHealth(installation, GetAllProfileInstanceIds());

            string instancesText = BuildAssociatedInstancesText();
            allComponents = BuildUnifiedList(
                frameworkStatuses,
                allPlugins,
                instancesText,
                fw => BuildFrameworkConfigSummary(installation, fw),
                p => BuildPluginConfigSummary(installation, p),
                groupPerInstanceByName: true);

            hasCheckedRemoteThisSession = frameworkStatuses.Any(f => f.CheckOutcome != ExtensionCheckOutcome.NotChecked)
                || allPlugins.Any(p => p.CheckOutcome != ExtensionCheckOutcome.NotChecked || p.LastCheckedUtc.HasValue);

            allHistory = installation is not null
                ? await historyStore.LoadAsync(installation.Root, lifetimeCts.Token)
                : [];
            allUnifiedHistory = BuildUnifiedHistoryRows(allHistory, autoUpdateService?.GetSnapshot());

            if (!HasActiveOperation)
                ApplyDiagnosticOrAlertBanner(installation, lastLayoutReport);

            UpdateFrameworkStrip();
            ApplyActiveTabAndFilters();
            RefreshOpenDetailsDialog();
        }
        catch (OperationCanceledException) when (lifetimeCts.IsCancellationRequested)
        {
            // View disposed during refresh.
        }
        catch (Exception ex)
        {
            if (!disposed)
            {
                showingLayoutFeedback = false;
                ShowFeedbackBanner($"Falha ao ler plugins e extensões: {ex.Message}", isError: true);
            }
        }
    }

    private void ApplyDiagnosticOrAlertBanner(Installation? installation, PluginLayoutDiagnosticReport report)
    {
        if (autoUpdateService?.GetSnapshot().Settings.PriorityAlert is { Length: > 0 } alert)
        {
            showingLayoutFeedback = false;
            ShowFeedbackBanner($"Alerta: {alert}", isError: true, actionLabel: "Abrir fila", action: () => OpenUpdateQueueInternal());
            return;
        }

        if (installation is null)
        {
            string? explicitErr = resolveInstallationError?.Invoke();
            if (!string.IsNullOrWhiteSpace(explicitErr) || onOpenCs2Base is not null)
            {
                string msg = !string.IsNullOrWhiteSpace(explicitErr)
                    ? $"Caminho da base CS2 inválido: {explicitErr}"
                    : "Configure primeiro a instalação V2 em 'Base CS2' para reconhecer frameworks e plugins.";
                showingLayoutFeedback = true;
                ShowFeedbackBanner(
                    msg,
                    isError: !string.IsNullOrWhiteSpace(explicitErr),
                    actionLabel: onOpenCs2Base is not null ? "Abrir Base CS2" : null,
                    action: onOpenCs2Base);
            }
            return;
        }

        var relevantIssues = report.Issues
            .Where(i => i.Kind != PluginLayoutIssueKind.MissingFrameworks)
            .ToArray();

        if (relevantIssues.Length > 0)
        {
            showingLayoutFeedback = true;
            string msg = relevantIssues.Length == 1
                ? relevantIssues[0].Message
                : $"{relevantIssues.Length} problema(s) na estrutura de plugins/junções: {relevantIssues[0].Message}";

            bool canRepair = relevantIssues.Any(i => i.CanAutoRepair);
            bool pathProblem = relevantIssues.Any(i => i.Kind is PluginLayoutIssueKind.InvalidInstallation or PluginLayoutIssueKind.MissingCs2Base);
            bool redirectionGuardBlocked = relevantIssues.Any(i => i.Kind == PluginLayoutIssueKind.RedirectionGuardBlocked);

            if (redirectionGuardBlocked)
                ShowFeedbackBanner(relevantIssues.First(i => i.Kind == PluginLayoutIssueKind.RedirectionGuardBlocked).Message, isError: true);
            else if (canRepair)
                ShowFeedbackBanner(msg, isError: false, actionLabel: "Reparar junções", action: () => _ = RepairRuntimeJunctionsInternalAsync());
            else if (pathProblem && onOpenCs2Base is not null)
                ShowFeedbackBanner(msg, isError: true, actionLabel: "Abrir Base CS2", action: onOpenCs2Base);
            else
                ShowFeedbackBanner(msg, isError: true);
            return;
        }

        if (showingLayoutFeedback)
        {
            showingLayoutFeedback = false;
            FeedbackBanner.Visibility = Visibility.Collapsed;
            pendingFeedbackAction = null;
        }
    }

    private async Task RepairRuntimeJunctionsInternalAsync()
    {
        var installation = resolveInstallation();
        if (installation is null)
        {
            ShowFeedbackBanner("Configure primeiro a instalação V2 em 'Base CS2'.", isError: true, actionLabel: onOpenCs2Base is not null ? "Abrir Base CS2" : null, action: onOpenCs2Base);
            return;
        }

        PluginLayoutRepairResult? repairResult = null;
        await RunBusyAsync("A reparar junções NTFS de plugins…", async token =>
        {
            var knownIds = GetAllProfileInstanceIds();
            var activeSet = GetActiveProfileInstanceIds().ToHashSet(StringComparer.OrdinalIgnoreCase);
            repairResult = await Task.Run(() => InstancePluginRuntimeMaterializer.RepairRuntimeJunctions(installation, knownIds, activeSet), token);
            await historyStore.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                DateTimeOffset.UtcNow,
                "Reparação de junções",
                "Runtime de plugins",
                repairResult.Warnings.Count > 0 ? "Concluída com avisos" : "Concluída",
                repairResult.Summary + (repairResult.Warnings.Count > 0 ? " " + string.Join(" | ", repairResult.Warnings) : string.Empty)), token);
        });

        if (!disposed && repairResult is not null)
        {
            showingLayoutFeedback = false;
            string detail = repairResult.Warnings.Count > 0
                ? $"{repairResult.Summary} {string.Join(" | ", repairResult.Warnings)}"
                : repairResult.Summary;
            ShowFeedbackBanner(detail, isError: false);
        }
    }

    public void LoadSnapshotForPresentation(
        IReadOnlyList<FrameworkStatus> frameworks,
        IReadOnlyList<InstalledPluginInfo> plugins,
        IReadOnlyList<ExtensionHistoryEntry>? history = null,
        string? associatedInstancesText = null)
    {
        frameworkStatuses = frameworks;
        allPlugins = plugins;
        allComponents = BuildUnifiedList(frameworks, plugins, associatedInstancesText, groupPerInstanceByName: true);
        allHistory = history ?? [];
        allUnifiedHistory = BuildUnifiedHistoryRows(allHistory, autoUpdateService?.GetSnapshot());
        UpdateFrameworkStrip();
        UpdateTabHeaders();
        ApplyActiveTabAndFilters();
        RefreshOpenDetailsDialog();
    }

    private static IReadOnlyList<ExtensionUnifiedHistoryRow> BuildUnifiedHistoryRows(
        IReadOnlyList<ExtensionHistoryEntry> opHistory,
        PluginUpdateStoreDocument? autoDoc)
    {
        var rows = new List<ExtensionUnifiedHistoryRow>(opHistory.Count);

        foreach (var h in opHistory)
        {
            bool isErr = h.Status.Contains("Falh", StringComparison.OrdinalIgnoreCase) || h.Status.Contains("Err", StringComparison.OrdinalIgnoreCase);
            string scopeTag = !string.IsNullOrWhiteSpace(h.ScopeLabel) ? $" [{h.ScopeLabel}]" : "";
            rows.Add(new ExtensionUnifiedHistoryRow(
                h.TimestampUtc,
                "Operação",
                h.Operation,
                $"{h.Target}{scopeTag} — {h.Status}",
                h.Message,
                isErr ? BrushError : BrushInfo,
                isErr ? BrushErrorBg : BrushInfoBg));
        }

        if (autoDoc is not null)
        {
            foreach (var h in autoDoc.History)
            {
                bool failed = h.RollbackTriggered || !string.IsNullOrWhiteSpace(h.FailureReason);
                string scopeTag = !string.IsNullOrWhiteSpace(h.ScopeLabel) ? $" [{h.ScopeLabel}]" : "";
                string detail = $"v{h.PreviousVersion} → v{h.TargetVersion} ({h.Origin}, {h.Duration.TotalSeconds:0.0}s) · {h.Result}"
                    + (h.RollbackTriggered ? $" · Rollback: {h.RollbackResult}" : "")
                    + (!string.IsNullOrWhiteSpace(h.FailureReason) ? $" · {h.FailureReason}" : "");
                rows.Add(new ExtensionUnifiedHistoryRow(
                    h.TimestampUtc,
                    "Atualização",
                    "Atualização",
                    $"{h.PluginName}{scopeTag}",
                    detail,
                    failed ? BrushWarning : BrushSuccess,
                    failed ? BrushWarningBg : BrushSuccessBg));
            }

            foreach (var q in autoDoc.Quarantine)
            {
                string tag = q.ManuallyReauthorized ? "Reautorizada" : "Em quarentena";
                string scopeTag = !string.IsNullOrWhiteSpace(q.ScopeLabel) ? $" [{q.ScopeLabel}]" : "";
                rows.Add(new ExtensionUnifiedHistoryRow(
                    q.QuarantinedAtUtc,
                    "Quarentena",
                    "Quarentena",
                    $"{q.PluginName}{scopeTag} v{q.Version} ({tag})",
                    $"{q.Reason} · Rollback: {q.RollbackResult}",
                    q.ManuallyReauthorized ? BrushMuted : BrushError,
                    q.ManuallyReauthorized ? BrushMutedBg : BrushErrorBg));
            }
        }

        return rows.OrderByDescending(r => r.TimestampUtc).ToArray();
    }

    private void UpdateFrameworkStrip()
    {
        var mm = allComponents.FirstOrDefault(c => c.Framework?.Kind == FrameworkKind.MetamodSource);
        var css = allComponents.FirstOrDefault(c => c.Framework?.Kind == FrameworkKind.CounterStrikeSharp);

        ApplyStripItem(mm, StripMetamodDot, StripMetamodState, FrameworkStripMetamodBtn);
        ApplyStripItem(css, StripCssDot, StripCssState, FrameworkStripCssBtn);
    }

    private static void ApplyStripItem(
        ExtensionComponentItem? item,
        System.Windows.Shapes.Ellipse dot,
        TextBlock stateText,
        Button chipButton)
    {
        if (item is null)
        {
            dot.Fill = BrushMuted;
            stateText.Text = "Não instalado";
            stateText.Foreground = BrushMuted;
            chipButton.ToolTip = null;
            return;
        }

        dot.Fill = item.InstallStateBrush;
        stateText.Text = item.InstallStateLabel;
        stateText.Foreground = item.InstallStateBrush;
        chipButton.ToolTip = $"{item.Name} · {item.InstallStateLabel}\nRCON: {item.ServerLoadLabel}\n{item.ConfigSummaryText}\nClique para abrir o cartão e detalhes.";
    }

    private IReadOnlyList<ExtensionComponentItem> GetEffectiveSourceComponents(Installation? installation)
    {
        if (string.IsNullOrEmpty(activeViewInstanceId))
            return allComponents;

        return BuildUnifiedList(
            frameworkStatuses,
            allPlugins.Where(p => p.AppliesToInstance(activeViewInstanceId)).ToArray(),
            BuildAssociatedInstancesText(),
            fw => BuildFrameworkConfigSummary(installation, fw),
            p => BuildPluginConfigSummary(installation, p),
            groupPerInstanceByName: false);
    }

    private void UpdateTabHeaders(IReadOnlyList<ExtensionComponentItem>? effectiveComponents = null)
    {
        var source = effectiveComponents ?? GetEffectiveSourceComponents(resolveInstallation());
        int installedCount = source.Count(c => c.BelongsToInstalledTab);
        int availableCount = source.Count(c => c.BelongsToAvailableTab);
        int updatesCount = source.Count(c => c.BelongsToUpdatesTab);
        int historyCount = allUnifiedHistory.Count;

        TabInstalledBtn.Content = FormatConditionalTabLabel("Instalados", installedCount);
        TabAvailableBtn.Content = FormatConditionalTabLabel("Disponíveis", availableCount);
        TabUpdatesBtn.Content = FormatConditionalTabLabel("Atualizações", updatesCount);
        TabHistoryBtn.Content = FormatConditionalTabLabel("Histórico", historyCount);
    }

    private void SetTabRadioChecked(ExtensionsTabKind tab)
    {
        switch (tab)
        {
            case ExtensionsTabKind.Available: TabAvailableBtn.IsChecked = true; break;
            case ExtensionsTabKind.Updates: TabUpdatesBtn.IsChecked = true; break;
            case ExtensionsTabKind.History: TabHistoryBtn.IsChecked = true; break;
            default: TabInstalledBtn.IsChecked = true; break;
        }
    }

    private void OnTabChecked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        activeTab = sender == TabAvailableBtn ? ExtensionsTabKind.Available
            : sender == TabUpdatesBtn ? ExtensionsTabKind.Updates
            : sender == TabHistoryBtn ? ExtensionsTabKind.History
            : ExtensionsTabKind.Installed;
        ApplyActiveTabAndFilters();
    }

    private void ApplyActiveTabAndFilters()
    {
        if (ComponentSearchBox is null || ComponentsList is null || HistoryList is null)
            return;

        bool isHistory = activeTab == ExtensionsTabKind.History;
        CategoryFilterBox.Visibility = isHistory ? Visibility.Collapsed : Visibility.Visible;
        ScopeFilterBox.Visibility = isHistory ? Visibility.Collapsed : Visibility.Visible;
        StateFilterBox.Visibility = isHistory ? Visibility.Collapsed : Visibility.Visible;
        HistoryFilterBox.Visibility = isHistory ? Visibility.Visible : Visibility.Collapsed;
        OpenQueueBtn.Visibility = isHistory ? Visibility.Visible : Visibility.Collapsed;

        int eligibleBatchCount = autoUpdateService?.GetSnapshot().Queue
            .Count(q => !q.State.IsTerminal() && q.State != PluginUpdateQueueState.Quarantined && q.Policy != PluginUpdatePolicy.Pinned) ?? 0;
        BatchUpdateBtn.Visibility = !isHistory && (activeTab == ExtensionsTabKind.Updates || eligibleBatchCount > 0) && autoUpdateService is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
        BatchUpdateBtn.IsEnabled = !HasActiveOperation && eligibleBatchCount > 0;

        string query = ComponentSearchBox.Text.Trim();
        bool hasAnyFilter = query.Length > 0
            || (!isHistory && (CategoryFilterBox.SelectedIndex > 0 || ScopeFilterBox.SelectedIndex > 0 || StateFilterBox.SelectedIndex > 0 || !string.IsNullOrEmpty(activeViewInstanceId)))
            || (isHistory && HistoryFilterBox.SelectedIndex > 0);
        ClearFiltersBtn.Visibility = hasAnyFilter ? Visibility.Visible : Visibility.Collapsed;

        var sourceComponents = GetEffectiveSourceComponents(resolveInstallation());
        UpdateTabHeaders(sourceComponents);

        if (isHistory)
        {
            ComponentsList.Visibility = Visibility.Collapsed;
            HistoryList.Visibility = Visibility.Visible;

            int hf = HistoryFilterBox.SelectedIndex;
            var filteredHistory = allUnifiedHistory.Where(h =>
            {
                bool matchKind = hf switch
                {
                    1 => h.Kind == "Operação",
                    2 => h.Kind == "Atualização",
                    3 => h.Kind == "Quarentena",
                    _ => true
                };
                bool matchQuery = query.Length == 0
                    || h.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || h.Detail.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || h.Category.Contains(query, StringComparison.OrdinalIgnoreCase);
                return matchKind && matchQuery;
            }).ToArray();

            HistoryList.ItemsSource = filteredHistory;
            ComponentCountText.Text = filteredHistory.Length > 0 ? $"{filteredHistory.Length} registo(s)" : string.Empty;

            if (filteredHistory.Length == 0)
            {
                HistoryList.Visibility = Visibility.Collapsed;
                ShowEmptyState(
                    hasAnyFilter ? "Nenhum registo encontrado" : "Sem histórico registado",
                    hasAnyFilter
                        ? "Ajuste a pesquisa ou limpe os filtros para ver todo o histórico."
                        : "As operações de instalação, atualização e manutenção aparecerão aqui.",
                    hasAnyFilter ? "Limpar filtros" : "Abrir fila e histórico…",
                    hasAnyFilter ? ClearFiltersInternal : OpenUpdateQueueInternal);
            }
            else
            {
                EmptyStatePanel.Visibility = Visibility.Collapsed;
            }
            return;
        }

        HistoryList.Visibility = Visibility.Collapsed;

        IEnumerable<ExtensionComponentItem> baseSet = activeTab switch
        {
            ExtensionsTabKind.Available => sourceComponents.Where(c => c.BelongsToAvailableTab),
            ExtensionsTabKind.Updates => sourceComponents.Where(c => c.BelongsToUpdatesTab),
            _ => sourceComponents.Where(c => c.BelongsToInstalledTab)
        };

        int catIdx = CategoryFilterBox.SelectedIndex;
        int scopeIdx = ScopeFilterBox.SelectedIndex;
        int stateIdx = StateFilterBox.SelectedIndex;
        var filtered = baseSet.Where(item =>
        {
            bool matchCat = catIdx switch
            {
                1 => item.Category == ExtensionComponentCategory.Framework,
                2 => item.Category == ExtensionComponentCategory.Extension,
                3 => item.Category == ExtensionComponentCategory.Plugin,
                _ => true
            };
            bool matchScope = scopeIdx switch
            {
                1 => item.IsPlugin && item.PluginScope == PluginScopeKind.Global,
                2 => item.IsPlugin && item.PluginScope == PluginScopeKind.PerInstance,
                3 => item.IsPlugin && item.PluginScope == PluginScopeKind.LegacyShared,
                _ => true
            };
            bool matchState = stateIdx switch
            {
                1 => item.HasUpdateAvailable,
                2 => item.VersionState == ExtensionVersionState.UpToDate,
                3 => item.VersionState == ExtensionVersionState.Unverified,
                4 => item.VersionState == ExtensionVersionState.Disabled,
                5 => item.ServerLoadState == PluginServerLoadState.ConfirmedLoaded,
                6 => item.HasFailure || item.IsQuarantined,
                _ => true
            };
            return matchCat && matchScope && matchState && item.MatchesQuery(query);
        }).ToArray();

        suppressSelectionEvents = true;
        try
        {
            ComponentsList.ItemsSource = filtered;
            var kept = !string.IsNullOrEmpty(selectedComponentId)
                ? filtered.FirstOrDefault(i => i.Id == selectedComponentId)
                : null;
            ComponentsList.SelectedItem = kept;
            if (kept is null && !string.IsNullOrEmpty(selectedComponentId) && !allComponents.Any(i => i.Id == selectedComponentId))
                selectedComponentId = null;
        }
        finally
        {
            suppressSelectionEvents = false;
        }

        ComponentCountText.Text = filtered.Length > 0 ? $"{filtered.Length} componente(s)" : string.Empty;

        if (filtered.Length == 0)
        {
            ComponentsList.Visibility = Visibility.Collapsed;
            ConfigureEmptyStateForCurrentTab(hasAnyFilter);
        }
        else
        {
            ComponentsList.Visibility = Visibility.Visible;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void ConfigureEmptyStateForCurrentTab(bool hasAnyFilter)
    {
        if (hasAnyFilter)
        {
            ShowEmptyState(
                "Nenhum componente corresponde aos filtros",
                "Altere a pesquisa ou limpe os filtros para ver os componentes deste separador.",
                "Limpar filtros",
                ClearFiltersInternal);
            return;
        }

        switch (activeTab)
        {
            case ExtensionsTabKind.Installed:
                ShowEmptyState(
                    "Nenhum componente instalado",
                    "Instale Metamod:Source e CounterStrikeSharp a partir do separador Disponíveis ou importe um plugin.",
                    "Adicionar plugin",
                    OpenSmartImportInternal);
                break;
            case ExtensionsTabKind.Available:
                ShowEmptyState(
                    "Todos os componentes oficiais estão instalados",
                    "Pode adicionar plugins adicionais via URL do GitHub ou ficheiro ZIP local.",
                    "Adicionar plugin",
                    OpenSmartImportInternal);
                break;
            case ExtensionsTabKind.Updates:
                if (!hasCheckedRemoteThisSession)
                {
                    ShowEmptyState(
                        "Verificação ainda não executada",
                        "Clique em 'Verificar atualizações' para consultar versões oficiais de frameworks, extensões e plugins.",
                        "Verificar atualizações",
                        CheckAllUpdatesInternal);
                }
                else
                {
                    ShowEmptyState(
                        "Nenhuma atualização pendente",
                        "Não foram encontradas novas versões disponíveis nem itens em quarentena.",
                        "Verificar novamente",
                        CheckAllUpdatesInternal);
                }
                break;
        }
    }

    private void ShowEmptyState(string title, string detail, string actionLabel, Action action)
    {
        EmptyStateTitle.Text = title;
        EmptyStateDetail.Text = detail;
        EmptyStateActionBtn.Content = actionLabel;
        pendingEmptyStateAction = action;
        EmptyStatePanel.Visibility = Visibility.Visible;
    }

    private void OnEmptyStateActionClick(object sender, RoutedEventArgs e) => pendingEmptyStateAction?.Invoke();

    private void OnFilterChanged(object sender, EventArgs e)
    {
        if (IsLoaded) ApplyActiveTabAndFilters();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(ComponentSearchBox.Text))
        {
            ComponentSearchBox.Clear();
            e.Handled = true;
        }
        else if (e.Key == Key.Down && ComponentsList.Visibility == Visibility.Visible && ComponentsList.Items.Count > 0)
        {
            if (ComponentsList.SelectedIndex < 0) ComponentsList.SelectedIndex = 0;
            ComponentsList.UpdateLayout();
            (ComponentsList.ItemContainerGenerator.ContainerFromIndex(ComponentsList.SelectedIndex) as ListBoxItem)?.Focus();
            e.Handled = true;
        }
    }

    private void ClearFiltersClick(object sender, RoutedEventArgs e) => ClearFiltersInternal();

    private void ClearFiltersInternal()
    {
        ComponentSearchBox.Clear();
        CategoryFilterBox.SelectedIndex = 0;
        ScopeFilterBox.SelectedIndex = 0;
        StateFilterBox.SelectedIndex = 0;
        HistoryFilterBox.SelectedIndex = 0;
        activeViewInstanceId = null;
        SyncInstanceSwitcher();
        ApplyActiveTabAndFilters();
    }

    private void OnFrameworkStripMetamodClick(object sender, RoutedEventArgs e) =>
        SelectFrameworkByKind(FrameworkKind.MetamodSource);

    private void OnFrameworkStripCssClick(object sender, RoutedEventArgs e) =>
        SelectFrameworkByKind(FrameworkKind.CounterStrikeSharp);

    public void SelectFrameworkByKind(FrameworkKind kind, bool openDialog = true)
    {
        var item = allComponents.FirstOrDefault(c => c.Framework?.Kind == kind);
        if (item is null) return;

        var targetTab = item.IsInstalled ? ExtensionsTabKind.Installed : ExtensionsTabKind.Available;
        if (activeTab != targetTab)
        {
            activeTab = targetTab;
            SetTabRadioChecked(targetTab);
        }

        if (CategoryFilterBox.SelectedIndex is 2 or 3)
            CategoryFilterBox.SelectedIndex = 0;
        if (StateFilterBox.SelectedIndex != 0)
            StateFilterBox.SelectedIndex = 0;
        if (!string.IsNullOrWhiteSpace(ComponentSearchBox.Text) && !item.MatchesQuery(ComponentSearchBox.Text))
            ComponentSearchBox.Clear();

        selectedComponentId = item.Id;
        ApplyActiveTabAndFilters();
        ComponentsList.SelectedItem = item;
        ComponentsList.ScrollIntoView(item);
        if (openDialog)
            OpenDetailsForItem(item);
    }

    private void OnComponentSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressSelectionEvents) return;
        if (ComponentsList.SelectedItem is ExtensionComponentItem item)
            selectedComponentId = item.Id;
    }

    private void OnComponentListMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep)
        {
            if (FindAncestor<Button>(dep) is not null)
                return;
            if (FindAncestor<ListBoxItem>(dep) is not { DataContext: ExtensionComponentItem clickedItem })
                return;

            selectedComponentId = clickedItem.Id;
            ComponentsList.SelectedItem = clickedItem;
            OpenDetailsForItem(clickedItem);
        }
    }

    private void OnComponentListKeyDown(object sender, KeyEventArgs e)
    {
        if ((e.Key == Key.Enter || e.Key == Key.Space) && ComponentsList.SelectedItem is ExtensionComponentItem item)
        {
            OpenDetailsForItem(item);
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        var node = current;
        while (node is not null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private IReadOnlyList<PluginConfigFileInfo> DiscoverConfigsForItem(ExtensionComponentItem item, InstalledPluginInfo? focusedPlugin = null)
    {
        var installation = resolveInstallation();
        if (installation is null) return [];
        try
        {
            var plugin = focusedPlugin ?? item.Plugin;
            if (plugin is not null)
            {
                return configService.DiscoverConfigs(
                    installation,
                    plugin.Name,
                    plugin.Scope,
                    plugin.Scope == PluginScopeKind.PerInstance ? plugin.TargetInstanceId : null);
            }
            if (item.Framework?.Kind == FrameworkKind.Cs2Fixes && item.IsInstalled)
                return configService.DiscoverConfigs(installation, "cs2fixes");
            if (item.Framework?.Kind == FrameworkKind.MetamodSource && item.IsInstalled)
                return configService.DiscoverConfigs(installation, "metamod");
            return [];
        }
        catch
        {
            return [];
        }
    }

    private void OpenDetailsForItem(ExtensionComponentItem item)
    {
        selectedComponentId = item.Id;
        var scopeOpts = item.IsPlugin ? BuildScopeInstanceOptions(item.Plugin) : [];
        var configs = DiscoverConfigsForItem(item, item.Plugin);
        var dlg = new ExtensionDetailsDialog(OwnerWindow, item, focusDependencies: false, scopeOpts, frameworkStatuses, configs);
        WireDetailPanel(dlg.DetailPanel);
        activeDetailsDialog = dlg;
        try
        {
            dlg.ShowDialog();
        }
        finally
        {
            activeDetailsDialog = null;
        }
    }

    private void RefreshOpenDetailsDialog()
    {
        if (activeDetailsDialog is null) return;
        var current = activeDetailsDialog.DetailPanel.CurrentItem;
        if (current is null) return;

        // Match by Id first, then by plugin name (in case scope migration changed ID from css:x to css:x@inst or css-group:x)
        var updated = allComponents.FirstOrDefault(i => string.Equals(i.Id, current.Id, StringComparison.OrdinalIgnoreCase))
            ?? (current.IsPlugin
                ? allComponents.FirstOrDefault(i => i.IsPlugin && string.Equals(i.Name, current.Name, StringComparison.OrdinalIgnoreCase))
                : null);

        if (updated is null)
        {
            activeDetailsDialog.Close();
            return;
        }

        selectedComponentId = updated.Id;
        activeDetailsDialog.Title = updated.IsPlugin ? $"Configurar · {updated.Name}" : $"Detalhes · {updated.Name}";
        var scopeOpts = updated.IsPlugin ? BuildScopeInstanceOptions(updated.Plugin) : [];
        var configs = DiscoverConfigsForItem(updated, updated.Plugin);
        activeDetailsDialog.DetailPanel.Bind(updated, scopeOpts, frameworkStatuses, configs);
    }

    private void WireDetailPanel(ExtensionDetailPanel panelCtrl)
    {
        panelCtrl.PrimaryActionRequested += item => HandleDetailPrimaryAction(item);
        panelCtrl.InstallOrReinstallFrameworkRequested += item =>
        {
            if (item.Framework is { } fw) _ = InstallOrUpdateFrameworkAsync(fw);
        };
        panelCtrl.RepairGameInfoRequested += item =>
        {
            if (item.Framework?.Kind == FrameworkKind.MetamodSource) _ = RepairGameInfoAsync();
        };
        panelCtrl.CheckSingleRequested += item =>
        {
            if (item.IsFrameworkOrExtension) _ = CheckFrameworkReleasesAsync();
            else if (item.Plugin is { } p) _ = CheckSinglePluginInternalAsync(p);
        };
        panelCtrl.CheckRconRequested += _item => { _ = ExecuteCheckRconAsync(); };
        panelCtrl.ConfigureRequested += (item, cfg) => OpenConfigEditorFor(
            item.IsPlugin ? item.Name : (item.Framework?.Kind == FrameworkKind.Cs2Fixes ? "cs2fixes" : (item.Framework?.Kind == FrameworkKind.MetamodSource ? "metamod" : null)),
            item.IsPlugin ? item.PluginScope : null,
            item.IsPlugin ? item.TargetInstanceId : null,
            cfg?.FilePath);
        panelCtrl.FocusedPluginInstanceChanged += focusedPlugin =>
        {
            if (activeDetailsDialog?.DetailPanel.CurrentItem is { } cur)
                activeDetailsDialog.DetailPanel.UpdateDiscoveredConfigs(DiscoverConfigsForItem(cur, focusedPlugin));
        };
        panelCtrl.SaveScopeRequested += (plugin, targetSelection) =>
        {
            _ = ApplyPluginScopeChangeAsync(plugin, targetSelection);
        };
        panelCtrl.ToggleEnabledRequested += item =>
        {
            if (item.Plugin is { } p) _ = TogglePluginEnabledAsync(p);
        };
        panelCtrl.ToggleAutoUpdateRequested += item =>
        {
            if (item.Plugin is { } p) _ = TogglePluginAutoUpdateAsync(p);
        };
        panelCtrl.PinVersionRequested += item =>
        {
            if (item.Plugin is { } p) _ = TogglePinPluginVersionAsync(p);
        };
        panelCtrl.CancelPendingQueueRequested += item =>
        {
            if (item.Plugin is { } p) _ = CancelPendingQueueForPluginAsync(p);
        };
        panelCtrl.OpenVersionHistoryRequested += item =>
        {
            if (item.Plugin is { } p) _ = OpenVersionHistoryDialogAsync(p);
        };
        panelCtrl.RestorePreviousVersionRequested += item =>
        {
            if (item.Plugin is { } p)
            {
                var backup = p.VersionHistory?.LastOrDefault(v => !string.IsNullOrWhiteSpace(v.BackupDirectory) && Directory.Exists(v.BackupDirectory));
                if (backup is not null) _ = RestorePluginVersionAsync(p, backup);
            }
        };
        panelCtrl.AssociateRepoRequested += item =>
        {
            if (item.Plugin is { } p) _ = OpenVersionHistoryDialogAsync(p);
        };
        panelCtrl.OpenOfficialUrlRequested += item => OpenHttpsUrl(item.OfficialUrl);
        panelCtrl.OpenDirectoryRequested += item => OpenDirectory(item.DirectoryPath);
        panelCtrl.OpenAutoUpdateSettingsRequested += OpenSettingsInternal;
        panelCtrl.OpenQueueRequested += OpenUpdateQueueInternal;
        panelCtrl.UninstallRequested += item =>
        {
            if (item.Framework is { } fw) _ = UninstallFrameworkAsync(fw);
            else if (item.Plugin is { } p) _ = RemovePluginInternalAsync(p);
        };
    }

    private void OnCardPrimaryActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ExtensionComponentItem item })
        {
            e.Handled = true;
            selectedComponentId = item.Id;
            ComponentsList.SelectedItem = item;
            if (item.Framework is { IsInstalled: false } fw)
            {
                _ = InstallOrUpdateFrameworkAsync(fw);
                return;
            }
            OpenDetailsForItem(item);
        }
    }

    private void HandleDetailPrimaryAction(ExtensionComponentItem item)
    {
        if (item.Framework is { } fw)
        {
            if (!fw.IsInstalled || item.HasUpdateAvailable)
                _ = InstallOrUpdateFrameworkAsync(fw);
            else
                _ = CheckFrameworkReleasesAsync();
            return;
        }

        if (item.Plugin is { } plugin)
        {
            if (item.HasUpdateAvailable)
                _ = ExecuteUpdatePluginAsync(plugin);
            else if (item.HasRepository && plugin.UpdatePolicy != PluginUpdatePolicy.Pinned)
                _ = CheckSinglePluginInternalAsync(plugin);
            else
                OpenConfigEditorFor(plugin.Name, plugin.Scope, plugin.TargetInstanceId);
        }
    }

    private void ShowFeedbackBanner(string message, bool isError, string? actionLabel = null, Action? action = null)
    {
        FeedbackText.Text = message;
        if (TryFindResource(isError ? "ErrorBannerBorder" : "WarningBannerBorder") is Style st)
            FeedbackBanner.Style = st;
        pendingFeedbackAction = action;
        if (!string.IsNullOrWhiteSpace(actionLabel) && action is not null)
        {
            FeedbackActionBtn.Content = actionLabel;
            FeedbackActionBtn.Visibility = Visibility.Visible;
        }
        else
        {
            FeedbackActionBtn.Visibility = Visibility.Collapsed;
        }
        FeedbackBanner.Visibility = Visibility.Visible;
    }

    private void DismissFeedbackClick(object sender, RoutedEventArgs e)
    {
        FeedbackBanner.Visibility = Visibility.Collapsed;
        pendingFeedbackAction = null;
    }

    private void OnFeedbackActionClick(object sender, RoutedEventArgs e) => pendingFeedbackAction?.Invoke();

    private Installation? RequireInstallationAndStopped()
    {
        var installation = resolveInstallation();
        if (installation is null)
        {
            MessageBox.Show(OwnerWindow, "Configure primeiro a instalação V2 em 'Base CS2'.", "Base V2 não configurada", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        if (hasActiveInstances())
        {
            MessageBox.Show(OwnerWindow, "Existem instâncias ativas. Pare todas as instâncias antes de alterar frameworks, extensões ou plugins na base partilhada.", "Servidores em execução", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        return installation;
    }

    private Installation? RequireInstallationForScope(PluginScopeKind scope, IReadOnlyList<string> affectedInstanceIds, string operationLabel)
    {
        var installation = resolveInstallation();
        if (installation is null)
        {
            MessageBox.Show(OwnerWindow, "Configure primeiro a instalação V2 em 'Base CS2'.", "Base V2 não configurada", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }

        var report = PluginManagerService.EvaluateScopeImpact(
            frameworkStatuses,
            scope,
            affectedInstanceIds,
            GetAllProfileInstanceIds(),
            GetActiveProfileInstanceIds());

        if (report.ActiveInstancesRequiringRestart.Count > 0)
        {
            // When MaintenanceOrchestratorService is available, allow coordinated execution (checks player policy / restarts only affected instances).
            if (maintenanceOrchestrator is not null)
            {
                string needList = string.Join(", ", report.ActiveInstancesRequiringRestart);
                string unaffectedNote = report.UnaffectedActiveInstanceIds.Count > 0
                    ? $"\nSem impacto em: {string.Join(", ", report.UnaffectedActiveInstanceIds)}."
                    : "";
                if (MessageBox.Show(
                        OwnerWindow,
                        $"{operationLabel}\n\nServidores afetados em execução (precisam de paragem/reinício): {needList}.{unaffectedNote}\n\nCoordenar com a fila de manutenção e política de jogadores ligados?",
                        "Coordenação de manutenção",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    return null;
                }
                return installation;
            }

            MessageBox.Show(
                OwnerWindow,
                $"Servidores afetados ativos: {string.Join(", ", report.ActiveInstancesRequiringRestart)}.\nPare apenas essas instâncias antes de continuar.",
                "Servidores afetados em execução",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return null;
        }

        return installation;
    }

    private async Task ApplyPluginScopeChangeAsync(InstalledPluginInfo plugin, PluginScopeSelection targetSelection)
    {
        var installation = resolveInstallation();
        if (installation is null)
        {
            MessageBox.Show(OwnerWindow, "Configure primeiro a instalação V2 em 'Base CS2'.", "Base V2 não configurada", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var options = BuildScopeInstanceOptions(plugin);

        // Compute affected instances for restart/lock
        bool isInstanceScopedOnly = false;
        string[] affectedIds;
        if (plugin.Scope == PluginScopeKind.PerInstance && targetSelection.Scope == PluginScopeKind.PerInstance)
        {
            var currentSet = options.Where(o => o.IsCurrentlyAssigned).Select(o => o.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var targetSet = targetSelection.TargetInstanceIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            affectedIds = targetSelection.TargetInstanceIds.Where(id => !currentSet.Contains(id))
                .Concat(currentSet.Where(id => !targetSet.Contains(id)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            isInstanceScopedOnly = true;
        }
        else if (plugin.Scope == PluginScopeKind.LegacyShared && targetSelection.Scope == PluginScopeKind.Global)
        {
            // Metadata promotion only: no files moved, no restart required!
            affectedIds = [];
        }
        else
        {
            affectedIds = GetAllProfileInstanceIds().ToArray();
        }

        if (affectedIds.Length > 0 && RequireInstallationForScope(
                isInstanceScopedOnly ? PluginScopeKind.PerInstance : PluginScopeKind.Global,
                affectedIds,
                $"Alterar âmbito de '{plugin.Name}' para '{targetSelection.ToDisplayLabel()}'.") is null)
        {
            return;
        }

        await RunBusyAsync($"A alterar âmbito de '{plugin.Name}' para {targetSelection.ToDisplayLabel()}…", async token =>
        {
            if (createRecoveryPoint is not null)
                await createRecoveryPoint($"Pré-âmbito-{plugin.Name}", BackupComponents.Extensions);

            if (maintenanceOrchestrator is not null && affectedIds.Length > 0)
            {
                await maintenanceOrchestrator.ExecuteCoordinatedActionAsync(
                    new MaintenanceOperationRequest(
                        MaintenanceOperationKind.PluginScopeChange,
                        MaintenanceOperationOrigin.Manual,
                        $"Âmbito: {plugin.Name} → {targetSelection.ToDisplayLabel()}",
                        installation.BaseDirectory,
                        affectedIds,
                        ForceAuthorization: false,
                        IsInstanceScopedOnly: isInstanceScopedOnly),
                    async (_, ctx, ct) =>
                    {
                        await ctx.ReportStateAsync(MaintenanceOperationState.Applying, $"A migrar {plugin.Name}", null, null, ct).ConfigureAwait(false);
                        var updated = await Task.Run(() => pluginService.MigrateOrChangeScopeAsync(installation, plugin, targetSelection, frameworkStatuses, ct), ct).ConfigureAwait(false);
                        if (updated.Count > 0)
                            selectedComponentId = updated.Count > 1 && targetSelection.Scope == PluginScopeKind.PerInstance
                                ? $"css-group:{plugin.Name.ToLowerInvariant()}"
                                : updated[0].Id;
                        return (updated, new MaintenanceHandlerResult(true, $"Âmbito de '{plugin.Name}' alterado para '{targetSelection.ToDisplayLabel()}'."));
                    },
                    token);
            }
            else
            {
                var updated = await Task.Run(() => pluginService.MigrateOrChangeScopeAsync(installation, plugin, targetSelection, frameworkStatuses, token), token);
                if (updated.Count > 0)
                    selectedComponentId = updated.Count > 1 && targetSelection.Scope == PluginScopeKind.PerInstance
                        ? $"css-group:{plugin.Name.ToLowerInvariant()}"
                        : updated[0].Id;
            }
        });
    }

    private void SetBusyVisual(bool busy, string? statusMessage = null)
    {
        ActiveOperationBanner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ExtProgressBar.IsIndeterminate = busy;
        if (!busy) ExtProgressBar.Value = 0;
        if (!string.IsNullOrWhiteSpace(statusMessage)) OperationStatusText.Text = statusMessage;

        CheckServerPluginsBtn.IsEnabled = !busy;
        OpenSettingsBtn.IsEnabled = !busy;
        BatchUpdateBtn.IsEnabled = !busy && (autoUpdateService?.GetSnapshot().Queue
            .Any(q => !q.State.IsTerminal() && q.State != PluginUpdateQueueState.Quarantined && q.Policy != PluginUpdatePolicy.Pinned) ?? false);
        activeDetailsDialog?.DetailPanel.SetBusy(busy);
        BusyStateChanged?.Invoke(busy);
    }

    private async Task RunBusyAsync(string initialMessage, Func<CancellationToken, Task> work)
    {
        if (activeCts is not null)
        {
            MessageBox.Show(OwnerWindow, "Já existe uma operação em curso.", "Operação em curso", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        activeCts = new CancellationTokenSource();
        FeedbackBanner.Visibility = Visibility.Collapsed;
        SetBusyVisual(true, initialMessage);

        try
        {
            await work(activeCts.Token);
            onExtensionsChanged();
            await RefreshAllAsync();
        }
        catch (OperationCanceledException)
        {
            if (!disposed)
            {
                await RefreshAllAsync();
                ShowFeedbackBanner("Operação cancelada pelo utilizador.", isError: false);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or HttpRequestException or ArgumentException)
        {
            if (!disposed)
            {
                onExtensionsChanged();
                await RefreshAllAsync();
                ShowFeedbackBanner(ex.Message, isError: true);
            }
        }
        finally
        {
            activeCts?.Dispose();
            activeCts = null;
            if (!disposed)
                SetBusyVisual(false);
            ActiveOperationCompleted?.Invoke();
        }
    }

    private void CancelOpClick(object sender, RoutedEventArgs e) => activeCts?.Cancel();

    private void CheckAllUpdatesInternal() => _ = CheckAllUpdatesAsync();

    private async Task CheckAllUpdatesAsync()
    {
        var installation = resolveInstallation();
        string? failedSummary = null;
        await RunBusyAsync("A verificar versões oficiais de frameworks e extensões…", async token =>
        {
            latestReleases = await frameworkService.CheckAndPersistReleasesAsync(installation, includePrereleases: false, token);
            hasCheckedRemoteThisSession = true;

            if (installation is null)
                return;

            var fwAfter = await frameworkService.InspectAsync(installation, available: null, serverStates: null, token);
            int fwFailures = fwAfter.Count(f => f.CheckOutcome == ExtensionCheckOutcome.Failed);

            int pluginFailures = 0;
            if (autoUpdateService is not null)
            {
                OperationStatusText.Text = "A verificar atualizações de plugins GitHub…";
                await Task.Run(() => autoUpdateService.CheckAllPluginsAsync(isScheduled: false, token), token);
            }
            else
            {
                var linked = allPlugins.Where(p => !string.IsNullOrWhiteSpace(p.GitHubRepository)).ToArray();
                foreach (var p in linked)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        await Task.Run(() => pluginService.CheckPluginUpdateAsync(installation, p, frameworkStatuses, token), token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch
                    {
                        pluginFailures++;
                    }
                }
            }

            if (fwFailures > 0 || pluginFailures > 0)
                failedSummary = $"Verificação concluída com falhas ({fwFailures} framework(s), {pluginFailures} plugin(s)). Os componentes afetados estão marcados como 'Falha na verificação'.";
        });

        if (!disposed && failedSummary is not null)
            ShowFeedbackBanner(failedSummary, isError: true);
    }

    private async Task CheckFrameworkReleasesAsync()
    {
        var installation = resolveInstallation();
        string? failedSummary = null;
        await RunBusyAsync("A consultar versões oficiais no GitHub…", async token =>
        {
            latestReleases = await frameworkService.CheckAndPersistReleasesAsync(installation, includePrereleases: false, token);
            hasCheckedRemoteThisSession = true;
            if (installation is not null)
            {
                var fwAfter = await frameworkService.InspectAsync(installation, available: null, serverStates: null, token);
                int fwFailures = fwAfter.Count(f => f.CheckOutcome == ExtensionCheckOutcome.Failed);
                if (fwFailures > 0)
                    failedSummary = $"Falha ao verificar {fwFailures} framework(s)/extensão(ões). Verifique os detalhes de cada item.";
            }
        });

        if (!disposed && failedSummary is not null)
            ShowFeedbackBanner(failedSummary, isError: true);
    }

    private async Task RepairGameInfoAsync()
    {
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        await RunBusyAsync("A reparar gameinfo.gi…", async token =>
        {
            string giPath = Path.Combine(installation.BaseDirectory, "game", "csgo", "gameinfo.gi");
            FrameworkManagerService.EnsureGameInfoConfigured(giPath);
            await frameworkService.InvalidateVerificationAsync(installation.Root, FrameworkKind.MetamodSource, token);
            await historyStore.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                DateTimeOffset.UtcNow, "Reparação", "gameinfo.gi", "Concluída",
                "Linha 'Game csgo/addons/metamod' restaurada automaticamente."), token);
        });
    }

    private async Task InstallOrUpdateFrameworkAsync(FrameworkStatus fw)
    {
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        await RunBusyAsync($"A preparar {fw.DisplayName}…", async token =>
        {
            FrameworkReleaseInfo? release = latestReleases.TryGetValue(fw.Kind, out var memRel) ? memRel : null;
            release ??= await frameworkService.GetCachedReleaseAsync(installation, fw.Kind, token);
            if (release is null)
            {
                OperationStatusText.Text = "A consultar release oficial…";
                latestReleases = await frameworkService.CheckAndPersistReleasesAsync(installation, includePrereleases: false, token);
                hasCheckedRemoteThisSession = true;
                if (!latestReleases.TryGetValue(fw.Kind, out release))
                    throw new InvalidDataException($"Nenhum release Windows compatível encontrado para {fw.DisplayName}.");
            }

            if (MessageBox.Show(OwnerWindow,
                    $"Instalar/atualizar {fw.DisplayName} ({release.Version}) na base partilhada V2?\nOrigem: {release.DownloadUrl}\n\nEsta alteração afeta todas as instâncias desta base.",
                    "Confirmar instalação", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            if (createRecoveryPoint is not null)
            {
                OperationStatusText.Text = $"A criar ponto de recuperação antes de alterar {fw.DisplayName}…";
                await createRecoveryPoint($"Pré-{fw.DisplayName}", BackupComponents.Extensions | BackupComponents.Instances);
            }

            var progress = new Progress<string>(msg => { if (!disposed) Dispatcher.InvokeAsync(() => OperationStatusText.Text = msg); });
            await Task.Run(() => frameworkService.InstallOrUpdateAsync(installation, release, progress, token), token);
        });
    }

    private async Task UninstallFrameworkAsync(FrameworkStatus fw)
    {
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        var dependents = GetDependentComponents(fw.Kind);
        if (dependents.Count > 0)
        {
            string list = string.Join(", ", dependents);
            if (MessageBox.Show(OwnerWindow,
                    $"Atenção: os seguintes componentes dependem de {fw.DisplayName}: {list}.\nDesinstalar poderá impedir o carregamento destes componentes na base partilhada.\n\nDeseja continuar mesmo assim? (Será criado um backup automático.)",
                    "Dependências detetadas", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
        }
        else if (MessageBox.Show(OwnerWindow,
                     $"Desinstalar {fw.DisplayName} da base partilhada V2? Será criado um backup automático.",
                     "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        await RunBusyAsync($"A remover {fw.DisplayName}…", async token =>
        {
            await frameworkService.UninstallAsync(installation, fw.Kind, token);
        });
    }

    private List<string> GetDependentComponents(FrameworkKind kind)
    {
        var deps = new List<string>();
        string label = kind switch
        {
            FrameworkKind.MetamodSource => "Metamod:Source",
            FrameworkKind.CounterStrikeSharp => "CounterStrikeSharp",
            FrameworkKind.Cs2Fixes => "CS2Fixes",
            _ => kind.ToString()
        };

        foreach (var fw in frameworkStatuses.Where(f => f.IsInstalled && f.Kind != kind))
        {
            if (fw.Dependencies.Any(d => d.Contains(label, StringComparison.OrdinalIgnoreCase)))
                deps.Add(fw.DisplayName);
        }
        foreach (var p in allPlugins.Where(p => p.IsEnabled))
        {
            if (p.Dependencies.Any(d => d.Contains(label, StringComparison.OrdinalIgnoreCase))
                || p.Framework.Contains(label, StringComparison.OrdinalIgnoreCase))
                deps.Add(p.Name);
        }
        return deps.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private void OpenSmartImportInternal() => _ = OpenSmartImportAsync();

    private async Task OpenSmartImportAsync()
    {
        var installation = resolveInstallation();
        if (installation is null)
        {
            MessageBox.Show(OwnerWindow, "Configure primeiro a instalação V2 em 'Base CS2'.", "Base V2 não configurada", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new PluginImportDialog(
            OwnerWindow,
            pluginService,
            () => frameworkStatuses,
            async token =>
            {
                if (hasActiveInstances())
                {
                    MessageBox.Show(OwnerWindow, "Pare todas as instâncias ativas antes de instalar ou reparar Metamod:Source e CounterStrikeSharp na base partilhada.", "Servidores em execução", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return frameworkStatuses;
                }

                var statuses = await frameworkService.InspectAsync(installation, available: null, null, token);
                var mm = statuses.FirstOrDefault(f => f.Kind == FrameworkKind.MetamodSource);
                var css = statuses.FirstOrDefault(f => f.Kind == FrameworkKind.CounterStrikeSharp);

                if (mm is not null && mm.IsInstalled && !mm.GameInfoConfigured)
                {
                    string giPath = Path.Combine(installation.BaseDirectory, "game", "csgo", "gameinfo.gi");
                    FrameworkManagerService.EnsureGameInfoConfigured(giPath);
                    await frameworkService.InvalidateVerificationAsync(installation.Root, FrameworkKind.MetamodSource, token);
                    await historyStore.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                        DateTimeOffset.UtcNow, "Reparação", "gameinfo.gi", "Concluída",
                        "Linha 'Game csgo/addons/metamod' restaurada automaticamente."), token);
                    statuses = await frameworkService.InspectAsync(installation, available: null, null, token);
                    mm = statuses.FirstOrDefault(f => f.Kind == FrameworkKind.MetamodSource);
                }

                if ((mm is null || !mm.IsInstalled) || (css is null || !css.IsInstalled))
                {
                    var rels = await frameworkService.CheckAndPersistReleasesAsync(installation, includePrereleases: false, token);
                    latestReleases = rels;
                    hasCheckedRemoteThisSession = true;
                    if ((mm is null || !mm.IsInstalled) && rels.TryGetValue(FrameworkKind.MetamodSource, out var mmRel))
                        await frameworkService.InstallOrUpdateAsync(installation, mmRel, null, token);
                    if ((css is null || !css.IsInstalled) && rels.TryGetValue(FrameworkKind.CounterStrikeSharp, out var cssRel))
                        await frameworkService.InstallOrUpdateAsync(installation, cssRel, null, token);
                }

                await RefreshAllAsync();
                return frameworkStatuses;
            },
            initialSource: null,
            autoAnalyze: false,
            instances: BuildScopeInstanceOptions());

        if (dialog.ShowDialog() != true || dialog.AcceptedInspection is not { } inspection)
            return;

        var chosenScope = dialog.SelectedScopeSelection;
        if (RequireInstallationForScope(chosenScope.Scope, chosenScope.TargetInstanceIds, $"Instalar plugin em '{chosenScope.ToDisplayLabel()}'.") is null)
            return;

        if (MessageBox.Show(OwnerWindow,
                $"Aviso de segurança: plugins executam código de terceiros dentro do servidor CS2.\nNenhum script ou código-fonte será compilado/executado pelo gestor.\n\nConfirmar instalação de '{inspection.ProjectName ?? inspection.Source.NormalizedSource}' ({dialog.SelectedRelease?.NormalizedVersion ?? "ZIP local"}) em [{chosenScope.ToDisplayLabel()}]?",
                "Código de terceiros", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        var chosenRelease = dialog.SelectedRelease;
        var chosenAsset = dialog.SelectedAsset;
        var chosenPolicy = dialog.SelectedUpdatePolicy;
        bool allowPrereleases = dialog.IncludePrereleases;

        await RunBusyAsync($"A instalar plugin [{chosenScope.ToDisplayLabel()}]…", async token =>
        {
            if (createRecoveryPoint is not null)
                await createRecoveryPoint("Pré-plugin-Import", BackupComponents.Extensions);

            var installedList = await Task.Run(() => pluginService.InstallFromInspectionForScopeAsync(
                installation,
                inspection,
                chosenScope,
                chosenRelease,
                chosenAsset,
                chosenPolicy,
                allowPrereleases,
                token), token);
            if (installedList.Count > 0)
                selectedComponentId = installedList[0].Id;
        });
    }

    private async void BatchUpdatePluginsClick(object sender, RoutedEventArgs e)
    {
        if (autoUpdateService is null)
        {
            MessageBox.Show(OwnerWindow, "Serviço central de atualizações indisponível neste contexto.", "Atualizações", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var snap = autoUpdateService.GetSnapshot();
        var pendingIds = snap.Queue
            .Where(q => !q.State.IsTerminal() && q.State != PluginUpdateQueueState.Quarantined && q.Policy != PluginUpdatePolicy.Pinned)
            .Select(q => q.Id)
            .ToArray();

        if (pendingIds.Length == 0)
        {
            ShowFeedbackBanner("Nenhuma atualização elegível na fila. Use 'Verificar atualizações' primeiro.", isError: false, actionLabel: "Verificar", action: CheckAllUpdatesInternal);
            return;
        }

        if (MessageBox.Show(OwnerWindow,
                $"Aplicar em lote {pendingIds.Length} atualização(ões) pendente(s)? As instâncias ativas na base partilhada serão paradas uma única vez para atualização agrupada, backup, reinício e confirmação RCON.",
                "Atualização agrupada de plugins", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync($"A aplicar lote de {pendingIds.Length} atualização(ões)…", async token =>
        {
            await Task.Run(() => autoUpdateService.ApplyBatchAsync(pendingIds, forceManualApply: true, token), token);
        });
    }

    private void OpenUpdateQueueClick(object sender, RoutedEventArgs e) => OpenUpdateQueueInternal();

    private void OpenUpdateQueueInternal()
    {
        var dlg = new PluginUpdateQueueDialog(
            OwnerWindow,
            autoUpdateService,
            async _ =>
            {
                onExtensionsChanged();
                await RefreshAllAsync();
            },
            allHistory);
        dlg.ShowDialog();
        _ = RefreshAllAsync();
    }

    private void OpenSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsInternal();

    private void OpenSettingsInternal()
    {
        var cur = autoUpdateService?.GetSnapshot().Settings ?? new PluginAutoUpdateSettings();
        var dlg = new ExtensionAutoUpdateSettingsDialog(
            OwnerWindow,
            cur,
            serviceAvailable: autoUpdateService is not null,
            onOpenConfigEditor: () => OpenConfigEditorFor(null));

        if (dlg.ShowDialog() == true && autoUpdateService is not null)
            _ = SaveAutoUpdateSettingsAsync(dlg.SelectedIntervalMinutes, dlg.OnlyUpdateWhenEmptyOrStopped);
    }

    private async Task SaveAutoUpdateSettingsAsync(int intervalMinutes, bool onlyWhenStopped)
    {
        if (autoUpdateService is null) return;
        await autoUpdateService.UpdateSettingsAsync(intervalMinutes, onlyWhenStopped);
        await RefreshAllAsync();
    }

    private async Task ExecuteUpdatePluginAsync(InstalledPluginInfo plugin)
    {
        var installation = resolveInstallation();
        if (installation is null) return;

        if (autoUpdateService is not null && !string.IsNullOrWhiteSpace(plugin.GitHubRepository))
        {
            await RunBusyAsync($"A preparar atualização de '{plugin.Name}'…", async token =>
            {
                var inspection = await Task.Run(() => pluginService.InspectSourceAsync(plugin.GitHubRepository!, plugin.IncludePrereleases, token), token);
                if (!inspection.IsCompatible || inspection.SelectedRelease is null)
                    throw new InvalidDataException(inspection.CompatibilityReason);

                var qItem = await Task.Run(() => autoUpdateService.EnqueueUpdateAsync(plugin, inspection, PluginUpdateOrigin.Manual, token), token);
                if (hasActiveInstances() && MessageBox.Show(OwnerWindow,
                        $"Aplicar '{plugin.Name}' (v{plugin.DisplayVersion} → v{qItem.TargetVersion})? As instâncias ativas na base serão paradas, atualizadas, reiniciadas e validadas por RCON.",
                        "Confirmar atualização", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    return;
                }

                await Task.Run(() => autoUpdateService.ApplyBatchAsync([qItem.Id], forceManualApply: true, token), token);
            });
            return;
        }

        if (RequireInstallationAndStopped() is null) return;
        await RunBusyAsync($"A atualizar '{plugin.Name}'…", async token =>
        {
            if (createRecoveryPoint is not null)
                await createRecoveryPoint($"Pré-update-{plugin.Name}", BackupComponents.Extensions);

            await Task.Run(() => pluginService.UpdatePluginAsync(installation, plugin, frameworkStatuses, token), token);
        });
    }

    private async Task TogglePluginEnabledAsync(InstalledPluginInfo plugin)
    {
        string[] affected = plugin.Scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(plugin.TargetInstanceId)
            ? [plugin.TargetInstanceId]
            : [];
        var installation = RequireInstallationForScope(plugin.Scope, affected, $"{(plugin.IsEnabled ? "Desativar" : "Ativar")} '{plugin.Name}' ({plugin.ScopeDisplayLabel}).");
        if (installation is null) return;

        bool targetEnable = !plugin.IsEnabled;
        await RunBusyAsync($"A {(targetEnable ? "ativar" : "desativar")} '{plugin.Name}' [{plugin.ScopeDisplayLabel}]…", async token =>
        {
            await pluginService.SetPluginEnabledAsync(installation, plugin, targetEnable, token);
        });
    }

    private async Task TogglePluginAutoUpdateAsync(InstalledPluginInfo plugin)
    {
        var inst = resolveInstallation();
        if (inst is null) return;
        bool isAuto = plugin.UpdatePolicy == PluginUpdatePolicy.Automatic;
        var nextPolicy = isAuto ? PluginUpdatePolicy.Manual : PluginUpdatePolicy.Automatic;
        await RunBusyAsync($"A atualizar política de '{plugin.Name}'…", async token =>
        {
            await pluginService.SetPluginUpdateSettingsAsync(inst, plugin, nextPolicy, plugin.IncludePrereleases, token);
        });
    }

    private async Task TogglePinPluginVersionAsync(InstalledPluginInfo plugin)
    {
        var inst = resolveInstallation();
        if (inst is null) return;
        bool isPinned = plugin.UpdatePolicy == PluginUpdatePolicy.Pinned;
        var nextPolicy = isPinned ? PluginUpdatePolicy.Manual : PluginUpdatePolicy.Pinned;
        string? pinnedVer = isPinned ? null : plugin.DisplayVersion;
        await RunBusyAsync($"A atualizar versão fixa de '{plugin.Name}'…", async token =>
        {
            await pluginService.SetPluginUpdateSettingsAsync(inst, plugin, nextPolicy, plugin.IncludePrereleases, pinnedVer, token);
        });
    }

    private async Task CancelPendingQueueForPluginAsync(InstalledPluginInfo plugin)
    {
        if (autoUpdateService is null) return;
        var q = autoUpdateService.GetSnapshot().Queue.LastOrDefault(x => x.PluginId.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase) && !x.State.IsTerminal());
        if (q is not null)
        {
            await autoUpdateService.CancelQueueItemAsync(q.Id);
            await RefreshAllAsync();
        }
    }

    private async Task CheckSinglePluginInternalAsync(InstalledPluginInfo plugin)
    {
        var installation = resolveInstallation();
        if (installation is null) return;

        await RunBusyAsync($"A verificar atualizações de '{plugin.Name}'…", async token =>
        {
            await Task.Run(() => pluginService.CheckPluginUpdateAsync(installation, plugin, frameworkStatuses, token), token);
            hasCheckedRemoteThisSession = true;
        });
    }

    private async Task OpenVersionHistoryDialogAsync(InstalledPluginInfo plugin)
    {
        var installation = resolveInstallation();
        if (installation is null) return;

        var dialog = new PluginVersionHistoryDialog(OwnerWindow, plugin);
        if (dialog.ShowDialog() != true) return;

        if (!string.IsNullOrWhiteSpace(dialog.AssociatedRepositoryInput))
        {
            await RunBusyAsync($"A associar repositório a '{plugin.Name}'…", async token =>
            {
                await Task.Run(() => pluginService.AssociateRepositoryAsync(installation, plugin, dialog.AssociatedRepositoryInput, frameworkStatuses, token), token);
            });
            return;
        }

        if (dialog.UpdatedPolicy is { } newPolicy)
        {
            await RunBusyAsync($"A guardar política de '{plugin.Name}'…", async token =>
            {
                await pluginService.SetPluginUpdateSettingsAsync(installation, plugin, newPolicy, dialog.UpdatedIncludePrereleases, dialog.UpdatedPinnedVersion, token);
            });
            return;
        }

        if (dialog.RestoreRequestedVersion is { } entry)
            await RestorePluginVersionAsync(plugin, entry);
    }

    private async Task RestorePluginVersionAsync(InstalledPluginInfo plugin, PluginVersionHistoryEntry entry)
    {
        string[] affected = plugin.Scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(plugin.TargetInstanceId)
            ? [plugin.TargetInstanceId]
            : [];
        var installation = RequireInstallationForScope(plugin.Scope, affected, $"Restaurar '{plugin.Name}' ({plugin.ScopeDisplayLabel}) para v{entry.ReleaseVersion}.");
        if (installation is null) return;

        if (MessageBox.Show(OwnerWindow,
                $"Restaurar a versão anterior '{entry.ReleaseVersion}' de '{plugin.Name}' [{plugin.ScopeDisplayLabel}] a partir do backup preservado?",
                "Restaurar versão", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync($"A restaurar '{plugin.Name}' para v{entry.ReleaseVersion}…", async token =>
        {
            await Task.Run(() => pluginService.RestorePreviousVersionAsync(installation, plugin, entry, frameworkStatuses, token), token);
        });
    }

    private async Task RemovePluginInternalAsync(InstalledPluginInfo plugin)
    {
        string[] affected = plugin.Scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(plugin.TargetInstanceId)
            ? [plugin.TargetInstanceId]
            : [];
        var installation = RequireInstallationForScope(plugin.Scope, affected, $"Remover '{plugin.Name}' ({plugin.ScopeDisplayLabel}).");
        if (installation is null) return;

        if (MessageBox.Show(OwnerWindow, $"Remover o plugin '{plugin.Name}' [{plugin.ScopeDisplayLabel}]? Um backup será guardado.", "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync($"A remover '{plugin.Name}' [{plugin.ScopeDisplayLabel}]…", async token =>
        {
            await pluginService.RemovePluginAsync(installation, plugin, token);
            if (selectedComponentId == plugin.Id)
                selectedComponentId = null;
        });
    }

    private async void CheckServerPluginsClick(object sender, RoutedEventArgs e) => await ExecuteCheckRconAsync();

    public Task CheckServerPluginsForTestingAsync() => ExecuteCheckRconAsync();

    private async Task ExecuteCheckRconAsync()
    {
        var selectedInstance = TargetRconInstance;
        Func<string, int, string, CancellationToken, Task<IReadOnlyList<string>>>? rconInvoker =
            sendRconCommand ?? (rconService is not null
                ? (id, port, cmd, ct) => rconService.SendCommandAsync(id, port, cmd, ct)
                : null);

        if (selectedInstance is null || rconInvoker is null || !selectedInstance.IsProfileMode || !selectedInstance.IsRconAvailable)
        {
            ShowFeedbackBanner("Selecione uma instância ativa com RCON disponível no Perfil V2 para confirmar o carregamento no servidor.", isError: false);
            return;
        }

        await RunBusyAsync($"A consultar carregamento em '{selectedInstance.Data.Name}' via RCON…", async token =>
        {
            lastRconQueriedInstanceId = selectedInstance.Data.Id;
            lastMetaVersionLines = null;
            lastMetaListLines = null;
            lastCssPluginsLines = null;

            lastMetaVersionLines = await rconInvoker(selectedInstance.Data.Id, selectedInstance.Data.Port, "meta version", token);
            lastMetaListLines = await rconInvoker(selectedInstance.Data.Id, selectedInstance.Data.Port, "meta list", token);
            try
            {
                lastCssPluginsLines = await rconInvoker(selectedInstance.Data.Id, selectedInstance.Data.Port, "css_plugins list", token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastCssPluginsLines = [$"ERROR: Falha ao consultar 'css_plugins list' via RCON: {ex.Message}"];
            }
        });

        if (disposed) return;

        var cssStatus = frameworkStatuses.FirstOrDefault(f => f.Kind == FrameworkKind.CounterStrikeSharp);
        if (cssStatus is { ServerLoadState: PluginServerLoadState.FailedToLoad })
        {
            showingLayoutFeedback = false;
            ShowFeedbackBanner(cssStatus.ServerLoadDetail, isError: true);
            return;
        }

        var assignedPlugins = allPlugins
            .Where(p => p.IsEnabled && p.AppliesToInstance(selectedInstance.Data.Id))
            .ToArray();
        var failedPlugins = assignedPlugins
            .Where(p => p.ServerLoadState is PluginServerLoadState.FailedToLoad or PluginServerLoadState.ConfirmedNotLoaded)
            .ToArray();

        if (failedPlugins.Length > 0)
        {
            string names = string.Join(", ", failedPlugins.Select(p => p.Name));
            showingLayoutFeedback = false;
            ShowFeedbackBanner(
                $"Verificação RCON em '{selectedInstance.Data.Name}': plugin(s) não carregado(s) no servidor: {names}. {failedPlugins[0].ServerLoadDetail}",
                isError: true);
            return;
        }

        int loadedCount = assignedPlugins.Count(p => p.ServerLoadState == PluginServerLoadState.ConfirmedLoaded);
        showingLayoutFeedback = false;
        ShowFeedbackBanner(
            $"RCON verificado em '{selectedInstance.Data.Name}': Metamod, CounterStrikeSharp e {loadedCount} plugin(s) confirmados no servidor.",
            isError: false);
    }

    private void OpenConfigEditorFor(
        string? pluginFilter,
        PluginScopeKind? scopeFilter = null,
        string? instanceIdFilter = null,
        string? initialFilePath = null)
    {
        var installation = resolveInstallation();
        if (installation is null)
        {
            MessageBox.Show(OwnerWindow, "Configure primeiro a instalação V2 em 'Base CS2'.", "Base V2 não configurada", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var configs = configService.DiscoverConfigs(installation, pluginFilter, scopeFilter, instanceIdFilter);

        bool affectedActive = scopeFilter == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(instanceIdFilter)
            ? GetActiveProfileInstanceIds().Contains(instanceIdFilter, StringComparer.OrdinalIgnoreCase)
            : hasActiveInstances();

        new PluginConfigEditorWindow(installation, configService, configs, affectedActive, initialFilePath) { Owner = activeDetailsDialog ?? OwnerWindow }.ShowDialog();
    }

    private static void OpenHttpsUrl(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private static void OpenDirectory(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        activeCts?.Cancel();
        activeCts?.Dispose();
        activeCts = null;
        lifetimeCts.Cancel();
        lifetimeCts.Dispose();
        ComponentsList.ItemsSource = null;
        HistoryList.ItemsSource = null;
        activeDetailsDialog?.Close();
        activeDetailsDialog = null;
        latestReleases.Clear();
        frameworkStatuses = [];
        allPlugins = [];
        allComponents = [];
        allHistory = [];
        allUnifiedHistory = [];
        lastMetaVersionLines = null;
        lastMetaListLines = null;
        lastCssPluginsLines = null;
        ActiveOperationCompleted = null;
        BusyStateChanged = null;
    }
}
