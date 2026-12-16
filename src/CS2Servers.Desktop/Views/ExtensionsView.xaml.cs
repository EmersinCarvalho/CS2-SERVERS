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

    public sealed class PluginCardItem(InstalledPluginInfo plugin)
    {
        public InstalledPluginInfo Plugin { get; } = plugin;
        public string ToggleLabel => Plugin.IsEnabled ? "Desativar" : "Ativar";
        public string WarningOrDetail => !string.IsNullOrWhiteSpace(Plugin.CompatibilityWarning)
            ? $"Aviso: {Plugin.CompatibilityWarning}"
            : Plugin.ServerLoadDetail;
    }

    public ExtensionsView(
        PanelViewModel panel,
        Func<Installation?> resolveInstallation,
        RconService? rconService,
        Func<HttpClient?> resolveHttp,
        Func<bool> hasActiveInstances,
        Func<string, BackupComponents, Task>? createRecoveryPoint,
        Action onExtensionsChanged)
    {
        InitializeComponent();
        this.panel = panel;
        this.resolveInstallation = resolveInstallation;
        this.rconService = rconService;
        this.hasActiveInstances = hasActiveInstances;
        this.createRecoveryPoint = createRecoveryPoint;
        this.onExtensionsChanged = onExtensionsChanged;

        var http = resolveHttp() ?? FrameworkManagerService.CreateDefaultHttpClient();
        frameworkService = new FrameworkManagerService(http, historyStore);
        pluginService = new PluginManagerService(http, historyStore);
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

        allPlugins = await pluginService.ScanPluginsAsync(installation, frameworkStatuses, lastMetaListLines, lastCssPluginsLines, lifetimeCts.Token);
        if (disposed || lifetimeCts.IsCancellationRequested) return;
        ApplyPluginFilter();

        allHistory = installation is not null
            ? await historyStore.LoadAsync(installation.Root, lifetimeCts.Token)
            : [];
        if (!disposed && !lifetimeCts.IsCancellationRequested)
            ApplyHistoryFilter();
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
                3 => p.HasMissingDependency,
                _ => true
            };
            bool matchQuery = q.Length == 0
                || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                || p.Author.Contains(q, StringComparison.OrdinalIgnoreCase)
                || p.Description.Contains(q, StringComparison.OrdinalIgnoreCase);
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
        CheckReleasesBtn.IsEnabled = ImportZipBtn.IsEnabled = ImportGitHubBtn.IsEnabled = false;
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
                CheckReleasesBtn.IsEnabled = ImportZipBtn.IsEnabled = ImportGitHubBtn.IsEnabled = true;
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
            OperationStatusText.Text = $"Plugin '{installed.Name}' instalado na base partilhada.";
        });
    }

    private async void ImportGitHubClick(object sender, RoutedEventArgs e)
    {
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        string repo = GitHubRepoBox.Text.Trim();
        if (MessageBox.Show(OwnerWindow,
                $"Aviso de segurança: plugins de repositórios externos executam código de terceiros dentro do servidor CS2.\n\nConfirmar transferência e importação do release mais recente de '{repo}'?",
                "Código de terceiros", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync(async token =>
        {
            OperationStatusText.Text = $"A criar ponto de recuperação e transferir release de {repo}…";
            if (createRecoveryPoint is not null)
                await createRecoveryPoint("Pré-plugin-GitHub", BackupComponents.Extensions);
            var installed = await Task.Run(() => pluginService.ImportFromGitHubReleaseAsync(installation, repo, token), token);
            OperationStatusText.Text = $"Plugin '{installed.Name}' ({installed.Version}) importado.";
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

    private async void RemovePluginClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PluginCardItem card }) return;
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        if (MessageBox.Show(OwnerWindow, $"Remover o plugin '{card.Plugin.Name}' da base partilhada V2? Um backup será guardado.", "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync(async token =>
        {
            await pluginService.RemovePluginAsync(installation, card.Plugin, token);
            OperationStatusText.Text = $"Plugin '{card.Plugin.Name}' removido.";
        });
    }

    private void OpenPluginFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PluginCardItem card }) return;
        if (Directory.Exists(card.Plugin.DirectoryPath))
            Process.Start(new ProcessStartInfo("explorer.exe", card.Plugin.DirectoryPath) { UseShellExecute = true });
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
