using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.ViewModels;
using Microsoft.Win32;

namespace CS2Servers.Desktop;

public partial class ExtensionsWindow : Window
{
    private static readonly HttpClient SharedExtensionsHttp = FrameworkManagerService.CreateDefaultHttpClient();

    private readonly Func<Installation?> resolveInstallation;
    private readonly InstanceViewModel? selectedInstance;
    private readonly RconService? rconService;
    private readonly Func<bool> hasActiveInstances;
    private readonly Func<string, BackupComponents, Task>? createRecoveryPoint;

    private readonly ExtensionHistoryStore historyStore = new();
    private readonly FrameworkManagerService frameworkService;
    private readonly PluginManagerService pluginService;
    private readonly PluginConfigService configService = new();

    private Dictionary<FrameworkKind, FrameworkReleaseInfo> latestReleases = new();
    private IReadOnlyList<FrameworkStatus> frameworkStatuses = [];
    private IReadOnlyList<InstalledPluginInfo> allPlugins = [];
    private IReadOnlyList<string>? lastMetaVersionLines;
    private IReadOnlyList<string>? lastMetaListLines;
    private IReadOnlyList<string>? lastCssPluginsLines;
    private CancellationTokenSource? activeCts;

    public sealed class FrameworkCardItem(FrameworkStatus status)
    {
        public FrameworkStatus Status { get; } = status;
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

    public ExtensionsWindow(
        Func<Installation?> resolveInstallation,
        InstanceViewModel? selectedInstance,
        RconService? rconService,
        Func<bool> hasActiveInstances,
        Func<string, BackupComponents, Task>? createRecoveryPoint = null)
    {
        InitializeComponent();
        this.resolveInstallation = resolveInstallation;
        this.selectedInstance = selectedInstance;
        this.rconService = rconService;
        this.hasActiveInstances = hasActiveInstances;
        this.createRecoveryPoint = createRecoveryPoint;

        frameworkService = new FrameworkManagerService(SharedExtensionsHttp, historyStore);
        pluginService = new PluginManagerService(SharedExtensionsHttp, historyStore);

        Loaded += async (_, _) => await RefreshAllAsync();
        Closing += (_, args) =>
        {
            if (activeCts is not null)
            {
                activeCts.Cancel();
                args.Cancel = true;
                OperationStatusText.Text = "A cancelar operação em curso. Aguarde…";
            }
        };
        Closed += (_, _) =>
        {
            FrameworksList.ItemsSource = null;
            PluginsList.ItemsSource = null;
            HistoryList.ItemsSource = null;
            latestReleases.Clear();
            frameworkStatuses = [];
            allPlugins = [];
            lastMetaVersionLines = null;
            lastMetaListLines = null;
            lastCssPluginsLines = null;
        };
    }

    private async Task RefreshAllAsync()
    {
        var installation = resolveInstallation();
        var serverStates = (lastMetaVersionLines is null && lastMetaListLines is null && lastCssPluginsLines is null)
            ? null
            : PluginManagerService.ParseServerLoadStates(lastMetaVersionLines, lastMetaListLines, lastCssPluginsLines);
        frameworkStatuses = await frameworkService.InspectAsync(installation, latestReleases, serverStates);
        FrameworksList.ItemsSource = frameworkStatuses.Select(s => new FrameworkCardItem(s)).ToArray();

        allPlugins = await pluginService.ScanPluginsAsync(installation, frameworkStatuses, lastMetaListLines, lastCssPluginsLines);
        ApplyPluginFilter();

        if (installation is not null)
        {
            var hist = await historyStore.LoadAsync(installation.Root);
            HistoryList.ItemsSource = hist.Reverse()
                .Select(h => $"[{h.TimestampUtc.LocalDateTime:g}] {h.Status} · {h.Operation} ({h.Target}) — {h.Message}")
                .ToArray();
        }
        else
        {
            HistoryList.ItemsSource = Array.Empty<string>();
        }
    }

    private void ApplyPluginFilter()
    {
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
    }

    private void OnPluginFilterChanged(object sender, EventArgs e)
    {
        if (IsLoaded) ApplyPluginFilter();
    }

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshAllAsync();

    private Installation? RequireInstallationAndStopped()
    {
        var installation = resolveInstallation();
        if (installation is null)
        {
            MessageBox.Show(this, "Configure primeiro a instalação V2 em 'Base CS2'.", "Base V2 não configurada", MessageBoxButton.OK, MessageBoxImage.Information);
            return null;
        }
        if (hasActiveInstances())
        {
            MessageBox.Show(this, "Existem instâncias ativas. Pare todas as instâncias antes de alterar frameworks ou plugins na base partilhada.", "Servidores em execução", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        return installation;
    }

    private async Task RunBusyAsync(Func<CancellationToken, Task> work)
    {
        if (activeCts is not null)
        {
            MessageBox.Show(this, "Já existe uma operação em curso.", "Operação em curso", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        activeCts = new CancellationTokenSource();
        CheckReleasesBtn.IsEnabled = ImportZipBtn.IsEnabled = ImportGitHubBtn.IsEnabled = false;
        CancelExtOpBtn.IsEnabled = true;

        try
        {
            await work(activeCts.Token);
            await RefreshAllAsync();
        }
        catch (OperationCanceledException)
        {
            OperationStatusText.Text = "Operação cancelada.";
            await RefreshAllAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or HttpRequestException or ArgumentException)
        {
            OperationStatusText.Text = ex.Message;
            await RefreshAllAsync();
            MessageBox.Show(this, ex.Message, "Extensões", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            activeCts.Dispose();
            activeCts = null;
            CheckReleasesBtn.IsEnabled = ImportZipBtn.IsEnabled = ImportGitHubBtn.IsEnabled = true;
            CancelExtOpBtn.IsEnabled = false;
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

            if (MessageBox.Show(this, $"Instalar/atualizar {card.Status.DisplayName} ({release.Version}) na base partilhada V2?\nOrigem: {release.DownloadUrl}", "Confirmar instalação", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            if (createRecoveryPoint is not null)
            {
                OperationStatusText.Text = "A criar ponto de recuperação antes de alterar framework…";
                await createRecoveryPoint($"Pré-{card.Status.DisplayName}", BackupComponents.Extensions | BackupComponents.Instances);
            }

            var progress = new Progress<string>(msg => Dispatcher.InvokeAsync(() => OperationStatusText.Text = msg));
            await Task.Run(() => frameworkService.InstallOrUpdateAsync(installation, release, progress, token), token);
            OperationStatusText.Text = $"{card.Status.DisplayName} {release.Version} concluído.";
        });
    }

    private async void UninstallFrameworkClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: FrameworkCardItem card }) return;
        var installation = RequireInstallationAndStopped();
        if (installation is null) return;

        if (MessageBox.Show(this, $"Desinstalar {card.Status.DisplayName} da base partilhada V2? Será criado um backup automático.", "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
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
        if (dialog.ShowDialog(this) != true) return;

        if (MessageBox.Show(this,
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
        if (MessageBox.Show(this,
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

        if (MessageBox.Show(this, $"Remover o plugin '{card.Plugin.Name}' da base partilhada V2? Um backup será guardado.", "Confirmar remoção", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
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
        if (selectedInstance is null || rconService is null || !selectedInstance.IsRconAvailable)
        {
            MessageBox.Show(this, "Selecione uma instância em execução no Perfil V2 para confirmar os plugins carregados via RCON.", "Instância inativa", MessageBoxButton.OK, MessageBoxImage.Information);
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
            MessageBox.Show(this, ex.Message, "Consulta RCON", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            MessageBox.Show(this, "Configure primeiro a instalação V2 em 'Base CS2'.", "Base V2 não configurada", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var configs = configService.DiscoverConfigs(installation, pluginFilter);
        if (configs.Count == 0 && !string.IsNullOrEmpty(pluginFilter))
            configs = configService.DiscoverConfigs(installation, null);

        new PluginConfigEditorWindow(installation, configService, configs, hasActiveInstances()) { Owner = this }.ShowDialog();
    }
}
