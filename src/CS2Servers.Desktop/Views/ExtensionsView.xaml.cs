using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;
using Microsoft.Win32;

namespace CS2Servers.Desktop.Views;

public partial class ExtensionsView : UserControl, IModuleView
{
    private static readonly SolidColorBrush CompatOkBrush = FreezeBrush(0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush CompatWarnBrush = FreezeBrush(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush CompatErrBrush = FreezeBrush(0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush CompatInfoBrush = FreezeBrush(0x5E, 0xEA, 0xD4);
    private static readonly SolidColorBrush CompatUnknownBrush = FreezeBrush(0x94, 0xA3, 0xB8);

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly PanelViewModel panel;
    private readonly Func<Installation?> resolveInstallation;
    private readonly RconService? rconService;
    private readonly Func<bool> hasActiveInstances;
    private readonly Func<string, BackupComponents, Task>? createRecoveryPoint;
    private readonly Action onExtensionsChanged;

    private readonly ExtensionHistoryStore historyStore = new();
    private readonly FrameworkManagerService frameworkService;
    private readonly PluginManagerService pluginService;
    private readonly PluginAutoUpdateService? autoUpdateService;
    private readonly PluginConfigService configService = new();

    private Dictionary<FrameworkKind, FrameworkReleaseInfo> latestReleases = new();
    private IReadOnlyList<FrameworkStatus> frameworkStatuses = [];
    private IReadOnlyList<InstalledPluginInfo> allPlugins = [];
    private IReadOnlyList<ExtensionHistoryEntry> allHistory = [];
    private IReadOnlyList<string>? lastMetaVersionLines;
    private IReadOnlyList<string>? lastMetaListLines;
    private IReadOnlyList<string>? lastCssPluginsLines;
    private readonly CancellationTokenSource lifetimeCts = new();
    private CancellationTokenSource? activeCts;
    private bool syncingIntervalCombo;
    private bool disposed;

    public sealed class FrameworkCardItem(FrameworkStatus status)
    {
        public FrameworkStatus Status { get; } = status;
        public string DescriptionText => Status.Kind switch
        {
            FrameworkKind.MetamodSource => "Carregador base de plugins nativos para Source 2 / CS2.",
            FrameworkKind.CounterStrikeSharp => "Runtime .NET gerido sobre Metamod para plugins C# do CS2.",
            FrameworkKind.Cs2Fixes => "Extensão comunitária opcional em Metamod com ajustes de servidor.",
            _ => "Framework compatível com CS2."
        };
        public string CompatibilityLabel => Status.HasCompatibilityWarning
            ? "Aviso de compatibilidade"
            : (Status.IsInstalled ? "Compatível V2" : "Estado por verificar");
        public Brush CompatibilityBrush => Status.HasCompatibilityWarning
            ? CompatWarnBrush
            : (Status.IsInstalled ? CompatOkBrush : CompatUnknownBrush);
        public string DependenciesText => Status.Dependencies.Count == 0
            ? "Sem dependências."
            : "Dependências: " + string.Join(", ", Status.Dependencies);
    }

    public sealed class PluginCardItem
    {
        public PluginCardItem(InstalledPluginInfo plugin) => Plugin = plugin;
        public InstalledPluginInfo Plugin { get; }
        public string IconGlyph => Plugin.Framework.Equals("Metamod", StringComparison.OrdinalIgnoreCase) ? "MM" : "C#";
        public string InstalledVersionBadge => Plugin.DisplayVersion == "Desconhecida" ? "v?" : $"v{Plugin.DisplayVersion}";
        public string ToggleLabel => Plugin.IsEnabled ? "Desativar" : "Ativar";
        public bool HasRepository => !string.IsNullOrWhiteSpace(Plugin.GitHubRepository);
        public bool CanUpdateNow => HasRepository && Plugin.UpdatePolicy != PluginUpdatePolicy.Pinned;

        public string RepoSuffixText => HasRepository ? $" · GitHub: {Plugin.GitHubRepository}" : " · Origem local / sem repositório";
        public string LatestVersionText => !string.IsNullOrWhiteSpace(Plugin.LatestAvailableVersion)
            ? Plugin.LatestAvailableVersion!
            : (HasRepository ? "Não verificada" : "Sem origem GitHub");
        public string LastCheckedText => Plugin.LastCheckedUtc.HasValue
            ? Plugin.LastCheckedUtc.Value.LocalDateTime.ToString("g")
            : "Nunca";
        public string DependenciesSummaryText => Plugin.Dependencies.Count == 0
            ? "Nenhuma declarada"
            : string.Join(", ", Plugin.Dependencies);

        public string AutoUpdateBadgeText => Plugin.UpdatePolicy switch
        {
            PluginUpdatePolicy.Automatic => "Auto-update: Ativo",
            PluginUpdatePolicy.Pinned => string.IsNullOrWhiteSpace(Plugin.PinnedVersion)
                ? "Versão fixa"
                : $"Fixa: v{Plugin.PinnedVersion}",
            _ => "Auto-update: Manual"
        };

        public Brush AutoUpdateBrush => Plugin.UpdatePolicy switch
        {
            PluginUpdatePolicy.Automatic => CompatOkBrush,
            PluginUpdatePolicy.Pinned => CompatInfoBrush,
            _ => CompatUnknownBrush
        };

        public Brush LatestVersionBrush => Plugin.HasUpdateAvailable ? CompatWarnBrush : CompatOkBrush;

        public Brush OperationalStateBrush => Plugin.OperationalState switch
        {
            PluginOperationalState.Loaded or PluginOperationalState.UpToDate => CompatOkBrush,
            PluginOperationalState.Loading
                or PluginOperationalState.UpdateAvailable
                or PluginOperationalState.AwaitingMaintenance
                or PluginOperationalState.MissingDependency => CompatWarnBrush,
            PluginOperationalState.Incompatible or PluginOperationalState.LoadFailed => CompatErrBrush,
            PluginOperationalState.Installed => CompatInfoBrush,
            _ => CompatUnknownBrush
        };

        public Brush ServerLoadBrush => Plugin.ServerLoadState switch
        {
            PluginServerLoadState.ConfirmedLoaded => CompatOkBrush,
            PluginServerLoadState.Loading or PluginServerLoadState.ConfirmedNotLoaded => CompatWarnBrush,
            PluginServerLoadState.FailedToLoad => CompatErrBrush,
            _ => CompatUnknownBrush
        };

        public Brush DetailTextBrush => Plugin.IsQuarantined || Plugin.IsIncompatible || Plugin.ServerLoadState == PluginServerLoadState.FailedToLoad
            ? CompatErrBrush
            : (!string.IsNullOrWhiteSpace(Plugin.QueueStatusDetail)
                || !string.IsNullOrWhiteSpace(Plugin.CompatibilityWarning)
                || Plugin.HasMissingDependency
                || Plugin.ServerLoadState == PluginServerLoadState.Loading
                ? CompatWarnBrush
                : CompatUnknownBrush);

        public string WarningOrDetail
        {
            get
            {
                if (Plugin.IsQuarantined)
                    return $"Quarentena: {Plugin.QuarantineReason ?? "Versão falhou na validação pós-atualização."}";
                if (Plugin.ActiveQueueState is { } qs && !qs.IsTerminal())
                    return $"Fila ({qs.ToDisplayLabel()}): {Plugin.QueueStatusDetail ?? Plugin.ServerLoadDetail}";
                if (!string.IsNullOrWhiteSpace(Plugin.CompatibilityWarning))
                    return $"Aviso: {Plugin.CompatibilityWarning}";
                return Plugin.ServerLoadDetail;
            }
        }
    }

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
        PluginAutoUpdateService? autoUpdateService = null)
    {
        InitializeComponent();
        this.panel = panel;
        this.resolveInstallation = resolveInstallation;
        this.rconService = rconService;
        this.hasActiveInstances = hasActiveInstances;
        this.createRecoveryPoint = createRecoveryPoint;
        this.onExtensionsChanged = onExtensionsChanged;

        var http = resolveHttp() ?? FrameworkManagerService.CreateDefaultHttpClient();
        frameworkService = sharedFrameworkService ?? new FrameworkManagerService(http, historyStore);
        pluginService = sharedPluginService ?? new PluginManagerService(http, historyStore);
        this.autoUpdateService = autoUpdateService;
    }

    public bool HasActiveOperation => activeCts is not null;
    public string ActiveOperationDescription => "Gestão / transferência de frameworks e plugins";
    public event Action? ActiveOperationCompleted;

    public void SaveUiState(ModuleUiStateCache cache)
    {
        cache.Save(NavSection.Extensions, new ModuleUiState(
            SelectedTabIndex: ExtTabs.SelectedIndex,
            SearchQuery: PluginSearchBox.Text,
            FilterIndex: PluginFilterBox.SelectedIndex,
            SelectedInstanceId: (ExtInstanceSwitcher.SelectedItem as InstanceViewModel)?.Data.Id,
            SecondarySearchQuery: HistorySearchBox.Text));
    }

    public void RestoreUiState(ModuleUiStateCache cache)
    {
        var st = cache.TryGet(NavSection.Extensions);
        if (st is null) return;
        ExtTabs.SelectedIndex = Math.Clamp(st.SelectedTabIndex, 0, Math.Max(0, ExtTabs.Items.Count - 1));
        PluginSearchBox.Text = st.SearchQuery;
        if (st.FilterIndex >= 0 && st.FilterIndex < PluginFilterBox.Items.Count)
            PluginFilterBox.SelectedIndex = st.FilterIndex;
        HistorySearchBox.Text = st.SecondarySearchQuery;
        if (!string.IsNullOrEmpty(st.SelectedInstanceId))
        {
            var match = panel.AllInstances.FirstOrDefault(i => i.Data.Id == st.SelectedInstanceId);
            if (match is not null)
            {
                SyncInstanceSwitcher();
                ExtInstanceSwitcher.SelectedItem = match;
            }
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
        // Mantém operações de extensão ativas em segundo plano ao trocar de página.
    }

    public void ApplyResponsiveLayout(double centralWidth, double centralHeight)
    {
        ExtensionsRootGrid.Height = Math.Max(560, centralHeight);
    }

    public void CancelActiveOperation() => activeCts?.Cancel();

    private void SyncInstanceSwitcher()
    {
        ExtInstanceSwitcher.ItemsSource = panel.AllInstances;
        var current = ExtInstanceSwitcher.SelectedItem as InstanceViewModel
            ?? panel.Selected
            ?? panel.AllInstances.FirstOrDefault();
        ExtInstanceSwitcher.SelectedItem = current;
    }

    private InstanceViewModel? TargetRconInstance =>
        (ExtInstanceSwitcher.SelectedItem as InstanceViewModel)
        ?? panel.Selected
        ?? panel.AllInstances.FirstOrDefault();

    private Window? OwnerWindow => Window.GetWindow(this);

    public async Task RefreshAllAsync()
    {
        if (disposed || lifetimeCts.IsCancellationRequested) return;
        var installation = resolveInstallation();
        var serverStates = (lastMetaVersionLines is null && lastMetaListLines is null && lastCssPluginsLines is null)
            ? null
            : PluginManagerService.ParseServerLoadStates(lastMetaVersionLines, lastMetaListLines, lastCssPluginsLines);

        frameworkStatuses = await frameworkService.InspectAsync(installation, latestReleases, serverStates, lifetimeCts.Token);
        if (disposed || lifetimeCts.IsCancellationRequested) return;
        FrameworksList.ItemsSource = frameworkStatuses.Select(s => new FrameworkCardItem(s)).ToArray();

        var scanned = await pluginService.ScanPluginsAsync(installation, frameworkStatuses, lastMetaListLines, lastCssPluginsLines, lifetimeCts.Token);
        allPlugins = autoUpdateService is not null ? autoUpdateService.AnnotatePlugins(scanned) : scanned;
        if (disposed || lifetimeCts.IsCancellationRequested) return;
        RefreshSummaryHeader();
        ApplyPluginFilter();

        allHistory = installation is not null
            ? await historyStore.LoadAsync(installation.Root, lifetimeCts.Token)
            : [];
        if (!disposed && !lifetimeCts.IsCancellationRequested)
            ApplyHistoryFilter();
    }

    private void RefreshSummaryHeader()
    {
        int total = allPlugins.Count;
        int upToDate = allPlugins.Count(p => !p.HasUpdateAvailable && !p.IsQuarantined && !p.HasMissingDependency && p.ServerLoadState != PluginServerLoadState.FailedToLoad);
        int available = allPlugins.Count(p => p.HasUpdateAvailable);
        int autoCount = allPlugins.Count(p => p.UpdatePolicy == PluginUpdatePolicy.Automatic);

        var snap = autoUpdateService?.GetSnapshot();
        int pending = snap?.Queue.Count(q => !q.State.IsTerminal()) ?? 0;
        int failures = (snap?.Quarantine.Count(q => !q.ManuallyReauthorized) ?? 0)
            + (snap?.Queue.Count(q => q.State is PluginUpdateQueueState.Failed or PluginUpdateQueueState.Quarantined) ?? 0);

        SummaryTotalText.Text = $"Total: {total}";
        SummaryUpToDateText.Text = $"Atualizados: {upToDate}";
        SummaryAvailableText.Text = $"Disponíveis: {available}";
        SummaryAutoText.Text = $"Auto-update: {autoCount}";
        SummaryPendingText.Text = $"Pendentes: {pending}";
        SummaryFailuresText.Text = $"Falhas/Quar.: {failures}";

        if (snap is not null)
        {
            NextCheckText.Text = snap.Settings.NextCheckUtc.HasValue
                ? $"Próx.: {snap.Settings.NextCheckUtc.Value.LocalDateTime:g}"
                : "Próx.: —";

            syncingIntervalCombo = true;
            try
            {
                for (int i = 0; i < CheckIntervalCombo.Items.Count; i++)
                {
                    if (CheckIntervalCombo.Items[i] is ComboBoxItem ci &&
                        int.TryParse(ci.Tag?.ToString(), out int mins) &&
                        mins == snap.Settings.CheckIntervalMinutes)
                    {
                        CheckIntervalCombo.SelectedIndex = i;
                        break;
                    }
                }
            }
            finally { syncingIntervalCombo = false; }

            if (!string.IsNullOrWhiteSpace(snap.Settings.PriorityAlert))
                OperationStatusText.Text = $"ALERTA: {snap.Settings.PriorityAlert}";
        }

        OpenQueueBtn.IsEnabled = autoUpdateService is not null;
        CheckIntervalCombo.IsEnabled = autoUpdateService is not null;
    }

    private void ApplyPluginFilter()
    {
        if (PluginSearchBox is null || PluginFilterBox is null || PluginsList is null) return;
        string q = PluginSearchBox.Text.Trim();
        int filter = PluginFilterBox.SelectedIndex;
        var filtered = allPlugins.Where(p =>
        {
            bool matchFilter = filter switch
            {
                1 => p.IsEnabled,
                2 => !p.IsEnabled,
                3 => p.HasUpdateAvailable || p.ActiveQueueState is PluginUpdateQueueState.Available or PluginUpdateQueueState.AwaitingMaintenance,
                4 => p.HasMissingDependency,
                5 => p.IsQuarantined || p.IsIncompatible || p.ServerLoadState == PluginServerLoadState.FailedToLoad,
                _ => true
            };
            bool matchQuery = q.Length == 0
                || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || p.Author.Contains(q, StringComparison.OrdinalIgnoreCase)
                || p.Description.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (p.GitHubRepository?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || p.DisplayVersion.Contains(q, StringComparison.OrdinalIgnoreCase);
            return matchFilter && matchQuery;
        }).Select(p => new PluginCardItem(p)).ToArray();

        PluginsList.ItemsSource = filtered;
        PluginCountText.Text = $"{filtered.Length} de {allPlugins.Count} plugin(s)";
    }

    private void ApplyHistoryFilter()
    {
        if (HistorySearchBox is null || HistoryList is null) return;
        string q = HistorySearchBox.Text.Trim();
        var filtered = allHistory.AsEnumerable().Reverse()
            .Where(h => q.Length == 0
                || h.Operation.Contains(q, StringComparison.OrdinalIgnoreCase)
                || h.Target.Contains(q, StringComparison.OrdinalIgnoreCase)
                || h.Message.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(h => $"[{h.TimestampUtc.LocalDateTime:g}] {h.Status} · {h.Operation} ({h.Target}) — {h.Message}")
            .ToArray();
        HistoryList.ItemsSource = filtered;
    }

    private void OnPluginFilterChanged(object sender, EventArgs e)
    {
        if (IsLoaded) ApplyPluginFilter();
    }

    private void OnHistoryFilterChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) ApplyHistoryFilter();
    }

    private async void CheckIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncingIntervalCombo || !IsLoaded || autoUpdateService is null) return;
        if (CheckIntervalCombo.SelectedItem is ComboBoxItem ci &&
            int.TryParse(ci.Tag?.ToString(), out int minutes))
        {
            var cur = autoUpdateService.GetSnapshot().Settings;
            await autoUpdateService.UpdateSettingsAsync(minutes, cur.OnlyUpdateWhenEmptyOrStopped);
            RefreshSummaryHeader();
        }
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAllAsync();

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
            MessageBox.Show(OwnerWindow, "Existem instâncias ativas. Pare todas as instâncias antes de alterar frameworks ou plugins na base partilhada.", "Servidores em execução", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        return installation;
    }

    private async Task RunBusyAsync(Func<CancellationToken, Task> work)
    {
        if (activeCts is not null)
        {
            MessageBox.Show(OwnerWindow, "Já existe uma operação em curso.", "Operação em curso", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        activeCts = new CancellationTokenSource();
        CheckReleasesBtn.IsEnabled = ImportSmartBtn.IsEnabled = ImportZipBtn.IsEnabled = ImportGitHubBtn.IsEnabled = CheckUpdatesAllBtn.IsEnabled = BatchUpdateBtn.IsEnabled = false;
        CancelExtOpBtn.IsEnabled = true;
        ExtProgressBar.IsIndeterminate = true;

        try
        {
            await work(activeCts.Token);
            onExtensionsChanged();
            await RefreshAllAsync();
        }
        catch (OperationCanceledException)
        {
            if (!disposed) OperationStatusText.Text = "Operação cancelada.";
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or HttpRequestException or ArgumentException)
        {
            if (!disposed)
            {
                OperationStatusText.Text = ex.Message;
                await RefreshAllAsync();
                MessageBox.Show(OwnerWindow, ex.Message, "Extensões", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            activeCts?.Dispose();
            activeCts = null;
            if (!disposed)
            {
                ExtProgressBar.IsIndeterminate = false;
                ExtProgressBar.Value = 0;
                CheckReleasesBtn.IsEnabled = ImportSmartBtn.IsEnabled = ImportZipBtn.IsEnabled = ImportGitHubBtn.IsEnabled = CheckUpdatesAllBtn.IsEnabled = BatchUpdateBtn.IsEnabled = true;
                CancelExtOpBtn.IsEnabled = false;
            }
            ActiveOperationCompleted?.Invoke();
        }
    }

    private void CancelOpClick(object sender, RoutedEventArgs e) => activeCts?.Cancel();

    private async void CheckReleasesClick(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async token =>
        {
            OperationStatusText.Text = "A consultar versões oficiais no GitHub…";
            latestReleases = await frameworkService.FetchLatestReleasesAsync(token);
            OperationStatusText.Text = $"Consultadas {latestReleases.Count} fonte(s) oficiais.";
        });
    }

    private async void InstallFrameworkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FrameworkCardItem card }) return;
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        await RunBusyAsync(async token =>
        {
            if (!latestReleases.TryGetValue(card.Status.Kind, out var release))
            {
                OperationStatusText.Text = "A consultar release oficial…";
                latestReleases = await frameworkService.FetchLatestReleasesAsync(token);
                if (!latestReleases.TryGetValue(card.Status.Kind, out release))
                    throw new InvalidDataException($"Nenhum release Windows compatível encontrado para {card.Status.DisplayName}.");
            }

            if (MessageBox.Show(OwnerWindow, $"Instalar/atualizar {card.Status.DisplayName} ({release.Version}) na base partilhada V2?\nOrigem: {release.DownloadUrl}", "Confirmar instalação", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            if (createRecoveryPoint is not null)
            {
                OperationStatusText.Text = "A criar ponto de recuperação antes de alterar framework…";
                await createRecoveryPoint($"Pré-{card.Status.DisplayName}", BackupComponents.Extensions | BackupComponents.Instances);
            }

            var progress = new Progress<string>(msg => { if (!disposed) Dispatcher.InvokeAsync(() => OperationStatusText.Text = msg); });
            await Task.Run(() => frameworkService.InstallOrUpdateAsync(installation, release, progress, token), token);
            if (!disposed) OperationStatusText.Text = $"{card.Status.DisplayName} {release.Version} concluído.";
        });
    }

    private async void UninstallFrameworkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FrameworkCardItem card }) return;
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        if (MessageBox.Show(OwnerWindow, $"Desinstalar {card.Status.DisplayName} da base partilhada V2? Será criado um backup automático.", "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync(async token =>
        {
            await frameworkService.UninstallAsync(installation, card.Status.Kind, token);
            OperationStatusText.Text = $"{card.Status.DisplayName} removido.";
        });
    }

    private void OpenFrameworkPageClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FrameworkCardItem card }) return;
        if (Uri.TryCreate(card.Status.OfficialUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private async void OpenSmartImportClick(object sender, RoutedEventArgs e) =>
        await LaunchSmartImportAsync(null, autoAnalyze: false);

    private async void ImportGitHubClick(object sender, RoutedEventArgs e) =>
        await LaunchSmartImportAsync(GitHubRepoBox.Text.Trim(), autoAnalyze: !string.IsNullOrWhiteSpace(GitHubRepoBox.Text));

    private async Task LaunchSmartImportAsync(string? initialSource, bool autoAnalyze)
    {
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        var dialog = new PluginImportDialog(
            OwnerWindow,
            pluginService,
            () => frameworkStatuses,
            async token =>
            {
                var statuses = await frameworkService.InspectAsync(installation, latestReleases, null, token);
                var mm = statuses.FirstOrDefault(f => f.Kind == FrameworkKind.MetamodSource);
                var css = statuses.FirstOrDefault(f => f.Kind == FrameworkKind.CounterStrikeSharp);

                if (mm is not null && mm.IsInstalled && !mm.GameInfoConfigured)
                {
                    string giPath = Path.Combine(installation.BaseDirectory, "game", "csgo", "gameinfo.gi");
                    FrameworkManagerService.EnsureGameInfoConfigured(giPath);
                    await historyStore.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                        DateTimeOffset.UtcNow, "Reparação", "gameinfo.gi", "Concluída",
                        "Linha 'Game csgo/addons/metamod' restaurada automaticamente."), token);
                    statuses = await frameworkService.InspectAsync(installation, latestReleases, null, token);
                    mm = statuses.FirstOrDefault(f => f.Kind == FrameworkKind.MetamodSource);
                }

                if ((mm is null || !mm.IsInstalled) || (css is null || !css.IsInstalled))
                {
                    var rels = await frameworkService.FetchLatestReleasesAsync(token);
                    latestReleases = rels;
                    if ((mm is null || !mm.IsInstalled) && rels.TryGetValue(FrameworkKind.MetamodSource, out var mmRel))
                        await frameworkService.InstallOrUpdateAsync(installation, mmRel, null, token);
                    if ((css is null || !css.IsInstalled) && rels.TryGetValue(FrameworkKind.CounterStrikeSharp, out var cssRel))
                        await frameworkService.InstallOrUpdateAsync(installation, cssRel, null, token);
                }

                await RefreshAllAsync();
                return frameworkStatuses;
            },
            initialSource,
            autoAnalyze);

        if (dialog.ShowDialog() != true || dialog.AcceptedInspection is not { } inspection)
            return;

        if (MessageBox.Show(OwnerWindow,
                $"Aviso de segurança: plugins executam código de terceiros dentro do servidor CS2.\nNenhum script ou código-fonte será compilado/executado pelo gestor.\n\nConfirmar instalação de '{inspection.ProjectName ?? inspection.Source.NormalizedSource}' ({dialog.SelectedRelease?.NormalizedVersion ?? "ZIP local"})?",
                "Código de terceiros", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        var chosenRelease = dialog.SelectedRelease;
        var chosenAsset = dialog.SelectedAsset;
        var chosenPolicy = dialog.SelectedUpdatePolicy;
        bool allowPrereleases = dialog.IncludePrereleases;

        await RunBusyAsync(async token =>
        {
            OperationStatusText.Text = "A criar ponto de recuperação e validar pacote…";
            if (createRecoveryPoint is not null)
                await createRecoveryPoint("Pré-plugin-Import", BackupComponents.Extensions);

            var installed = await Task.Run(() => pluginService.InstallFromInspectionAsync(
                installation,
                inspection,
                chosenRelease,
                chosenAsset,
                chosenPolicy,
                allowPrereleases,
                token), token);

            OperationStatusText.Text = $"Plugin '{installed.Name}' (v{installed.DisplayVersion}) instalado na base partilhada.";
        });
    }

    private async void ImportZipClick(object sender, RoutedEventArgs e)
    {
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        var dialog = new OpenFileDialog
        {
            Title = "Importar plugin ZIP",
            Filter = "Arquivos ZIP (*.zip)|*.zip",
            AddToRecent = false
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;

        if (MessageBox.Show(OwnerWindow,
                $"Aviso de segurança: plugins executam código de terceiros dentro do servidor CS2.\nNenhum script será executado pelo gestor.\n\nConfirmar importação de '{Path.GetFileName(dialog.FileName)}'?",
                "Código de terceiros", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync(async token =>
        {
            OperationStatusText.Text = "A criar ponto de recuperação e validar plugin ZIP…";
            if (createRecoveryPoint is not null)
                await createRecoveryPoint("Pré-plugin-ZIP", BackupComponents.Extensions);
            var installed = await Task.Run(() => pluginService.ImportFromZipAsync(installation, dialog.FileName, token: token), token);
            OperationStatusText.Text = $"Plugin '{installed.Name}' (v{installed.DisplayVersion}) instalado na base partilhada.";
        });
    }

    private async void CheckAllPluginUpdatesClick(object sender, RoutedEventArgs e)
    {
        var installation = resolveInstallation();
        if (installation is null) return;

        await RunBusyAsync(async token =>
        {
            if (autoUpdateService is not null)
            {
                OperationStatusText.Text = "A verificar atualizações de todos os plugins GitHub…";
                await Task.Run(() => autoUpdateService.CheckAllPluginsAsync(isScheduled: false, token), token);
                OperationStatusText.Text = autoUpdateService.GetSnapshot().Settings.LastCheckSummary ?? "Verificação concluída.";
                return;
            }

            var linked = allPlugins.Where(p => !string.IsNullOrWhiteSpace(p.GitHubRepository)).ToArray();
            int updatesFound = 0;
            foreach (var p in linked)
            {
                token.ThrowIfCancellationRequested();
                var res = await Task.Run(() => pluginService.CheckPluginUpdateAsync(installation, p, frameworkStatuses, token), token);
                if (res.HasUpdateAvailable) updatesFound++;
            }
            OperationStatusText.Text = $"Verificados {linked.Length} plugin(s): {updatesFound} atualização(ões) disponível(eis).";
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
            OperationStatusText.Text = "Nenhuma atualização elegível na fila. Use 'Verificar atualizações' primeiro.";
            return;
        }

        if (MessageBox.Show(OwnerWindow,
                $"Aplicar em lote {pendingIds.Length} atualização(ões) pendente(s)? As instâncias ativas na base partilhada serão paradas uma única vez para atualização agrupada, backup, reinício e confirmação RCON.",
                "Atualização agrupada de plugins", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync(async token =>
        {
            OperationStatusText.Text = $"A aplicar lote de {pendingIds.Length} atualização(ões) com validação RCON…";
            var results = await Task.Run(() => autoUpdateService.ApplyBatchAsync(pendingIds, forceManualApply: true, token), token);
            int ok = results.Count(r => !r.RollbackTriggered && r.FailureReason is null);
            OperationStatusText.Text = $"Lote concluído: {ok}/{results.Count} atualizada(s) com sucesso.";
        });
    }

    private async void OpenUpdateQueueClick(object sender, RoutedEventArgs e)
    {
        if (autoUpdateService is null) return;
        var dlg = new PluginUpdateQueueDialog(OwnerWindow, autoUpdateService, async _ =>
        {
            onExtensionsChanged();
            await RefreshAllAsync();
        });
        dlg.ShowDialog();
        await RefreshAllAsync();
    }

    private async void UpdateSinglePluginClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PluginCardItem card }) return;
        await ExecuteUpdatePluginAsync(card.Plugin);
    }

    private async Task ExecuteUpdatePluginAsync(InstalledPluginInfo plugin)
    {
        var installation = resolveInstallation();
        if (installation is null) return;

        if (autoUpdateService is not null && !string.IsNullOrWhiteSpace(plugin.GitHubRepository))
        {
            await RunBusyAsync(async token =>
            {
                OperationStatusText.Text = $"A preparar atualização segura de '{plugin.Name}'…";
                var inspection = await Task.Run(() => pluginService.InspectSourceAsync(plugin.GitHubRepository!, plugin.IncludePrereleases, token), token);
                if (!inspection.IsCompatible || inspection.SelectedRelease is null)
                    throw new InvalidDataException(inspection.CompatibilityReason);

                var qItem = await Task.Run(() => autoUpdateService.EnqueueUpdateAsync(plugin, inspection, PluginUpdateOrigin.Manual, token), token);
                if (hasActiveInstances() && MessageBox.Show(OwnerWindow,
                        $"Aplicar '{plugin.Name}' (v{plugin.DisplayVersion} → v{qItem.TargetVersion})? As instâncias ativas na base serão paradas, atualizadas, reiniciadas e validadas por RCON.",
                        "Confirmar atualização", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    OperationStatusText.Text = $"Atualização v{qItem.TargetVersion} mantida na fila.";
                    return;
                }

                var res = await Task.Run(() => autoUpdateService.ApplyBatchAsync([qItem.Id], forceManualApply: true, token), token);
                var last = res.LastOrDefault();
                OperationStatusText.Text = last is null
                    ? $"Atualização de '{plugin.Name}' em fila."
                    : last.RollbackTriggered
                        ? $"'{plugin.Name}' falhou na validação pós-atualização e foi revertida ({last.RollbackResult})."
                        : $"Plugin '{plugin.Name}' atualizado para v{last.TargetVersion} ({last.Result}).";
            });
            return;
        }

        if (RequireInstallationAndStopped() is null) return;
        await RunBusyAsync(async token =>
        {
            if (createRecoveryPoint is not null)
                await createRecoveryPoint($"Pré-update-{plugin.Name}", BackupComponents.Extensions);

            var updated = await Task.Run(() => pluginService.UpdatePluginAsync(installation, plugin, frameworkStatuses, token), token);
            OperationStatusText.Text = $"Plugin '{updated.Name}' atualizado para v{updated.DisplayVersion}.";
        });
    }

    private async void TogglePluginClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PluginCardItem card }) return;
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        bool targetEnable = !card.Plugin.IsEnabled;
        await RunBusyAsync(async token =>
        {
            await pluginService.SetPluginEnabledAsync(installation, card.Plugin, targetEnable, token);
            OperationStatusText.Text = $"Plugin '{card.Plugin.Name}' {(targetEnable ? "ativado" : "desativado")} na base partilhada.";
        });
    }

    private void OpenPluginMoreMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PluginCardItem card } btn) return;

        var menu = new ContextMenu { PlacementTarget = btn };
        if (TryFindResource(typeof(ContextMenu)) is Style cmStyle) menu.Style = cmStyle;

        var checkItem = new MenuItem { Header = "Verificar atualização", IsEnabled = card.HasRepository };
        checkItem.Click += async (_, _) => await CheckSinglePluginInternalAsync(card.Plugin);

        bool isAuto = card.Plugin.UpdatePolicy == PluginUpdatePolicy.Automatic;
        var toggleAutoItem = new MenuItem
        {
            Header = isAuto ? "Desativar atualização automática" : "Ativar atualização automática",
            IsEnabled = card.HasRepository
        };
        toggleAutoItem.Click += async (_, _) =>
        {
            var inst = resolveInstallation();
            if (inst is null) return;
            var nextPolicy = isAuto ? PluginUpdatePolicy.Manual : PluginUpdatePolicy.Automatic;
            await RunBusyAsync(async token =>
            {
                await pluginService.SetPluginUpdateSettingsAsync(inst, card.Plugin, nextPolicy, card.Plugin.IncludePrereleases, token);
                OperationStatusText.Text = $"'{card.Plugin.Name}': atualização automática {(nextPolicy == PluginUpdatePolicy.Automatic ? "ativada" : "desativada")}.";
            });
        };

        var pinItem = new MenuItem { Header = $"Fixar versão atual (v{card.Plugin.DisplayVersion})" };
        pinItem.Click += async (_, _) =>
        {
            var inst = resolveInstallation();
            if (inst is null) return;
            await RunBusyAsync(async token =>
            {
                await pluginService.SetPluginUpdateSettingsAsync(inst, card.Plugin, PluginUpdatePolicy.Pinned, card.Plugin.IncludePrereleases, card.Plugin.DisplayVersion, token);
                OperationStatusText.Text = $"'{card.Plugin.Name}' fixado em v{card.Plugin.DisplayVersion}.";
            });
        };

        var cancelQueueItem = new MenuItem
        {
            Header = "Cancelar atualização pendente",
            IsEnabled = card.Plugin.ActiveQueueState is { } qs && !qs.IsTerminal() && autoUpdateService is not null
        };
        cancelQueueItem.Click += async (_, _) =>
        {
            if (autoUpdateService is null) return;
            var q = autoUpdateService.GetSnapshot().Queue.LastOrDefault(x => x.PluginId.Equals(card.Plugin.Id, StringComparison.OrdinalIgnoreCase) && !x.State.IsTerminal());
            if (q is not null)
            {
                await autoUpdateService.CancelQueueItemAsync(q.Id);
                await RefreshAllAsync();
                OperationStatusText.Text = $"Atualização pendente de '{card.Plugin.Name}' cancelada.";
            }
        };

        var repoItem = new MenuItem { Header = card.HasRepository ? "Abrir repositório GitHub" : "Associar repositório GitHub…" };
        repoItem.Click += async (_, _) =>
        {
            if (card.HasRepository)
            {
                string url = card.Plugin.OfficialRepoUrl ?? $"https://github.com/{card.Plugin.GitHubRepository}";
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                    Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            else
            {
                await OpenVersionHistoryDialogAsync(card.Plugin);
            }
        };

        var folderItem = new MenuItem { Header = "Abrir pasta" };
        folderItem.Click += (_, _) =>
        {
            if (Directory.Exists(card.Plugin.DirectoryPath))
                Process.Start(new ProcessStartInfo("explorer.exe", card.Plugin.DirectoryPath) { UseShellExecute = true });
        };

        var historyItem = new MenuItem { Header = "Histórico de versões e detalhes…" };
        historyItem.Click += async (_, _) => await OpenVersionHistoryDialogAsync(card.Plugin);

        var latestBackup = card.Plugin.VersionHistory?.LastOrDefault(v => !string.IsNullOrWhiteSpace(v.BackupDirectory) && Directory.Exists(v.BackupDirectory));
        var restoreItem = new MenuItem
        {
            Header = latestBackup is not null ? $"Restaurar versão anterior (v{latestBackup.ReleaseVersion})" : "Restaurar versão anterior (indisponível)",
            IsEnabled = latestBackup is not null
        };
        restoreItem.Click += async (_, _) =>
        {
            if (latestBackup is null) return;
            await RestorePluginVersionAsync(card.Plugin, latestBackup);
        };

        var removeItem = new MenuItem { Header = "Remover plugin" };
        removeItem.Click += async (_, _) => await RemovePluginInternalAsync(card.Plugin);

        menu.Items.Add(checkItem);
        menu.Items.Add(toggleAutoItem);
        menu.Items.Add(pinItem);
        menu.Items.Add(cancelQueueItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(historyItem);
        menu.Items.Add(restoreItem);
        menu.Items.Add(repoItem);
        menu.Items.Add(folderItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(removeItem);
        menu.IsOpen = true;
    }

    private async Task CheckSinglePluginInternalAsync(InstalledPluginInfo plugin)
    {
        var installation = resolveInstallation();
        if (installation is null) return;

        await RunBusyAsync(async token =>
        {
            OperationStatusText.Text = $"A verificar atualizações para '{plugin.Name}'…";
            var updated = await Task.Run(() => pluginService.CheckPluginUpdateAsync(installation, plugin, frameworkStatuses, token), token);
            OperationStatusText.Text = updated.HasUpdateAvailable
                ? $"Nova versão disponível para '{updated.Name}': v{updated.LatestAvailableVersion} (instalada: v{updated.DisplayVersion})."
                : $"'{updated.Name}' está atualizado (v{updated.DisplayVersion}).";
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
            await RunBusyAsync(async token =>
            {
                OperationStatusText.Text = $"A associar '{dialog.AssociatedRepositoryInput}' a '{plugin.Name}'…";
                await Task.Run(() => pluginService.AssociateRepositoryAsync(installation, plugin, dialog.AssociatedRepositoryInput, frameworkStatuses, token), token);
                OperationStatusText.Text = $"Repositório associado a '{plugin.Name}'.";
            });
            return;
        }

        if (dialog.UpdatedPolicy is { } newPolicy)
        {
            await RunBusyAsync(async token =>
            {
                await pluginService.SetPluginUpdateSettingsAsync(installation, plugin, newPolicy, dialog.UpdatedIncludePrereleases, dialog.UpdatedPinnedVersion, token);
                OperationStatusText.Text = $"Preferência de atualização de '{plugin.Name}' guardada.";
            });
            return;
        }

        if (dialog.RestoreRequestedVersion is { } entry)
            await RestorePluginVersionAsync(plugin, entry);
    }

    private async Task RestorePluginVersionAsync(InstalledPluginInfo plugin, PluginVersionHistoryEntry entry)
    {
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        if (MessageBox.Show(OwnerWindow,
                $"Restaurar a versão anterior '{entry.ReleaseVersion}' de '{plugin.Name}' a partir do backup preservado?",
                "Restaurar versão", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync(async token =>
        {
            var restored = await Task.Run(() => pluginService.RestorePreviousVersionAsync(installation, plugin, entry, frameworkStatuses, token), token);
            OperationStatusText.Text = $"Plugin '{restored.Name}' restaurado para v{restored.DisplayVersion}.";
        });
    }

    private async Task RemovePluginInternalAsync(InstalledPluginInfo plugin)
    {
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        if (MessageBox.Show(OwnerWindow, $"Remover o plugin '{plugin.Name}' da base partilhada V2? Um backup será guardado.", "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync(async token =>
        {
            await pluginService.RemovePluginAsync(installation, plugin, token);
            OperationStatusText.Text = $"Plugin '{plugin.Name}' removido.";
        });
    }

    private async void CheckServerPluginsClick(object sender, RoutedEventArgs e)
    {
        var selectedInstance = TargetRconInstance;
        if (selectedInstance is null || rconService is null || !selectedInstance.IsProfileMode || !selectedInstance.IsRconAvailable)
        {
            MessageBox.Show(OwnerWindow, "Selecione uma instância ativa no Perfil V2 para confirmar frameworks e plugins carregados via RCON.", "Instância inativa", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            OperationStatusText.Text = $"A consultar frameworks e plugins carregados em '{selectedInstance.Data.Name}' via RCON…";
            lastMetaVersionLines = await rconService.SendCommandAsync(selectedInstance.Data.Id, selectedInstance.Data.Port, "meta version");
            lastMetaListLines = await rconService.SendCommandAsync(selectedInstance.Data.Id, selectedInstance.Data.Port, "meta list");
            try
            {
                lastCssPluginsLines = await rconService.SendCommandAsync(selectedInstance.Data.Id, selectedInstance.Data.Port, "css_plugins list");
            }
            catch
            {
                lastCssPluginsLines = [];
            }

            await RefreshAllAsync();
            OperationStatusText.Text = $"Estado de carregamento atualizado a partir de '{selectedInstance.Data.Name}'.";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            OperationStatusText.Text = ex.Message;
            MessageBox.Show(OwnerWindow, ex.Message, "Consulta RCON", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenConfigEditorClick(object sender, RoutedEventArgs e) => OpenConfigEditorFor(null);

    private void EditSinglePluginConfigClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PluginCardItem card }) return;
        OpenConfigEditorFor(card.Plugin.Name);
    }

    private void OpenConfigEditorFor(string? pluginFilter)
    {
        var installation = resolveInstallation();
        if (installation is null)
        {
            MessageBox.Show(OwnerWindow, "Configure primeiro a instalação V2 em 'Base CS2'.", "Base V2 não configurada", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var configs = configService.DiscoverConfigs(installation, pluginFilter);
        if (configs.Count == 0 && !string.IsNullOrEmpty(pluginFilter))
            configs = configService.DiscoverConfigs(installation, null);

        new PluginConfigEditorWindow(installation, configService, configs, hasActiveInstances()) { Owner = OwnerWindow }.ShowDialog();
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
        FrameworksList.ItemsSource = null;
        PluginsList.ItemsSource = null;
        HistoryList.ItemsSource = null;
        latestReleases.Clear();
        frameworkStatuses = [];
        allPlugins = [];
        allHistory = [];
        lastMetaVersionLines = null;
        lastMetaListLines = null;
        lastCssPluginsLines = null;
        ActiveOperationCompleted = null;
    }
}
