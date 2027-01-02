using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;
using Microsoft.Win32;

namespace CS2Servers.Desktop;

public partial class MainWindow
{
    private void OpenInstallation(object sender, RoutedEventArgs e)
    {
        NavigateToSection(NavSection.Cs2Base);
    }

    private async Task RefreshCs2BaseSummaryAsync()
    {
        string root = InstallationPathStore.SelectedRoot;
        panel.Cs2BaseRootText = root;
        try
        {
            var install = Installation.TryCreate(root, out string? error);
            if (install is null)
            {
                string invalidMsg = string.IsNullOrWhiteSpace(error) ? "Caminho inválido" : error;
                panel.Cs2BaseSummaryText = invalidMsg;
                panel.Cs2BaseStatusBadgeText = invalidMsg;
                panel.Cs2BaseBuildBadgeText = "";
                panel.IsCs2BaseVerifiedState = false;
                panel.UpdateCs2StatusText = invalidMsg;
                return;
            }
            var inspection = await Task.Run(() => install.InspectAsync());
            if (inspection.IsBaseVerified)
            {
                string buildBadge = string.IsNullOrWhiteSpace(inspection.BuildId)
                    ? ""
                    : $"Build {inspection.BuildId}";
                string verLabel = string.IsNullOrWhiteSpace(buildBadge) ? "Base verificada" : buildBadge;
                panel.Cs2BaseSummaryText = $"Base verificada · {verLabel}";
                panel.Cs2BaseStatusBadgeText = "Base verificada";
                panel.Cs2BaseBuildBadgeText = buildBadge;
                panel.IsCs2BaseVerifiedState = true;
                panel.UpdateCs2StatusText = verLabel;
            }
            else
            {
                var safety = CS2Servers.Core.Operations.BasePathSafetyValidator.Assess(root);
                string pending = string.IsNullOrWhiteSpace(inspection.OperationStatus)
                    ? (inspection.SteamCmdPresent ? "SteamCMD pronto · CS2 pendente" : "Base CS2 não instalada")
                    : inspection.OperationStatus;
                panel.Cs2BaseSummaryText = pending;
                panel.Cs2BaseStatusBadgeText = safety.Status == CS2Servers.Core.Operations.BasePathSafetyStatus.BlockedV1Path
                    ? "Caminho protegido"
                    : pending;
                panel.Cs2BaseBuildBadgeText = "";
                panel.IsCs2BaseVerifiedState = false;
                panel.UpdateCs2StatusText = pending;
            }
        }
        catch
        {
            panel.Cs2BaseSummaryText = "Estado indisponível";
            panel.Cs2BaseStatusBadgeText = "Estado indisponível";
            panel.Cs2BaseBuildBadgeText = "";
            panel.IsCs2BaseVerifiedState = false;
            panel.UpdateCs2StatusText = "Desconhecido";
        }
    }

    internal static string? TryResolveSafeDirectoryToOpen(string? rawPath, bool allowParentOfFile)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return null;
        string trimmed = rawPath.Trim();
        if (!Path.IsPathFullyQualified(trimmed) || trimmed.StartsWith(@"\\", StringComparison.Ordinal))
            return null;

        try
        {
            string full = Path.GetFullPath(trimmed);
            string? targetDir = null;
            if (Directory.Exists(full))
                targetDir = full;
            else if (allowParentOfFile && File.Exists(full))
                targetDir = Path.GetDirectoryName(full);

            if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
                return null;

            for (var dir = new DirectoryInfo(targetDir); dir is not null; dir = dir.Parent)
            {
                if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return null;
            }

            return targetDir;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void CopyPathToClipboard(string? path, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            Clipboard.SetText(path);
            panel.AddActivity($"Caminho copiado: {label}.", "Sistema");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Não foi possível copiar o caminho:\n{ex.Message}", label, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenSafeDirectory(string? rawPath, bool allowParentOfFile, string label)
    {
        string? safeDir = TryResolveSafeDirectoryToOpen(rawPath, allowParentOfFile);
        if (safeDir is null)
        {
            MessageBox.Show(this, $"A pasta não existe ou não pode ser aberta em segurança:\n{rawPath}", label, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo { FileName = safeDir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Não foi possível abrir a pasta:\n{ex.Message}", label, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CopySourcePathClick(object sender, RoutedEventArgs e) =>
        CopyPathToClipboard(panel.Source, "Origem atual");

    private void OpenSourceFolderClick(object sender, RoutedEventArgs e) =>
        OpenSafeDirectory(panel.Source, allowParentOfFile: true, "Origem atual");

    private void CopyCs2BasePathClick(object sender, RoutedEventArgs e) =>
        CopyPathToClipboard(panel.Cs2BaseRootText, "Base CS2");

    private void OpenCs2BaseFolderClick(object sender, RoutedEventArgs e) =>
        OpenSafeDirectory(panel.Cs2BaseRootText, allowParentOfFile: false, "Base CS2");

    private void CopyProfileDirPathClick(object sender, RoutedEventArgs e) =>
        CopyPathToClipboard(panel.ProfileDirectoryText, "Diretório DPAPI");

    private void OpenProfileDirFolderClick(object sender, RoutedEventArgs e) =>
        OpenSafeDirectory(panel.ProfileDirectoryText, allowParentOfFile: false, "Diretório DPAPI");

    private void RefreshDashboardUpdatesFromCoordinator()
    {
        if (centralUpdateCoordinator is null) return;
        panel.ApplyUpdateSummary(centralUpdateCoordinator.GetDashboardSummary());
    }

    private async Task SyncUpdatesAcrossAppAsync()
    {
        if (windowLifetimeCts.IsCancellationRequested) return;
        try
        {
            if (workerModeActive && workerBridge is not null && editingProfile)
            {
                var resp = await workerBridge.SyncUpdatesFromDiskAsync(windowLifetimeCts.Token);
                var sum = WorkerBridgeService.DeserializePayload<DashboardUpdateSummary>(resp.DataJson);
                if (sum is not null)
                    panel.ApplyUpdateSummary(sum);
                return;
            }

            if (centralUpdateCoordinator is not null && editingProfile)
            {
                var sum = await centralUpdateCoordinator.SyncFromPersistedVerificationAsync(windowLifetimeCts.Token);
                panel.ApplyUpdateSummary(sum);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task CheckUpdatesNowAsync()
    {
        if (panel.IsCheckingUpdates) return;
        panel.IsCheckingUpdates = true;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(windowLifetimeCts.Token);
        linked.CancelAfter(TimeSpan.FromSeconds(15));
        var token = linked.Token;

        try
        {
            var install = Installation.TryCreate(InstallationPathStore.SelectedRoot, out _);
            if (install is null)
            {
                panel.UpdateCs2StatusText = "Caminho não configurado";
                panel.UpdateMetamodStatusText = "Desconhecido";
                panel.UpdateCssStatusText = "Desconhecido";
                panel.UpdatePluginsStatusText = "Desconhecido";
                panel.UpdatesLastCheckedText = $"Verificado às {DateTime.Now:HH:mm:ss}";
                return;
            }

            if (workerModeActive && workerBridge is not null && editingProfile)
            {
                await workerBridge.CheckAllUpdatesAsync(token);
                var updatedSnap = await workerBridge.GetOperationalSnapshotAsync(token);
                panel.ApplyWorkerOperationalSnapshot(updatedSnap, workerBridge.LastRoundTripMs);
                panel.AddActivity("Verificação integrada de atualizações concluída via Worker.", "Atualizações");
                return;
            }

            if (centralUpdateCoordinator is not null && editingProfile)
            {
                await centralUpdateCoordinator.CheckAllNowAsync(token);
                RefreshDashboardUpdatesFromCoordinator();
                panel.AddActivity("Verificação integrada de atualizações concluída.", "Atualizações");
                return;
            }

            var inspection = await Task.Run(() => install.InspectAsync(token), token);
            panel.UpdateCs2StatusText = inspection.IsBaseVerified
                ? (string.IsNullOrWhiteSpace(inspection.BuildId) ? "Verificada" : $"Build {inspection.BuildId}")
                : (inspection.SteamCmdPresent ? "SteamCMD pronto · CS2 pendente" : "Base não instalada");

            var fwService = new FrameworkManagerService(sharedAutomationHttp);
            Dictionary<FrameworkKind, FrameworkReleaseInfo>? remote = null;
            bool remoteOk = false;
            try
            {
                remote = await fwService.FetchLatestReleasesAsync(token);
                remoteOk = true;
            }
            catch
            {
                remoteOk = false;
            }

            var fwStatuses = await fwService.InspectAsync(install, remote, token);
            panel.UpdateMetamodStatusText = FormatFrameworkUpdateStatus(
                fwStatuses.FirstOrDefault(f => f.Kind == FrameworkKind.MetamodSource), remoteOk);
            panel.UpdateCssStatusText = FormatFrameworkUpdateStatus(
                fwStatuses.FirstOrDefault(f => f.Kind == FrameworkKind.CounterStrikeSharp), remoteOk);
            int installedFw = fwStatuses.Count(f => f.IsInstalled);
            panel.UpdateFrameworksStatusText = remoteOk
                ? $"{installedFw} verificado(s)"
                : "Não verificado (remoto indisponível)";

            var pluginService = new PluginManagerService(sharedAutomationHttp);
            var plugins = await pluginService.ScanPluginsAsync(install, fwStatuses, null, null, token);
            if (plugins.Count == 0)
            {
                panel.UpdatePluginsStatusText = "Nenhum instalado";
            }
            else
            {
                int warnCount = plugins.Count(p => p.HasMissingDependency);
                panel.UpdatePluginsStatusText = warnCount > 0
                    ? $"{plugins.Count} instalado(s) · {warnCount} aviso(s)"
                    : $"{plugins.Count} instalado(s)";
            }

            panel.UpdatesLastCheckedText = remoteOk
                ? $"Verificado às {DateTime.Now:HH:mm:ss}"
                : $"Verificação local às {DateTime.Now:HH:mm:ss} (remoto indisponível)";
            panel.AddActivity("Verificação de atualizações concluída.", "Atualizações");
        }
        catch (OperationCanceledException)
        {
            if (!windowLifetimeCts.IsCancellationRequested)
                panel.UpdatesLastCheckedText = "Verificação expirada (timeout)";
        }
        catch
        {
            panel.UpdatesLastCheckedText = "Falha ao verificar atualizações";
        }
        finally
        {
            panel.IsCheckingUpdates = false;
        }
    }

    private static string FormatFrameworkUpdateStatus(FrameworkStatus? fw, bool remoteAvailable)
    {
        if (fw is null) return "Desconhecido";
        if (!fw.IsInstalled)
            return remoteAvailable && !string.IsNullOrWhiteSpace(fw.AvailableVersion)
                ? $"Não instalado ({fw.AvailableVersion})"
                : "Não instalado";

        string installed = string.IsNullOrWhiteSpace(fw.InstalledVersion) ? "instalado" : fw.InstalledVersion;
        if (!remoteAvailable || string.IsNullOrWhiteSpace(fw.AvailableVersion))
            return $"{installed} · remoto indisponível";

        bool same = string.Equals(installed.TrimStart('v', 'V'), fw.AvailableVersion.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);
        return same
            ? $"Atualizado ({installed})"
            : $"Disponível: {fw.AvailableVersion}";
    }

    private void OpenAbout(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void OpenFirstRunWizard(object sender, RoutedEventArgs e)
    {
        var wizard = new FirstRunWindow { Owner = this };
        wizard.ShowDialog();
        AppMetadata.MarkFirstRunCompleted(AppMetadata.GetProfileDirectory());
        HandleFirstRunAction(wizard.SelectedAction);
    }

    private void HandleFirstRunAction(FirstRunAction action)
    {
        switch (action)
        {
            case FirstRunAction.ConfigureNewBase:
            case FirstRunAction.SelectExistingBase:
                OpenInstallation(this, new RoutedEventArgs());
                break;
            case FirstRunAction.CreateInstance:
                CreateInstance(this, new RoutedEventArgs());
                break;
            case FirstRunAction.ExploreDemo:
                UseDemo(this, new RoutedEventArgs());
                break;
        }
    }

    private void OpenBackups(object sender, RoutedEventArgs e)
    {
        if (backupService is null) return;
        NavigateToSection(NavSection.Backups);
    }

    private async void OpenAutomations(object sender, RoutedEventArgs e)
    {
        if (automationScheduler is null || autoRecovery is null) return;
        if (!automationScheduler.IsInitialized)
            await automationScheduler.InitializeAsync(startTimer: !workerModeActive);
        NavigateToSection(NavSection.Automations);
    }

    private void OpenExtensions(object sender, RoutedEventArgs e)
    {
        NavigateToSection(NavSection.Extensions);
    }

    private void OpenMapsWorkshop(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null && panel.AllInstances.Count > 0)
            panel.Selected = panel.AllInstances[0];
        NavigateToSection(NavSection.MapsWorkshop);
    }

    private void OpenMapsWorkshopFor(InstanceViewModel target)
    {
        panel.Selected = target;
        NavigateToSection(NavSection.MapsWorkshop);
    }

    private IReadOnlySet<string> GetActiveInstanceMaps()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in panel.VisibleInstances)
        {
            if (v.LifecycleState is not (InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready or InstanceLifecycleState.Stopping))
                continue;
            if (!string.IsNullOrWhiteSpace(v.Data.Map)) used.Add(v.Data.Map);
            if (!string.IsNullOrWhiteSpace(v.ConfirmedMapId)) used.Add(v.ConfirmedMapId);
            if (lifecycle?.GetCurrentMap(v.Data.Id) is { Length: > 0 } liveMap) used.Add(liveMap);
        }
        return used;
    }

    private async Task SetInitialMapForInstanceAsync(string instanceId, string newMap)
    {
        if (snapshot is null) return;
        var doc = (JsonObject)snapshot.Document.DeepClone();
        var entries = (JsonArray)doc["instances"]!;
        int index = entries.ToList().FindIndex(x => x!["id"]!.GetValue<string>() == instanceId);
        if (index < 0) return;

        var entry = (JsonObject)entries[index]!;
        if (entry["config"] is not JsonObject cfg)
        {
            cfg = new JsonObject();
            entry["config"] = cfg;
        }
        cfg["map"] = newMap;
        entries[index] = ProfileStore.Normalize(entry, index);

        bool restartNeeded = workerModeActive
            ? panel.VisibleInstances.FirstOrDefault(v => v.Data.Id == instanceId)?.LifecycleState is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready or InstanceLifecycleState.Stopping
            : lifecycle is not null &&
              lifecycle.GetSnapshot(instanceId).State is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready or InstanceLifecycleState.Stopping;
        if (restartNeeded)
        {
            if (MessageBox.Show(this, $"A instância '{entry["name"]}' está em execução. Guardar o mapa inicial '{newMap}' exige reiniciar para aplicar no próximo arranque.\n\nDeseja guardar e reiniciar agora?", "Reinício necessário", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                throw new InvalidOperationException("Alteração cancelada pelo utilizador.");
        }

        await SaveDocument(doc);
        var allRotations = await rotationStore.GetAllRotationsAsync();
        if (allRotations.TryGetValue(instanceId, out var existingRotation) &&
            !string.Equals(existingRotation.InitialMap, newMap, StringComparison.OrdinalIgnoreCase))
        {
            var updatedRotation = existingRotation with { InitialMap = newMap };
            await rotationStore.SaveRotationAsync(updatedRotation);
            if (!workerModeActive)
                lifecycle?.RefreshRotation(instanceId, updatedRotation);
        }
        if (restartNeeded)
        {
            if (workerModeActive && workerBridge is not null)
            {
                var rt = await workerBridge.RestartInstanceAsync(instanceId, "Mapa inicial alterado");
                panel.ApplyLifecycleSnapshot(WorkerBridgeService.ToRuntimeSnapshot(rt));
            }
            else if (lifecycle is not null)
            {
                autoRecovery?.MarkIntentionalStop(instanceId);
                var updatedEntry = ProfileStore.Entries(snapshot!).OfType<JsonObject>().Single(x => x["id"]!.GetValue<string>() == instanceId);
                await lifecycle.RestartAsync(ServerConfigGenerator.ExtractLaunchProfile(updatedEntry));
            }
        }
    }

    private readonly ProfileStore store = new(AppMetadata.GetProfileDirectory());
    private readonly MapRotationStore rotationStore = new(AppMetadata.GetProfileDirectory());
    private readonly AutomationStore automationStore = new(AppMetadata.GetProfileDirectory());
    private readonly BackupMetadataStore backupMetadataStore = new(AppMetadata.GetProfileDirectory());
    private readonly ConnectionDiagnosticsService connectionDiagnostics = new();
    private ProfileSnapshot? snapshot;
    private bool editingProfile;
    private bool busy;
    private bool firstRunChecked;
    private InstanceLifecycleManager? lifecycle;
    private InstanceObservationService? observation;
    private RconService? rconService;
    private AutoRecoveryCoordinator? autoRecovery;
    private BackupService? backupService;
    private AutomationSchedulerService? automationScheduler;
    private HttpClient? sharedAutomationHttp;
    private DispatcherTimer? logFlushTimer;
    private DispatcherTimer? metricsTimer;
    private CancellationTokenSource? telemetryCts;
    private readonly CancellationTokenSource windowLifetimeCts = new();
    private SteamWorkshopService? sharedWorkshopService;
    private FrameworkManagerService? sharedFrameworkService;
    private PluginManagerService? sharedPluginService;
    private PluginAutoUpdateService? pluginAutoUpdate;
    private CS2Servers.Core.Maintenance.MaintenanceOrchestratorService? maintenanceOrchestrator;
    private CentralUpdateCoordinatorService? centralUpdateCoordinator;
    private Func<CancellationToken, Task>? schedulerPluginTickHandler;
    private Action? pluginUpdateStateChangedHandler;
    private Action? maintenanceStateChangedHandler;
    private Action? centralUpdateStateChangedHandler;
    private int metricsSampling;

    private Action<InstanceRuntimeSnapshot>? lifecycleSnapshotHandler;
    private Action<InstanceObservationSnapshot>? observationUpdatedHandler;
    private Action<string, InstanceLogSnapshot>? logBatchReadyHandler;
    private Action<ManagerHealthMetrics>? managerMetricsUpdatedHandler;
    private Action<string>? consoleUpdatedHandler;
    private Action<string, bool, string, ServerStatusTelemetry?>? rconActivityHandler;
    private Action<AutomationHistoryEntry>? recoveryEventHandler;
    private Action? automationHistoryHandler;
    private Action? panelSelectedChangedHandler;
    private Action? panelConsoleFilterChangedHandler;
    private Action? panelWorkerStateUpdatedHandler;
    private Action? panelSelfUpdateStatusUpdatedHandler;
    private Action? panelGovernanceStateUpdatedHandler;
    private WorkerBridgeService? workerBridge;
    private bool workerModeActive;
    private bool workerSyncStarted;
    private CS2Servers.Core.Integrations.SiteIntegrationSyncService? localSiteIntegrationSync;
    private CS2Servers.Core.Retake.AutomaticRetakeStore? localRetakeStore;

    private IReadOnlyList<InstanceLaunchProfile> GetAllLaunchProfiles()
    {
        if (!editingProfile || snapshot is null) return [];
        return ProfileStore.Entries(snapshot)
            .OfType<JsonObject>()
            .Where(e => e["archived"]?.GetValue<bool>() != true)
            .Select((e, idx) => ServerConfigGenerator.ExtractLaunchProfile(e, idx))
            .ToArray();
    }

    private void InitializeLifecycle()
    {
        workerModeActive = WorkerBridgeService.ShouldUseWorkerMode();
        panel.IsWorkerModeEnabled = workerModeActive;
        if (workerModeActive)
        {
            workerBridge = new WorkerBridgeService();
            workerBridge.ConnectionStateChanged += (connected, msg) => Dispatcher.BeginInvoke(() =>
            {
                if (!connected)
                {
                    panel.ApplyWorkerDisconnected(msg);
                }
                else
                {
                    panel.IsWorkerConnected = true;
                }
            });
            workerBridge.EventReceived += evt => Dispatcher.BeginInvoke(() => HandleWorkerIpcEvent(evt));
            workerBridge.Reconnected += () => Dispatcher.BeginInvoke(() => _ = SyncWithWorkerAsync(startIfStopped: false));
        }

        panelWorkerStateUpdatedHandler = RefreshAutonomousModeView;
        panel.WorkerStateUpdated += panelWorkerStateUpdatedHandler;
        panelSelfUpdateStatusUpdatedHandler = RefreshManagerUpdateView;
        panel.SelfUpdateStatusUpdated += panelSelfUpdateStatusUpdatedHandler;
        WireAutonomousModeControl();
        WireManagerUpdateControl();
        WireGovernanceAndNotificationControls();
        RefreshAutonomousModeView();
        RefreshManagerUpdateView();

        lifecycle = new InstanceLifecycleManager(
            () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _),
            resolveRotation: async id =>
            {
                string fallbackMap = GetAllLaunchProfiles().FirstOrDefault(p => p.Instance.Id == id)?.Instance.Map ?? "de_mirage";
                return await rotationStore.GetRotationAsync(id, fallbackMap);
            });
        observation = new InstanceObservationService(lifecycle, () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _)?.Root);
        rconService = new RconService(
            () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _),
            lifecycle,
            resolveServerPassword: id => GetAllLaunchProfiles().FirstOrDefault(p => p.Instance.Id == id)?.Password);
        autoRecovery = new AutoRecoveryCoordinator(
            lifecycle,
            id => GetAllLaunchProfiles().FirstOrDefault(p => p.Instance.Id == id),
            () => !workerModeActive && editingProfile);
        sharedAutomationHttp = FrameworkManagerService.CreateDefaultHttpClient();
        sharedWorkshopService = new SteamWorkshopService(sharedAutomationHttp);
        var extHistoryStore = new CS2Servers.Core.Extensions.ExtensionHistoryStore();
        sharedFrameworkService = new CS2Servers.Core.Extensions.FrameworkManagerService(sharedAutomationHttp, extHistoryStore);
        sharedPluginService = new CS2Servers.Core.Extensions.PluginManagerService(sharedAutomationHttp, extHistoryStore);
        maintenanceOrchestrator = new CS2Servers.Core.Maintenance.MaintenanceOrchestratorService(
            AppMetadata.GetProfileDirectory(),
            () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _),
            GetAllLaunchProfiles,
            lifecycle,
            autoRecovery,
            rconService);
        lifecycle.SetMaintenanceStartGuard(id => maintenanceOrchestrator?.IsInstanceStartBlocked(id) == true);
        backupService = new BackupService(
            backupMetadataStore.ProfileDirectory,
            () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _),
            lifecycle,
            () => !workerModeActive && editingProfile,
            backupMetadataStore,
            orchestrator: maintenanceOrchestrator);
        automationScheduler = new AutomationSchedulerService(
            automationStore,
            autoRecovery,
            lifecycle,
            () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _),
            GetAllLaunchProfiles,
            () => !workerModeActive && editingProfile,
            rconService,
            sharedFrameworkService,
            sharedWorkshopService,
            backupService: backupService,
            orchestrator: maintenanceOrchestrator);
        pluginAutoUpdate = new CS2Servers.Core.Extensions.PluginAutoUpdateService(
            () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _),
            GetAllLaunchProfiles,
            lifecycle,
            autoRecovery,
            rconService,
            sharedFrameworkService,
            sharedPluginService,
            backupService: backupService,
            orchestrator: maintenanceOrchestrator);
        centralUpdateCoordinator = new CentralUpdateCoordinatorService(
            AppMetadata.GetProfileDirectory(),
            () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _),
            GetAllLaunchProfiles,
            lifecycle,
            maintenanceOrchestrator,
            sharedFrameworkService,
            sharedWorkshopService,
            sharedPluginService,
            pluginAutoUpdate,
            backupService,
            rconService,
            rotationStore);

        if (!workerModeActive)
        {
            centralUpdateStateChangedHandler = () => Dispatcher.BeginInvoke(() =>
            {
                RefreshDashboardUpdatesFromCoordinator();
                if (AutomationsHost.Content is Views.AutomationsView auto)
                    auto.RefreshAllViews();
            });
            centralUpdateCoordinator.StateChanged += centralUpdateStateChangedHandler;
            maintenanceStateChangedHandler = () => Dispatcher.BeginInvoke(() =>
            {
                RefreshDashboardUpdatesFromCoordinator();
                if (AutomationsHost.Content is Views.AutomationsView auto)
                    auto.RefreshAllViews();
            });
            maintenanceOrchestrator.StateChanged += maintenanceStateChangedHandler;
            schedulerPluginTickHandler = async token =>
            {
                if (editingProfile && pluginAutoUpdate is not null)
                    await pluginAutoUpdate.OnSchedulerTickAsync(token);
                if (editingProfile && centralUpdateCoordinator is not null)
                    await centralUpdateCoordinator.OnSchedulerTickAsync(token);
            };
            automationScheduler.PeriodicTickAsync += schedulerPluginTickHandler;
            pluginUpdateStateChangedHandler = () => Dispatcher.BeginInvoke(() =>
            {
                if (ExtensionsHost.Content is Views.ExtensionsView ext)
                    _ = ext.RefreshAllAsync();
            });
            pluginAutoUpdate.StateChanged += pluginUpdateStateChangedHandler;

            SystemEvents.TimeChanged += OnSystemTimeChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;

            lifecycleSnapshotHandler = snap => Dispatcher.BeginInvoke(() => panel.ApplyLifecycleSnapshot(snap));
            observationUpdatedHandler = obs => Dispatcher.BeginInvoke(() => panel.ApplyObservation(obs));
            logBatchReadyHandler = (id, logSnap) =>
            {
                if (Dispatcher.CheckAccess())
                {
                    panel.ApplyLogSnapshot(id, logSnap);
                    ScrollConsoleToBottomIfAuto();
                }
                else
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        panel.ApplyLogSnapshot(id, logSnap);
                        ScrollConsoleToBottomIfAuto();
                    });
                }
            };
            managerMetricsUpdatedHandler = metrics =>
            {
                var sw = Stopwatch.StartNew();
                Dispatcher.BeginInvoke(() =>
                {
                    sw.Stop();
                    string cpu = metrics.CpuPercent is double c ? $"{c:F1}%" : "—";
                    string ram = $"{metrics.PrivateMemoryMb:F1} MiB";
                    string ui = $"{sw.Elapsed.TotalMilliseconds:F1} ms";
                    panel.ManagerCpuText = cpu;
                    panel.ShellCpuPercent = metrics.CpuPercent;
                    panel.HasLocalMetrics = true;
                    panel.ManagerRamText = ram;
                    panel.ManagerUiLatencyText = ui;
                    panel.ManagerMetricsScopeText = "Gestor · Modo local";
                    panel.SystemHealthSummaryText = panel.AttentionServersCount > 0
                        ? $"{panel.AttentionServersCount} alerta(s)"
                        : "Operacional";
                    string serversSuffix = panel.HasActiveServersMetrics ? $" Servidores CS2 ativos: {panel.ActiveServersMetricsSummaryText}." : "";
                    panel.ManagerMetricsText = $"Processo do gestor — Desktop local: CPU {cpu} · RAM privada {ram} · UI {ui}. Não representa a CPU global do Windows; os servidores CS2 são medidos por instância.{serversSuffix}";
                });
            };
            consoleUpdatedHandler = id => Dispatcher.BeginInvoke(() => RefreshSelectedConsole(id));
            rconActivityHandler = (id, ok, status, telemetry) => observation?.RecordRconTelemetry(id, ok, status, telemetry);
            recoveryEventHandler = entry => Dispatcher.BeginInvoke(() =>
                panel.MergePersistedActivities([new ActivityItem(entry.FinishedUtc, "Recuperação", $"{entry.TargetLabel}: {entry.Message}", entry.TargetLabel)]));
            automationHistoryHandler = () => Dispatcher.BeginInvoke(() =>
            {
                if (automationScheduler is null) return;
                var recent = automationScheduler.GetHistorySnapshot()
                    .TakeLast(5)
                    .Select(h => new ActivityItem(h.FinishedUtc, "Automatização", $"{h.TaskName} ({h.Status}): {h.Message}"));
                panel.MergePersistedActivities(recent);
            });

            lifecycle.SnapshotChanged += lifecycleSnapshotHandler;
            observation.ObservationUpdated += observationUpdatedHandler;
            observation.LogBatchReady += logBatchReadyHandler;
            observation.ManagerMetricsUpdated += managerMetricsUpdatedHandler;
            rconService.ConsoleUpdated += consoleUpdatedHandler;
            rconService.RconActivityObserved += rconActivityHandler;
            autoRecovery.RecoveryEventRecorded += recoveryEventHandler;
            automationScheduler.HistoryChanged += automationHistoryHandler;
        }

        panelSelectedChangedHandler = () =>
        {
            RefreshSelectedLogView();
            RefreshSelectedConsole(panel.Selected?.Data.Id);
            RefreshAvailableCfgs();
            _ = RefreshSelectedInstanceContextAsync();
        };
        panelConsoleFilterChangedHandler = () => RefreshSelectedConsole(panel.Selected?.Data.Id);
        panel.SelectedChanged += panelSelectedChangedHandler;
        panel.ConsoleFilterChanged += panelConsoleFilterChangedHandler;

        StartOptionalDispatcherTelemetryProbe();

        if (!workerModeActive)
        {
            logFlushTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            logFlushTimer.Tick += (_, _) =>
            {
                if (observation is null || !editingProfile || WindowState == WindowState.Minimized) return;
                bool hasRunningOrTransition = panel.AllInstances.Any(v => v.LifecycleState != InstanceLifecycleState.Stopped);
                logFlushTimer.Interval = hasRunningOrTransition
                    ? TimeSpan.FromMilliseconds(250)
                    : TimeSpan.FromSeconds(2);
                observation.FlushLogNotifications(panel.LogQuery, panel.Selected?.Data.Id);
            };
            logFlushTimer.Start();

            metricsTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromSeconds(5)
            };
            metricsTimer.Tick += async (_, _) =>
            {
                if (observation is null || !editingProfile) return;
                bool hasActiveInstances = panel.AllInstances.Any(v => v.LifecycleState != InstanceLifecycleState.Stopped);
                metricsTimer.Interval = WindowState == WindowState.Minimized
                    ? TimeSpan.FromSeconds(10)
                    : (hasActiveInstances ? TimeSpan.FromSeconds(2.5) : TimeSpan.FromSeconds(5));
                if (Interlocked.Exchange(ref metricsSampling, 1) == 1) return;
                try
                {
                    string[] ids = panel.VisibleInstances.Select(v => v.Data.Id).ToArray();
                    await Task.Run(() => observation.SampleActiveInstancesAndManager(ids));
                }
                finally
                {
                    Interlocked.Exchange(ref metricsSampling, 0);
                }
            };
            metricsTimer.Start();
        }
    }

    private void RefreshSelectedLogView()
    {
        panel.ClipboardNotice = "";
        var sel = panel.Selected;
        if (sel is null || !sel.IsProfileMode)
        {
            panel.ApplyLogSnapshot("", new InstanceLogSnapshot([], 0, 0, false));
            return;
        }
        if (workerModeActive && workerBridge is not null)
        {
            _ = RefreshRemoteLogsAsync(sel.Data.Id);
            return;
        }
        if (observation is null)
        {
            panel.ApplyLogSnapshot("", new InstanceLogSnapshot([], 0, 0, false));
            return;
        }
        var logSnap = observation.GetOrCreateLogStore(sel.Data.Id).GetSnapshot(panel.LogQuery);
        panel.ApplyLogSnapshot(sel.Data.Id, logSnap);
    }

    private void RefreshSelectedConsole(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId) || panel.Selected?.Data.Id != instanceId) return;
        if (workerModeActive && workerBridge is not null)
        {
            _ = RefreshRemoteConsoleAsync(instanceId);
            return;
        }
        if (rconService is null) return;
        panel.ApplyConsoleSnapshot(instanceId, rconService.GetConsoleSnapshot(instanceId, panel.ConsoleQuery));
        ScrollConsoleToBottomIfAuto();
    }

    private async Task RefreshRemoteLogsAsync(string instanceId)
    {
        if (workerBridge is null || windowLifetimeCts.IsCancellationRequested) return;
        try
        {
            var resp = await workerBridge.GetInstanceLogsAsync(instanceId, panel.LogQuery, windowLifetimeCts.Token);
            panel.ApplyRemoteLogLines(instanceId, resp);
        }
        catch { }
    }

    private async Task RefreshRemoteConsoleAsync(string instanceId)
    {
        if (workerBridge is null || windowLifetimeCts.IsCancellationRequested) return;
        try
        {
            var resp = await workerBridge.GetConsoleHistoryAsync(instanceId, panel.ConsoleQuery, windowLifetimeCts.Token);
            panel.ApplyRemoteConsoleLines(instanceId, resp.Lines);
            ScrollConsoleToBottomIfAuto();
        }
        catch { }
    }

    private void RefreshAutonomousModeView()
    {
        AutonomousModeControl?.ApplyState(
            panel.WorkerStatus,
            panel.AutonomousSettings,
            panel.WorkerIpcLatencyMs,
            workerModeActive);
        WorkerDiagnosticsControl?.ApplyState(
            panel.WorkerStatus,
            panel.AutonomousSettings,
            panel.WorkerIpcLatencyMs,
            workerModeActive);
    }

    private void RefreshManagerUpdateView()
    {
        if (ManagerUpdateControl is null) return;
        ManagerUpdateControl.ApplyState(
            panel.LatestSelfUpdateStatus,
            panel.IsWorkerConnected);
    }

    private void WireManagerUpdateControl()
    {
        if (ManagerUpdateControl is null) return;

        ManagerUpdateControl.CheckNowRequested += async () =>
        {
            if (!workerModeActive || workerBridge is null || !panel.IsWorkerConnected) return;
            try
            {
                var updated = await workerBridge.SelfUpdateStatusCommandAsync(new SelfUpdateActionRequest("CheckNow"), windowLifetimeCts.Token);
                panel.ApplySelfUpdateStatus(updated);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MessageBox.Show(this, ex.Message, "Verificar atualização do gestor", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshManagerUpdateView();
            }
        };

        ManagerUpdateControl.DownloadRequested += async () =>
        {
            if (!workerModeActive || workerBridge is null || !panel.IsWorkerConnected) return;
            try
            {
                var updated = await workerBridge.SelfUpdateStatusCommandAsync(new SelfUpdateActionRequest("Download"), windowLifetimeCts.Token);
                panel.ApplySelfUpdateStatus(updated);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MessageBox.Show(this, ex.Message, "Descarregar atualização do gestor", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshManagerUpdateView();
            }
        };

        ManagerUpdateControl.ApplyRequested += async targetVersion =>
        {
            if (!workerModeActive || workerBridge is null || !panel.IsWorkerConnected) return;
            bool requiresStop = panel.LatestSelfUpdateStatus?.RequiresServerStop == true;
            string impactMsg = requiresStop
                ? "Esta atualização requer paragem controlada dos servidores CS2 em execução e reinício do Worker."
                : "Os servidores CS2 em execução serão preservados durante o reinício controlado do Worker e da interface.";
            if (MessageBox.Show(
                this,
                $"Deseja aplicar a atualização do gestor para v{targetVersion}?\n\n{impactMsg}",
                "Confirmar atualização do gestor",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            try
            {
                var resp = await workerBridge.SelfUpdateOperationCommandAsync(
                    new SelfUpdateActionRequest("ApplyNow", TargetVersion: targetVersion),
                    windowLifetimeCts.Token);
                MessageBox.Show(this, resp.Summary, "Atualização do gestor", MessageBoxButton.OK,
                    resp.Succeeded ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MessageBox.Show(this, ex.Message, "Atualizar gestor", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshManagerUpdateView();
            }
        };

        ManagerUpdateControl.CancelRequested += async () =>
        {
            if (!workerModeActive || workerBridge is null || !panel.IsWorkerConnected) return;
            try
            {
                var updated = await workerBridge.SelfUpdateStatusCommandAsync(new SelfUpdateActionRequest("Cancel"), windowLifetimeCts.Token);
                panel.ApplySelfUpdateStatus(updated);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MessageBox.Show(this, ex.Message, "Cancelar atualização", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshManagerUpdateView();
            }
        };

        ManagerUpdateControl.RollbackRequested += async prevVersion =>
        {
            if (!workerModeActive || workerBridge is null || !panel.IsWorkerConnected) return;
            string verLabel = string.IsNullOrWhiteSpace(prevVersion) ? "anterior" : $"v{prevVersion}";
            if (MessageBox.Show(
                this,
                $"Deseja reverter o gestor para a versão {verLabel} através do processo independente CS2Servers.Updater?",
                "Confirmar reversão do gestor",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            try
            {
                var resp = await workerBridge.SelfUpdateOperationCommandAsync(
                    new SelfUpdateActionRequest("Rollback", TargetVersion: prevVersion),
                    windowLifetimeCts.Token);
                MessageBox.Show(this, resp.Summary, "Reversão do gestor", MessageBoxButton.OK,
                    resp.Succeeded ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MessageBox.Show(this, ex.Message, "Reversão do gestor", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshManagerUpdateView();
            }
        };

        ManagerUpdateControl.ClearQuarantineRequested += async () =>
        {
            if (!workerModeActive || workerBridge is null || !panel.IsWorkerConnected) return;
            if (MessageBox.Show(
                this,
                "Limpar a quarentena permitirá tentar novamente versões que falharam anteriormente. Continuar?",
                "Limpar quarentena",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            try
            {
                var updated = await workerBridge.SelfUpdateStatusCommandAsync(new SelfUpdateActionRequest("ClearQuarantine"), windowLifetimeCts.Token);
                panel.ApplySelfUpdateStatus(updated);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MessageBox.Show(this, ex.Message, "Limpar quarentena", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshManagerUpdateView();
            }
        };

        ManagerUpdateControl.SettingsSaveRequested += async updated =>
        {
            try
            {
                if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
                {
                    var fresh = await workerBridge.SelfUpdateStatusCommandAsync(
                        new SelfUpdateActionRequest("SaveSettings", Settings: updated),
                        windowLifetimeCts.Token);
                    panel.ApplySelfUpdateStatus(fresh);
                }
                else
                {
                    var store = new CS2Servers.Core.SelfUpdate.SelfUpdateSettingsStore(AppMetadata.GetProfileDirectory());
                    var saved = await store.SaveAsync(updated, isProductionChannelAuthenticated: false, windowLifetimeCts.Token);
                    ManagerUpdateControl.ApplyState(panel.LatestSelfUpdateStatus, panel.IsWorkerConnected, saved);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                MessageBox.Show(this, ex.Message, "Preferências de atualização", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshManagerUpdateView();
            }
        };
    }

    private void WireAutonomousModeControl()
    {
        if (AutonomousModeControl is null) return;

        AutonomousModeControl.SettingsSaveRequested += async updated =>
        {
            if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
            {
                var saved = await workerBridge.SaveAutonomousSettingsAsync(updated);
                panel.AutonomousSettings = saved;
            }
            else
            {
                var storeSettings = new CS2Servers.Core.Autonomous.AutonomousSettingsStore(AppMetadata.GetProfileDirectory());
                panel.AutonomousSettings = await storeSettings.SaveAsync(updated);
            }
            RefreshAutonomousModeView();
        };

        AutonomousModeControl.AutostartToggleRequested += async enable =>
        {
            try
            {
                if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
                {
                    await workerBridge.SetAutostartAsync(enable);
                    var fresh = await workerBridge.GetOperationalSnapshotAsync();
                    panel.ApplyWorkerOperationalSnapshot(fresh, workerBridge.LastRoundTripMs);
                }
                else
                {
                    var mgr = new CS2Servers.Core.Autonomous.WindowsAutostartManager();
                    var profileDir = AppMetadata.GetProfileDirectory();
                    if (enable)
                        await mgr.EnableAsync(WorkerBridgeService.GetWorkerExecutablePath(), profileDir);
                    else
                        await mgr.DisableAsync();
                    var storeSettings = new CS2Servers.Core.Autonomous.AutonomousSettingsStore(profileDir);
                    var cur = await storeSettings.LoadAsync();
                    panel.AutonomousSettings = await storeSettings.SaveAsync(cur with { StartWithWindows = enable });
                    RefreshAutonomousModeView();
                }
            }
            catch (Exception ex) when (ex is IOException or FileNotFoundException or UnauthorizedAccessException or InvalidOperationException)
            {
                MessageBox.Show(this, ex.Message, "Arranque automático", MessageBoxButton.OK, MessageBoxImage.Warning);
                RefreshAutonomousModeView();
            }
        };

        AutonomousModeControl.StartWorkerRequested += async () =>
        {
            if (workerBridge is null) return;
            await workerBridge.StartOrRestartWorkerProcessAsync(restartIfRunning: false);
            await SyncWithWorkerAsync(startIfStopped: false);
        };

        AutonomousModeControl.RestartWorkerRequested += async () =>
        {
            if (workerBridge is null) return;
            await workerBridge.StartOrRestartWorkerProcessAsync(restartIfRunning: true);
            await SyncWithWorkerAsync(startIfStopped: false);
        };

        AutonomousModeControl.StopWorkerRequested += async () =>
        {
            if (workerBridge is null) return;
            if (panel.IsMaintenanceActive && MessageBox.Show(
                this,
                $"Existe manutenção crítica ativa ('{panel.ActiveMaintenanceStatusText}'). Deseja mesmo parar o Worker?",
                "Manutenção ativa",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            await workerBridge.ShutdownWorkerAsync(stopServers: false, "Parado pelo painel Modo autónomo 24/7");
            panel.ApplyWorkerDisconnected("Worker parado manualmente (servidores mantidos)");
        };

        AutonomousModeControl.StopAllRequested += async () =>
        {
            if (workerBridge is null) return;
            if (MessageBox.Show(
                this,
                "Parar todos os servidores CS2 geridos e encerrar o Worker autónomo?",
                "Confirmar paragem completa",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            await workerBridge.ShutdownWorkerAsync(stopServers: true, "Paragem completa pelo painel Modo autónomo 24/7");
            panel.ApplyWorkerDisconnected("Worker e servidores parados");
        };

        AutonomousModeControl.DiagnosticsRequested += async () =>
        {
            if (workerBridge is null) return;
            try
            {
                var diag = await workerBridge.GetDiagnosticsAsync();
                string summary =
                    $"Worker PID: {diag.Status.ProcessId} ({diag.Status.WindowsAccount})\n" +
                    $"Pipe comandos: {diag.IpcCommandPipe}\n" +
                    $"Pipe eventos: {diag.IpcEventPipe}\n" +
                    $"Subscritores ativos: {diag.ActiveEventSubscribers}\n" +
                    $"Pedidos IPC: {diag.TotalRequestsHandled} (rejeitados: {diag.RejectedRequests})\n\n" +
                    $"Últimas entradas:\n" +
                    string.Join(Environment.NewLine, diag.RecentWorkerLogs.TakeLast(12));
                MessageBox.Show(this, summary, "Diagnóstico do Worker IPC", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Diagnóstico do Worker", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };

        AutonomousModeControl.OpenLogsRequested += () =>
        {
            string logsDir = Path.Combine(AppMetadata.GetProfileDirectory(), "logs");
            Directory.CreateDirectory(logsDir);
            Process.Start(new ProcessStartInfo { FileName = logsDir, UseShellExecute = true });
        };

        AutonomousModeControl.TechnicalDetailsRequested += () => SelectSettingsSection(SettingsSectionId.Diagnostics);
        if (WorkerDiagnosticsControl is not null)
        {
            WorkerDiagnosticsControl.DiagnosticsRequested += async () =>
            {
                if (!workerModeActive || workerBridge is null || !panel.IsWorkerConnected) return;
                try
                {
                    var diag = await workerBridge.GetDiagnosticsAsync();
                    string summary =
                        $"Worker PID: {diag.Status.ProcessId} ({diag.Status.WindowsAccount})\n" +
                        $"Pipe comandos: {diag.IpcCommandPipe}\n" +
                        $"Pipe eventos: {diag.IpcEventPipe}\n" +
                        $"Subscritores ativos: {diag.ActiveEventSubscribers}\n" +
                        $"Pedidos IPC: {diag.TotalRequestsHandled} (rejeitados: {diag.RejectedRequests})\n\n" +
                        $"Últimas entradas:\n" +
                        string.Join(Environment.NewLine, diag.RecentWorkerLogs.TakeLast(12));
                    MessageBox.Show(this, summary, "Diagnóstico do Worker IPC", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "Diagnóstico do Worker", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
        }
    }

    private async Task SyncWithWorkerAsync(bool startIfStopped)
    {
        if (!workerModeActive || workerBridge is null || windowLifetimeCts.IsCancellationRequested)
            return;
        try
        {
            var snap = await workerBridge.ConnectAndSyncAsync(startIfStopped, windowLifetimeCts.Token);
            if (snap is not null && !windowLifetimeCts.IsCancellationRequested)
            {
                panel.ApplyWorkerOperationalSnapshot(snap, workerBridge.LastRoundTripMs);
                try
                {
                    var selfUpd = await workerBridge.GetSelfUpdateStatusAsync(windowLifetimeCts.Token);
                    if (!windowLifetimeCts.IsCancellationRequested)
                        panel.ApplySelfUpdateStatus(selfUpd);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    panel.ApplySelfUpdateStatus(null);
                }
                _ = RefreshGovernanceAndNotificationsAsync();
                RefreshSelectedLogView();
                RefreshSelectedConsole(panel.Selected?.Data.Id);
                if (ExtensionsHost.Content is Views.ExtensionsView extSync)
                    extSync.OnInstancesOrWorkerStateChanged();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            panel.ApplyWorkerDisconnected($"Falha ao sincronizar com o Worker: {ex.Message}");
        }
    }

    private void HandleWorkerIpcEvent(IpcEventEnvelope evt)
    {
        if (!workerModeActive || windowLifetimeCts.IsCancellationRequested)
            return;

        switch (evt.Kind)
        {
            case IpcEventKind.SnapshotRefreshRequired:
                _ = SyncWithWorkerAsync(startIfStopped: false);
                break;

            case IpcEventKind.InstanceStateChanged:
            {
                var dto = WorkerBridgeService.DeserializePayload<InstanceRuntimeDto>(evt.PayloadJson);
                if (dto is not null)
                    panel.ApplyLifecycleSnapshot(WorkerBridgeService.ToRuntimeSnapshot(dto));
                break;
            }

            case IpcEventKind.ObservationUpdated:
            {
                var dto = WorkerBridgeService.DeserializePayload<InstanceObservationDto>(evt.PayloadJson);
                if (dto is not null)
                    panel.ApplyObservation(WorkerBridgeService.ToObservationSnapshot(dto));
                break;
            }

            case IpcEventKind.ConsoleUpdated:
                if (!string.IsNullOrEmpty(evt.TargetId) && panel.Selected?.Data.Id == evt.TargetId)
                    RefreshSelectedConsole(evt.TargetId);
                break;

            case IpcEventKind.LogBatchUpdated:
                if (!string.IsNullOrEmpty(evt.TargetId) && panel.Selected?.Data.Id == evt.TargetId)
                    RefreshSelectedLogView();
                break;

            case IpcEventKind.WorkerStatusChanged:
            {
                var st = WorkerBridgeService.DeserializePayload<WorkerStatusDto>(evt.PayloadJson);
                if (st is not null)
                    panel.ApplyWorkerStatus(st, workerBridge?.LastRoundTripMs);
                break;
            }

            case IpcEventKind.UpdatesChanged:
            {
                var sum = WorkerBridgeService.DeserializePayload<DashboardUpdateSummary>(evt.PayloadJson);
                if (sum is not null)
                    panel.ApplyUpdateSummary(sum);
                if (ExtensionsHost.Content is Views.ExtensionsView extUpd)
                    extUpd.OnInstancesOrWorkerStateChanged();
                break;
            }

            case IpcEventKind.MaintenanceUpdated:
                if (AutomationsHost.Content is Views.AutomationsView auto)
                    auto.RefreshAllViews();
                break;

            case IpcEventKind.AutomationsChanged:
                _ = RefreshPersistedActivityFeedAsync();
                break;

            case IpcEventKind.SelfUpdateChanged:
            {
                var selfUpd = WorkerBridgeService.DeserializePayload<SelfUpdateStatusDto>(evt.PayloadJson);
                panel.ApplySelfUpdateStatus(selfUpd);
                break;
            }

            case IpcEventKind.NotificationsChanged:
                _ = RefreshNotificationCenterAsync();
                break;

            case IpcEventKind.SystemHealthChanged:
            {
                var h = WorkerBridgeService.DeserializePayload<SystemHealthSummaryDto>(evt.PayloadJson);
                panel.ApplySystemHealth(h, isDataFresh: true);
                break;
            }

            case IpcEventKind.SiteIntegrationsChanged:
            case IpcEventKind.AutomaticRetakeChanged:
                if (IntegrationsHost.Content is Views.IntegrationsView integView)
                    _ = integView.RefreshAsync();
                break;

            case IpcEventKind.GovernanceSettingsChanged:
                _ = RefreshGovernanceAndNotificationsAsync();
                break;
        }
    }

    private void ScrollConsoleToBottomIfAuto()
    {
        if (panel.IsConsoleAutoScrollEnabled && panel.IsServerDetailActive && ConsoleList.Items.Count > 0)
            ConsoleList.ScrollIntoView(ConsoleList.Items[^1]);
    }

    private void RefreshAvailableCfgs()
    {
        if (rconService is null) return;
        var cfgs = rconService.ListAvailableCfgFiles().ToList();
        if (panel.Selected is not null)
        {
            string ownCfg = ServerConfigGenerator.GetConfigFileName(panel.Selected.Data.Id);
            if (!cfgs.Contains(ownCfg, StringComparer.OrdinalIgnoreCase))
                cfgs.Insert(0, ownCfg);
        }
        panel.AvailableCfgs = cfgs;
    }

    private void OnInstanceTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source == InstanceTabs && InstanceTabs.SelectedIndex == 1)
            RefreshAvailableCfgs();
    }

    private void OnSystemTimeChanged(object? sender, EventArgs e)
    {
        if (automationScheduler is not null)
            _ = automationScheduler.NotifyTimeOrSystemResumeAsync();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && automationScheduler is not null)
            _ = automationScheduler.NotifyTimeOrSystemResumeAsync();
    }

    private void StartOptionalDispatcherTelemetryProbe()
    {
        string? logPath = Environment.GetEnvironmentVariable("CS2SERVERS_METRICS_LOG");
        if (string.IsNullOrWhiteSpace(logPath)) return;

        telemetryCts = new CancellationTokenSource();
        var token = telemetryCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                string? dir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                if (!File.Exists(logPath))
                    await File.WriteAllTextAsync(logPath, "timestampUtc,dispatchNormalMs,dispatchInputMs,cpuPct,privMiB,wsMiB,threads,activeInstances\n", token);

                using var proc = Process.GetCurrentProcess();
                proc.Refresh();
                var prevCpu = proc.TotalProcessorTime;
                var wall = Stopwatch.StartNew();
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

                while (await timer.WaitForNextTickAsync(token))
                {
                    int activeCount = 0;
                    var normalSw = Stopwatch.StartNew();
                    await Dispatcher.InvokeAsync(() =>
                    {
                        normalSw.Stop();
                        activeCount = panel.VisibleInstances.Count(v =>
                            v.IsProfileMode && v.LifecycleState is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready);
                    }, DispatcherPriority.Normal, token);

                    var inputSw = Stopwatch.StartNew();
                    await Dispatcher.InvokeAsync(() => inputSw.Stop(), DispatcherPriority.Input, token);

                    double elapsedSec = Math.Max(0.05, wall.Elapsed.TotalSeconds);
                    wall.Restart();
                    proc.Refresh();
                    var curCpu = proc.TotalProcessorTime;
                    double cpuPct = Math.Clamp((curCpu - prevCpu).TotalSeconds / (elapsedSec * Environment.ProcessorCount) * 100.0, 0.0, 100.0);
                    prevCpu = curCpu;
                    double privMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
                    double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                    int threads = proc.Threads.Count;

                    string line = string.Create(
                        System.Globalization.CultureInfo.InvariantCulture,
                        $"{DateTimeOffset.UtcNow:O},{normalSw.Elapsed.TotalMilliseconds:F3},{inputSw.Elapsed.TotalMilliseconds:F3},{cpuPct:F2},{privMb:F2},{wsMb:F2},{threads},{activeCount}\n");
                    await File.AppendAllTextAsync(logPath, line, token);
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        }, token);
    }

    private void DisposeLifecycle()
    {
        if (!workerModeActive)
        {
            SystemEvents.TimeChanged -= OnSystemTimeChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
        telemetryCts?.Cancel();
        telemetryCts?.Dispose();
        telemetryCts = null;
        windowLifetimeCts.Cancel();
        windowLifetimeCts.Dispose();
        logFlushTimer?.Stop();
        metricsTimer?.Stop();

        if (workerBridge is not null)
        {
            try { workerBridge.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
        }

        if (lifecycle is not null && lifecycleSnapshotHandler is not null)
            lifecycle.SnapshotChanged -= lifecycleSnapshotHandler;
        if (observation is not null)
        {
            if (observationUpdatedHandler is not null) observation.ObservationUpdated -= observationUpdatedHandler;
            if (logBatchReadyHandler is not null) observation.LogBatchReady -= logBatchReadyHandler;
            if (managerMetricsUpdatedHandler is not null) observation.ManagerMetricsUpdated -= managerMetricsUpdatedHandler;
        }
        if (rconService is not null)
        {
            if (consoleUpdatedHandler is not null) rconService.ConsoleUpdated -= consoleUpdatedHandler;
            if (rconActivityHandler is not null) rconService.RconActivityObserved -= rconActivityHandler;
        }
        if (autoRecovery is not null && recoveryEventHandler is not null)
            autoRecovery.RecoveryEventRecorded -= recoveryEventHandler;
        if (automationScheduler is not null && automationHistoryHandler is not null)
            automationScheduler.HistoryChanged -= automationHistoryHandler;
        if (automationScheduler is not null && schedulerPluginTickHandler is not null)
            automationScheduler.PeriodicTickAsync -= schedulerPluginTickHandler;
        if (pluginAutoUpdate is not null && pluginUpdateStateChangedHandler is not null)
            pluginAutoUpdate.StateChanged -= pluginUpdateStateChangedHandler;
        if (maintenanceOrchestrator is not null && maintenanceStateChangedHandler is not null)
            maintenanceOrchestrator.StateChanged -= maintenanceStateChangedHandler;
        if (centralUpdateCoordinator is not null && centralUpdateStateChangedHandler is not null)
            centralUpdateCoordinator.StateChanged -= centralUpdateStateChangedHandler;
        if (centralUpdateCoordinator is not null)
        {
            try { centralUpdateCoordinator.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
        if (localSiteIntegrationSync is not null)
        {
            try { localSiteIntegrationSync.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
            localSiteIntegrationSync = null;
        }
        if (pluginAutoUpdate is not null)
        {
            try { pluginAutoUpdate.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
        if (maintenanceOrchestrator is not null)
        {
            try { maintenanceOrchestrator.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
        if (panelSelectedChangedHandler is not null)
            panel.SelectedChanged -= panelSelectedChangedHandler;
        if (panelConsoleFilterChangedHandler is not null)
            panel.ConsoleFilterChanged -= panelConsoleFilterChangedHandler;
        if (panelWorkerStateUpdatedHandler is not null)
            panel.WorkerStateUpdated -= panelWorkerStateUpdatedHandler;
        if (panelSelfUpdateStatusUpdatedHandler is not null)
            panel.SelfUpdateStatusUpdated -= panelSelfUpdateStatusUpdatedHandler;
        if (panelGovernanceStateUpdatedHandler is not null)
            panel.GovernanceStateUpdated -= panelGovernanceStateUpdatedHandler;

        if (automationScheduler is not null)
        {
            try { automationScheduler.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
        autoRecovery?.Dispose();
        rconService?.Dispose();
        if (observation is not null)
        {
            try { observation.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
        if (lifecycle is not null)
        {
            try { lifecycle.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
        sharedAutomationHttp?.Dispose();
    }

    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        var activeMod = EnumerateInstantiatedModuleViews().FirstOrDefault(m => m.HasActiveOperation);
        if (activeMod is not null)
        {
            activeMod.CancelActiveOperation();
            e.Cancel = true;
            MessageBox.Show(
                this,
                $"Existe uma operação em curso ({activeMod.ActiveOperationDescription}). Foi solicitado o cancelamento seguro; aguarde a conclusão antes de fechar.",
                "Operação em curso",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        if (!ConfirmLeaveSettingsIfDirty())
        {
            e.Cancel = true;
            return;
        }

        if (workerModeActive)
        {
            if (workerBridge is not null && panel.IsWorkerConnected && IsVisible)
            {
                int workerActiveCount = panel.VisibleInstances.Count(v =>
                    v.IsProfileMode && v.LifecycleState is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready);
                bool hasMaint = panel.IsMaintenanceActive;
                var dlg = new CloseActionDialog(
                    workerActiveCount,
                    panel.AutonomousSettings.ContinueAfterUiClose,
                    hasMaint,
                    panel.ActiveMaintenanceStatusText)
                { Owner = this };

                dlg.ShowDialog();
                switch (dlg.SelectedChoice)
                {
                    case WorkerCloseChoice.Cancel:
                        e.Cancel = true;
                        return;

                    case WorkerCloseChoice.CloseUiOnly:
                        return;

                    case WorkerCloseChoice.StopWorkerKeepServers:
                        e.Cancel = true;
                        Shell.IsEnabled = false;
                        try
                        {
                            await workerBridge.ShutdownWorkerAsync(stopServers: false, "Paragem do Worker pedida no fecho da interface");
                        }
                        catch { }
                        finally { Shell.IsEnabled = true; }
                        Closing -= OnWindowClosing;
                        Close();
                        return;

                    case WorkerCloseChoice.StopServersAndWorker:
                        if (hasMaint && MessageBox.Show(
                            this,
                            $"Existe manutenção crítica em curso ('{panel.ActiveMaintenanceStatusText}'). Deseja mesmo parar os servidores e o Worker?",
                            "Confirmar paragem crítica",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Warning) != MessageBoxResult.Yes)
                        {
                            e.Cancel = true;
                            return;
                        }
                        e.Cancel = true;
                        Shell.IsEnabled = false;
                        try
                        {
                            await workerBridge.ShutdownWorkerAsync(stopServers: true, "Paragem completa pedida no fecho da interface");
                        }
                        catch { }
                        finally { Shell.IsEnabled = true; }
                        Closing -= OnWindowClosing;
                        Close();
                        return;
                }
            }
            return;
        }

        if (lifecycle is null) return;
        var active = panel.VisibleInstances
            .Where(v => v.IsProfileMode && v.LifecycleState is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
            .ToArray();
        if (active.Length == 0) return;

        var answer = MessageBox.Show(
            this,
            $"Existem {active.Length} instância(s) em execução. Deseja pará-las antes de fechar o gestor?",
            "Instâncias ativas",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel)
        {
            e.Cancel = true;
            return;
        }
        if (answer == MessageBoxResult.Yes)
        {
            e.Cancel = true;
            Shell.IsEnabled = false;
            try
            {
                await lifecycle.HandleManagerCloseAsync(
                    ManagerCloseChoice.StopServers,
                    id => autoRecovery?.MarkIntentionalStop(id));
            }
            finally { Shell.IsEnabled = true; }
            Closing -= OnWindowClosing;
            Close();
        }
        else if (answer == MessageBoxResult.No)
        {
            await lifecycle.HandleManagerCloseAsync(ManagerCloseChoice.KeepServersRunning);
        }
    }

    private async Task RunProfile(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        Shell.IsEnabled = false;
        try { await action(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        {
            MessageBox.Show(this, ex is System.Text.Json.JsonException ? "JSON inválido. Pode recuperar a cópia anterior." : ex.Message,
                "Não foi possível concluir", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { Shell.IsEnabled = true; busy = false; }
    }

    private async void ShowProfile()
    {
        editingProfile = true;
        panel.AccessModeText = "Perfil V2 · editável";
        _ = RefreshCs2BaseSummaryAsync();
        string? selected = panel.Selected?.Data.Id;
        var activeEntries = ProfileStore.Entries(snapshot!).OfType<JsonObject>()
            .Where(e => e["archived"]?.GetValue<bool>() != true)
            .ToArray();
        var entries = activeEntries.Select(e => ProfileStore.ToInstance(e)).ToArray();
        var passwordFlags = activeEntries.ToDictionary(
            e => e["id"]!.GetValue<string>(),
            e => !string.IsNullOrEmpty((e["config"] as JsonObject)?["password"]?.GetValue<string>()),
            StringComparer.Ordinal);
        var customOptionsLookupMap = activeEntries.ToDictionary(
            e => e["id"]!.GetValue<string>(),
            e => (e["config"] as JsonObject)?["customOptions"]?.GetValue<string>(),
            StringComparer.Ordinal);

        if (observation is not null)
        {
            foreach (var entry in entries)
                observation.RegisterInstanceCapacity(entry.Id, entry.MaxPlayers);
        }

        panel.ShowProfile(
            store.CatalogPath,
            entries,
            id => lifecycle?.GetSnapshot(id) ?? InstanceRuntimeSnapshot.Initial(id),
            id => observation?.GetObservation(id) ?? new InstanceObservationSnapshot(
                id, null, ObservationConfidence.Unknown, null, ObservationConfidence.Unknown, null, ObservationConfidence.Unknown,
                new PlayerCountObservation(null, 12, ObservationConfidence.Unknown, "Desconhecido")),
            port => connectionDiagnostics.GetLocalConnection(port),
            id => passwordFlags.GetValueOrDefault(id),
            id => customOptionsLookupMap.GetValueOrDefault(id));

        panel.Selected = panel.VisibleInstances.FirstOrDefault(e => e.Data.Id == selected) ?? panel.VisibleInstances.FirstOrDefault();
        if (ExtensionsHost.Content is Views.ExtensionsView extProf)
            extProf.OnInstancesOrWorkerStateChanged();

        if (workerModeActive)
        {
            if (automationScheduler is not null && !automationScheduler.IsInitialized)
                await automationScheduler.InitializeAsync(startTimer: false);
            bool startWorker = !workerSyncStarted;
            workerSyncStarted = true;
            _ = SyncWithWorkerAsync(startIfStopped: startWorker);
        }
        else
        {
            if (lifecycle is not null)
            {
                var reconciled = await lifecycle.ReconcileAllAsync(entries.Select(e => (e.Id, e.Port)).ToArray());
                foreach (var snap in reconciled.Values)
                    panel.ApplyLifecycleSnapshot(snap);
            }
            if (observation is not null)
            {
                string[] ids = entries.Select(e => e.Id).ToArray();
                await Task.Run(() => observation.SampleActiveInstancesAndManager(ids));
            }
            if (automationScheduler is not null)
            {
                if (!automationScheduler.IsInitialized)
                    await automationScheduler.InitializeAsync();
                else
                    await automationScheduler.NotifyTimeOrSystemResumeAsync();
            }
            if (maintenanceOrchestrator is not null)
                await maintenanceOrchestrator.InitializeAndRecoverAsync();
            if (pluginAutoUpdate is not null && editingProfile)
                await pluginAutoUpdate.InitializeAndRecoverAsync();
            if (centralUpdateCoordinator is not null && editingProfile)
            {
                await centralUpdateCoordinator.InitializeAsync();
                RefreshDashboardUpdatesFromCoordinator();
            }
        }
        _ = RefreshPersistedActivityFeedAsync();
        _ = RefreshWorkshopArtworkListAsync();

        if (!firstRunChecked)
        {
            firstRunChecked = true;
            var install = Installation.TryCreate(InstallationPathStore.SelectedRoot, out _);
            bool baseVerified = install is not null && (await install.InspectAsync()).IsBaseVerified;
            string profileDir = AppMetadata.GetProfileDirectory();
            if (AppMetadata.ShouldShowFirstRun(profileDir, entries.Length, baseVerified))
            {
                var wizard = new FirstRunWindow { Owner = this };
                wizard.ShowDialog();
                AppMetadata.MarkFirstRunCompleted(profileDir);
                switch (wizard.SelectedAction)
                {
                    case FirstRunAction.ConfigureNewBase:
                    case FirstRunAction.SelectExistingBase:
                        OpenInstallation(this, new RoutedEventArgs());
                        break;
                    case FirstRunAction.CreateInstance:
                        CreateInstance(this, new RoutedEventArgs());
                        break;
                    case FirstRunAction.ExploreDemo:
                        UseDemo(this, new RoutedEventArgs());
                        break;
                }
            }
        }
    }

    private async void OpenProfile(object sender, RoutedEventArgs e) =>
        await RunProfile(async () =>
        {
            snapshot = await store.ReadAsync();
            ShowProfile();
            panel.AddActivity("Perfil V2 carregado.");
        });

    private async Task SaveDocument(JsonObject document)
    {
        snapshot = await Task.Run(() => store.SaveAsync(snapshot!, document));
        ShowProfile();
        if (workerModeActive && workerBridge is not null)
        {
            try
            {
                var updated = await workerBridge.ReloadProfilesAsync(windowLifetimeCts.Token);
                panel.ApplyWorkerOperationalSnapshot(updated, workerBridge.LastRoundTripMs);
            }
            catch { }
        }
    }

    private async void ImportProfile(object sender, RoutedEventArgs e)
    {
        if (editingProfile) { MessageBox.Show(this, "Abra primeiro um catálogo externo ou a demonstração."); return; }
        string path = panel.IsDemo ? Path.Combine(AppContext.BaseDirectory, "Demo", "instances-4.json") : panel.Source;
        if (MessageBox.Show(this, "Adicionar uma cópia deste catálogo ao perfil V2?", "Importar", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await RunProfile(async () =>
        {
            var imported = await ProfileStore.ImportAsync(path);
            snapshot = await store.ReadAsync();
            var doc = (JsonObject)snapshot.Document.DeepClone();
            foreach (var item in imported) ((JsonArray)doc["instances"]!).Add(item!.DeepClone());
            await SaveDocument(doc);
        });
    }

    private bool RequireProfile()
    {
        if (editingProfile && snapshot is not null) return true;
        MessageBox.Show(this, "Use Importar cópia para guardar no perfil V2 antes de editar.");
        return false;
    }

    private async void CreateInstance(object sender, RoutedEventArgs e)
    {
        if (!RequireProfile()) return;
        var entry = ProfileStore.NewInstance();
        var used = ProfileStore.Entries(snapshot!).OfType<JsonObject>().Where(x => x["archived"]?.GetValue<bool>() != true)
            .Select(x => ProfileStore.ToInstance(x).Port).ToHashSet();
        int port = Enumerable.Range(27015, 65535 - 27015 + 1).FirstOrDefault(p => !used.Contains(p));
        entry["config"]!["port"] = port == 0 ? 27015 : port;
        await EditDraft(entry, null);
    }

    private async void EditInstance(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null) return;
        await EditInstanceByIdAsync(panel.Selected.Data.Id);
    }

    private async Task EditInstanceByIdAsync(string id)
    {
        if (!RequireProfile()) return;
        var entry = ProfileStore.Entries(snapshot!).OfType<JsonObject>().FirstOrDefault(x => x["id"]?.GetValue<string>() == id);
        if (entry is null) return;
        await EditDraft((JsonObject)entry.DeepClone(), id);
    }

    private static bool RequiresRestart(JsonObject before, JsonObject after)
    {
        var b = ServerConfigGenerator.ExtractLaunchProfile(before);
        var a = ServerConfigGenerator.ExtractLaunchProfile(after);
        return b.Instance.Hostname != a.Instance.Hostname
            || b.Instance.Map != a.Instance.Map
            || b.Instance.GameMode != a.Instance.GameMode
            || b.Instance.Port != a.Instance.Port
            || b.Instance.MaxPlayers != a.Instance.MaxPlayers
            || b.Instance.Tickrate != a.Instance.Tickrate
            || b.Password != a.Password
            || b.CustomOptions != a.CustomOptions
            || b.Instance.WorkshopForceDownload != a.Instance.WorkshopForceDownload
            || !b.Instance.WorkshopAddonIds.SequenceEqual(a.Instance.WorkshopAddonIds);
    }

    private async Task EditDraft(JsonObject draft, string? id)
    {
        var original = (JsonObject)draft.DeepClone();
        bool restartAfterSave = false;
        var editor = new InstanceEditor(draft, id is not null, async result =>
        {
            if (id is not null && (workerModeActive || lifecycle is not null))
            {
                var state = workerModeActive
                    ? (panel.VisibleInstances.FirstOrDefault(v => v.Data.Id == id)?.LifecycleState ?? InstanceLifecycleState.Stopped)
                    : lifecycle!.GetSnapshot(id).State;
                bool active = state is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready or InstanceLifecycleState.Stopping;
                if (active && RequiresRestart(original, result))
                {
                    var confirm = MessageBox.Show(
                        this,
                        $"A instância '{result["name"]}' está em execução. Guardar estas alterações exige reiniciar o servidor para as aplicar.\n\nDeseja guardar e reiniciar agora?",
                        "Reinício necessário",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    if (confirm != MessageBoxResult.Yes)
                        throw new InvalidOperationException("Alteração cancelada: a instância ativa não foi reiniciada.");
                    restartAfterSave = true;
                }
            }

            var doc = (JsonObject)snapshot!.Document.DeepClone();
            var entries = (JsonArray)doc["instances"]!;
            if (id is null) entries.Add(result.DeepClone());
            else
            {
                int index = entries.ToList().FindIndex(x => x!["id"]!.GetValue<string>() == id);
                entries[index] = result.DeepClone();
            }
            if (id is not null && backupService is not null)
            {
                try
                {
                    await backupService.CreateRecoveryPointAsync($"Pré-edição-{id}", BackupComponents.Instances | BackupComponents.ServerCfgs, id);
                }
                catch { }
            }

            await SaveDocument(doc);
        }) { Owner = this };

        if (editor.ShowDialog() == true && restartAfterSave && id is not null)
        {
            try
            {
                if (workerModeActive && workerBridge is not null)
                {
                    var rt = await workerBridge.RestartInstanceAsync(id, "Configuração editada");
                    panel.ApplyLifecycleSnapshot(WorkerBridgeService.ToRuntimeSnapshot(rt));
                }
                else if (lifecycle is not null)
                {
                    autoRecovery?.MarkIntentionalStop(id);
                    var launch = ServerConfigGenerator.ExtractLaunchProfile(editor.Result);
                    await lifecycle.RestartAsync(launch);
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, ex.Message, "Erro ao reiniciar", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        await Task.CompletedTask;
    }

    private async void ArchiveInstance(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null) return;
        await ArchiveInstanceByIdAsync(panel.Selected.Data.Id);
    }

    private async Task ArchiveInstanceByIdAsync(string id)
    {
        if (!RequireProfile()) return;
        if (workerModeActive || lifecycle is not null)
        {
            var state = workerModeActive
                ? (panel.VisibleInstances.FirstOrDefault(v => v.Data.Id == id)?.LifecycleState ?? InstanceLifecycleState.Stopped)
                : lifecycle!.GetSnapshot(id).State;
            if (state == InstanceLifecycleState.ExternalConflict)
            {
                MessageBox.Show(this, "Existe um processo ou porta em conflito cuja identidade não foi confirmada. Resolva o conflito antes de arquivar.", "Conflito externo", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (state is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready or InstanceLifecycleState.Stopping)
            {
                if (MessageBox.Show(this, "Esta instância está ativa. Deseja pará-la antes de arquivar?", "Arquivar", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                if (workerModeActive && workerBridge is not null)
                    await workerBridge.StopInstanceAsync(id, "Paragem antes de arquivar");
                else if (lifecycle is not null)
                {
                    autoRecovery?.MarkIntentionalStop(id);
                    await lifecycle.StopAsync(id);
                }
            }
        }
        if (MessageBox.Show(this, "Arquivar esta instância? A configuração será conservada.", "Arquivar", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await ChangeArchive(id, true);
        panel.AddActivity($"Instância arquivada: {id}.", "Perfil");
    }

    private async Task ChangeArchive(string id, bool archived) => await RunProfile(async () =>
    {
        var doc = (JsonObject)snapshot!.Document.DeepClone();
        ((JsonArray)doc["instances"]!).OfType<JsonObject>().Single(x => x["id"]!.GetValue<string>() == id)["archived"] = archived;
        await SaveDocument(doc);
    });

    private async void RestoreInstance(object sender, RoutedEventArgs e)
    {
        if (!RequireProfile()) return;
        var archived = ProfileStore.Entries(snapshot!).OfType<JsonObject>().Where(x => x["archived"]?.GetValue<bool>() == true).ToArray();
        var list = new ListBox { ItemsSource = archived.Select(x => x["id"]!.GetValue<string>()).ToArray(), MinHeight = 120 };
        var button = new Button { Content = "Restaurar selecionada", Padding = new Thickness(12), Margin = new Thickness(0, 8, 0, 0) };
        var body = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(button, Dock.Bottom); body.Children.Add(button); body.Children.Add(list);
        var dialog = new Window { Title = "Instâncias arquivadas", Width = 430, Height = 300, Content = body, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        button.Click += (_, _) => { if (list.SelectedItem is not null) dialog.DialogResult = true; };
        if (dialog.ShowDialog() == true) await ChangeArchive((string)list.SelectedItem, false);
    }

    private async void RecoverProfile(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Recuperar a versão anterior do perfil V2? A versão atual será conservada num ficheiro separado.", "Recuperar", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await RunProfile(async () => { snapshot = await Task.Run(store.RecoverAsync); ShowProfile(); });
    }

    private InstanceLaunchProfile? GetLaunchProfileById(string id)
    {
        if (!RequireProfile() || snapshot is null) return null;
        var entry = ProfileStore.Entries(snapshot).OfType<JsonObject>().FirstOrDefault(x => x["id"]?.GetValue<string>() == id);
        return entry is null ? null : ServerConfigGenerator.ExtractLaunchProfile(entry);
    }

    private async void StartSelectedInstance(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null) return;
        await StartInstanceByIdAsync(panel.Selected.Data.Id);
    }

    private async Task StartInstanceByIdAsync(string id)
    {
        if (workerModeActive && workerBridge is not null)
        {
            string name = panel.VisibleInstances.FirstOrDefault(v => v.Data.Id == id)?.Data.Name ?? id;
            try
            {
                var rt = await workerBridge.StartInstanceAsync(id, "Pedido pela interface Desktop");
                panel.ApplyLifecycleSnapshot(WorkerBridgeService.ToRuntimeSnapshot(rt));
                panel.AddActivity($"Arranque pedido ao Worker: {name}.", "Ciclo de vida", id);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
            { MessageBox.Show(this, ex.Message, "Não foi possível iniciar", MessageBoxButton.OK, MessageBoxImage.Warning); }
            return;
        }

        if (lifecycle is null) return;
        var profile = GetLaunchProfileById(id);
        if (profile is null) return;
        try
        {
            await lifecycle.StartAsync(profile);
            panel.AddActivity($"Arranque pedido: {profile.Instance.Name}.", "Ciclo de vida", profile.Instance.Id);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { MessageBox.Show(this, ex.Message, "Não foi possível iniciar", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void StopSelectedInstance(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null) return;
        await StopInstanceByIdAsync(panel.Selected.Data.Id);
    }

    private async Task StopInstanceByIdAsync(string id)
    {
        if (!RequireProfile()) return;
        string name = panel.VisibleInstances.FirstOrDefault(v => v.Data.Id == id)?.Data.Name ?? id;
        if (workerModeActive && workerBridge is not null)
        {
            try
            {
                var rt = await workerBridge.StopInstanceAsync(id, "Paragem pedida pela interface Desktop");
                panel.ApplyLifecycleSnapshot(WorkerBridgeService.ToRuntimeSnapshot(rt));
                panel.AddActivity($"Paragem pedida ao Worker: {name}.", "Ciclo de vida", id);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
            { MessageBox.Show(this, ex.Message, "Não foi possível parar", MessageBoxButton.OK, MessageBoxImage.Warning); }
            return;
        }

        if (lifecycle is null) return;
        try
        {
            autoRecovery?.MarkIntentionalStop(id);
            await lifecycle.StopAsync(id);
            panel.AddActivity($"Paragem pedida: {name}.", "Ciclo de vida", id);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { MessageBox.Show(this, ex.Message, "Não foi possível parar", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void RestartSelectedInstance(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null) return;
        await RestartInstanceByIdAsync(panel.Selected.Data.Id);
    }

    private async Task RestartInstanceByIdAsync(string id)
    {
        if (workerModeActive && workerBridge is not null)
        {
            string name = panel.VisibleInstances.FirstOrDefault(v => v.Data.Id == id)?.Data.Name ?? id;
            try
            {
                var rt = await workerBridge.RestartInstanceAsync(id, "Reinício pedido pela interface Desktop");
                panel.ApplyLifecycleSnapshot(WorkerBridgeService.ToRuntimeSnapshot(rt));
                panel.AddActivity($"Reinício pedido ao Worker: {name}.", "Ciclo de vida", id);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
            { MessageBox.Show(this, ex.Message, "Não foi possível reiniciar", MessageBoxButton.OK, MessageBoxImage.Warning); }
            return;
        }

        if (lifecycle is null) return;
        var profile = GetLaunchProfileById(id);
        if (profile is null) return;
        try
        {
            autoRecovery?.MarkIntentionalStop(profile.Instance.Id);
            await lifecycle.RestartAsync(profile);
            panel.AddActivity($"Reinício pedido: {profile.Instance.Name}.", "Ciclo de vida", profile.Instance.Id);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        { MessageBox.Show(this, ex.Message, "Não foi possível reiniciar", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void CopyLocalConnection(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null) return;
        CopyLocalConnectionFor(panel.Selected);
    }

    private void CopyLocalConnectionFor(InstanceViewModel target)
    {
        var info = connectionDiagnostics.GetLocalConnection(target.Data.Port);
        target.ApplyLocalConnection(info);
        Clipboard.SetText(info.ConsoleCommand);
        panel.ClipboardNotice = $"Ligação local copiada: {info.ConsoleCommand}";
        panel.AddActivity($"Ligação local copiada ({target.Data.Name}).", "Ligação", target.Data.Id);
    }

    private async Task RefreshSelectedInstanceContextAsync()
    {
        var sel = panel.Selected;
        if (sel is null || windowLifetimeCts.IsCancellationRequested) return;

        var alerts = new List<string>();
        if (sel.HasSlotMismatch || !string.IsNullOrWhiteSpace(sel.RuntimeAlertText))
            alerts.Add(sel.RuntimeAlertText);
        if (sel.IsReconciledWithoutStdio)
            alerts.Add("Reconciliado após reabertura: registos stdout/stderr anteriores indisponíveis.");
        if (!string.IsNullOrWhiteSpace(sel.StateMessage) && sel.IsAttentionState)
            alerts.Add(sel.StateMessage);
        panel.SelectedInstanceAlertsText = alerts.Count > 0
            ? string.Join(Environment.NewLine, alerts)
            : "Sem alertas ativos para esta instância.";

        if (automationScheduler is not null)
        {
            try
            {
                var nextTask = automationScheduler.GetTasksSnapshot()
                    .Where(t => t.IsEnabled && t.NextRunUtc.HasValue &&
                        (t.TargetScope == AutomationTargetScope.SharedBase ||
                         t.TargetInstanceIds.Contains(sel.Data.Id, StringComparer.Ordinal)))
                    .OrderBy(t => t.NextRunUtc!.Value)
                    .FirstOrDefault();

                panel.SelectedNextAutomationText = nextTask is null
                    ? "Nenhuma tarefa agendada"
                    : $"{nextTask.Name} · {nextTask.NextRunUtc!.Value.ToLocalTime():dd/MM HH:mm}";
            }
            catch
            {
                panel.SelectedNextAutomationText = "Estado de agendamento indisponível";
            }
        }

        try
        {
            var backups = await backupMetadataStore.LoadIndexAsync(windowLifetimeCts.Token);
            var latestBackup = backups
                .Where(b => b.Mode == BackupMode.Full || b.InstanceIds.Contains(sel.Data.Id, StringComparer.Ordinal))
                .OrderByDescending(b => b.CreatedAtUtc)
                .FirstOrDefault();

            panel.SelectedLastBackupText = latestBackup is null
                ? "Nenhum backup aplicável registado"
                : $"{latestBackup.Name} ({latestBackup.CreatedAtUtc.ToLocalTime():dd/MM HH:mm})";
        }
        catch
        {
            panel.SelectedLastBackupText = "Indisponível";
        }

        try
        {
            var install = Installation.TryCreate(InstallationPathStore.SelectedRoot, out _);
            if (install is null)
            {
                panel.FrameworksSummaryText = "Base CS2 não configurada";
                return;
            }
            var fw = await new FrameworkManagerService(sharedAutomationHttp).InspectAsync(install, null, windowLifetimeCts.Token);
            var installed = fw.Where(f => f.IsInstalled).Select(f => $"{f.DisplayName} {f.InstalledVersion ?? ""}".Trim()).ToArray();
            panel.FrameworksSummaryText = installed.Length == 0
                ? "Nenhum instalado na base"
                : string.Join(" · ", installed);
        }
        catch
        {
            panel.FrameworksSummaryText = "Desconhecido";
        }
    }

    private async Task RefreshWorkshopArtworkListAsync()
    {
        if (sharedWorkshopService is null || windowLifetimeCts.IsCancellationRequested) return;
        string? root = Installation.TryCreate(InstallationPathStore.SelectedRoot, out _)?.Root;
        await panel.RefreshWorkshopArtworksAsync(root, sharedWorkshopService, windowLifetimeCts.Token);
    }

    private async Task RefreshPersistedActivityFeedAsync()
    {
        if (windowLifetimeCts.IsCancellationRequested) return;
        var items = new List<ActivityItem>();

        try
        {
            var backups = await backupMetadataStore.LoadHistoryAsync(windowLifetimeCts.Token);
            foreach (var b in backups.TakeLast(4))
                items.Add(new ActivityItem(b.FinishedUtc, "Backup", $"{b.Operation} ({b.BackupName}): {b.Status}"));
        }
        catch { }

        if (automationScheduler is not null)
        {
            try
            {
                foreach (var a in automationScheduler.GetHistorySnapshot().TakeLast(4))
                    items.Add(new ActivityItem(a.FinishedUtc, "Automatização", $"{a.TaskName}: {a.Message}"));
            }
            catch { }
        }

        try
        {
            var install = Installation.TryCreate(InstallationPathStore.SelectedRoot, out _);
            if (install is not null)
            {
                var installHistory = await install.HistoryAsync();
                foreach (var ih in installHistory.TakeLast(3))
                    items.Add(new ActivityItem(ih.Finished, "Base CS2", $"{ih.Status}: {ih.Message}"));

                var extHistory = await new ExtensionHistoryStore().LoadAsync(install.Root, windowLifetimeCts.Token);
                foreach (var eh in extHistory.TakeLast(3))
                    items.Add(new ActivityItem(eh.TimestampUtc, "Extensões", $"{eh.Operation} {eh.Target}: {eh.Status}"));
            }
        }
        catch { }

        if (!windowLifetimeCts.IsCancellationRequested && items.Count > 0)
            panel.MergePersistedActivities(items);
    }

    private async void CheckExternalConnection(object sender, RoutedEventArgs e)
    {
        var selected = panel.Selected;
        if (selected is null) return;
        bool running = selected.LifecycleState is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready;
        var diag = await connectionDiagnostics.DiagnoseExternalAsync(selected.Data.Port, running);
        selected.ApplyExternalDiagnostic(diag);
    }

    private void TogglePauseLogs(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null || observation is null) return;
        var logStore = observation.GetOrCreateLogStore(panel.Selected.Data.Id);
        logStore.IsPaused = !logStore.IsPaused;
        RefreshSelectedLogView();
    }

    private void CopyInstanceLogs(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null || observation is null) return;
        var snap = observation.GetOrCreateLogStore(panel.Selected.Data.Id).GetSnapshot(panel.LogQuery);
        string text = string.Join(Environment.NewLine, snap.Entries.Select(entry => entry.Formatted));
        if (!string.IsNullOrEmpty(text))
        {
            Clipboard.SetText(text);
            panel.ClipboardNotice = $"Registos copiados ({snap.Entries.Count} linha(s)).";
        }
    }

    private void ClearInstanceLogs(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null || observation is null) return;
        observation.GetOrCreateLogStore(panel.Selected.Data.Id).ClearDisplay();
        RefreshSelectedLogView();
    }

    // Etapa 08 — Consola RCON, ações rápidas e jogadores

    private async Task ExecuteRconAsync(string command)
    {
        var sel = panel.Selected;
        if (sel is null) return;
        if (workerModeActive && workerBridge is not null)
        {
            try
            {
                var resp = await workerBridge.SendRconAsync(sel.Data.Id, command);
                await RefreshRemoteConsoleAsync(sel.Data.Id);
                if (!resp.Succeeded && !string.IsNullOrWhiteSpace(resp.ErrorMessage))
                    MessageBox.Show(this, resp.ErrorMessage, "Comando RCON", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or TimeoutException)
            {
                MessageBox.Show(this, ex.Message, "Comando RCON", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (rconService is null) return;
        try
        {
            await rconService.SendCommandAsync(sel.Data.Id, sel.Data.Port, command);
            if (ConsoleList.Items.Count > 0)
                ConsoleList.ScrollIntoView(ConsoleList.Items[^1]);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            MessageBox.Show(this, ex.Message, "Comando RCON", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SendRconCommand(object sender, RoutedEventArgs e)
    {
        string cmd = panel.ConsoleCommandInput;
        if (string.IsNullOrWhiteSpace(cmd)) return;
        panel.ConsoleCommandInput = "";
        panel.ResetHistoryNavigation();
        await ExecuteRconAsync(cmd);
    }

    private void OnRconCommandKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            SendRconCommand(sender, e);
        }
        else if (e.Key == Key.Up)
        {
            if (panel.NavigateHistoryUp())
            {
                RconCommandInput.CaretIndex = RconCommandInput.Text.Length;
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Down)
        {
            if (panel.NavigateHistoryDown())
            {
                RconCommandInput.CaretIndex = RconCommandInput.Text.Length;
                e.Handled = true;
            }
        }
    }

    private void CopyConsoleOutput(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null) return;
        string text = string.Join(Environment.NewLine, panel.FilteredConsoleLines.Select(l => l.FormattedText));
        if (string.IsNullOrEmpty(text) && rconService is not null)
            text = rconService.ExportConsoleText(panel.Selected.Data.Id, panel.ConsoleQuery);
        if (!string.IsNullOrEmpty(text))
        {
            Clipboard.SetText(text);
            panel.ClipboardNotice = $"Consola copiada ({panel.FilteredConsoleLines.Count} linha(s)).";
        }
    }

    private void ClearConsoleOutput(object sender, RoutedEventArgs e)
    {
        if (panel.Selected is null) return;
        rconService?.ClearConsole(panel.Selected.Data.Id);
        observation?.GetOrCreateLogStore(panel.Selected.Data.Id).ClearDisplay();
        RefreshSelectedLogView();
        RefreshSelectedConsole(panel.Selected.Data.Id);
    }

    private async void QuickChangeMap(object sender, RoutedEventArgs e)
    {
        var sel = panel.Selected;
        if (sel is null) return;
        try
        {
            string cmd = RconCommandBuilder.BuildChangeLevel(panel.SelectedQuickMap);
            if (MessageBox.Show(this, $"Mudar o mapa de '{sel.Data.Name}' para '{panel.SelectedQuickMap.Trim()}'?\nOs jogadores ligados serão recarregados no novo mapa.", "Alterar mapa", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            await ExecuteRconAsync(cmd);
            panel.AddActivity($"Mapa alterado para {panel.SelectedQuickMap.Trim()}.", "RCON", sel.Data.Id);
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, "Mapa inválido", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void QuickRestartMatch(object sender, RoutedEventArgs e)
    {
        var sel = panel.Selected;
        if (sel is null) return;
        if (MessageBox.Show(this, $"Reiniciar a partida em '{sel.Data.Name}' (mp_restartgame 1)?", "Reiniciar partida", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await ExecuteRconAsync(RconCommandBuilder.BuildRestartMatch());
    }

    private async void QuickQueryStatus(object sender, RoutedEventArgs e)
    {
        await ExecuteRconAsync(RconCommandBuilder.BuildStatus());
    }

    private async void QuickExecCfg(object sender, RoutedEventArgs e)
    {
        var sel = panel.Selected;
        if (sel is null) return;
        try
        {
            string cmd = RconCommandBuilder.BuildExecCfg(panel.SelectedCfg);
            if (MessageBox.Show(this, $"Executar '{panel.SelectedCfg}' em '{sel.Data.Name}'?", "Executar CFG", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            await ExecuteRconAsync(cmd);
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, "CFG inválido", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void QuickSendSay(object sender, RoutedEventArgs e)
    {
        try
        {
            string cmd = RconCommandBuilder.BuildSay(panel.SayMessageInput);
            panel.SayMessageInput = "";
            await ExecuteRconAsync(cmd);
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, "Mensagem inválida", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RefreshPlayers(object sender, RoutedEventArgs e)
    {
        var sel = panel.Selected;
        if (sel is null) return;
        if (workerModeActive && workerBridge is not null)
        {
            try
            {
                var dto = await workerBridge.QueryPlayersAsync(sel.Data.Id);
                panel.ApplyRemotePlayers(sel.Data.Id, dto);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
            {
                sel.SetPlayersQueryError(ex.Message);
                MessageBox.Show(this, ex.Message, "Consulta de jogadores", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (rconService is null) return;
        try
        {
            var result = await rconService.QueryPlayersAsync(sel.Data.Id, sel.Data.Port);
            sel.ApplyPlayerQueryResult(result);
            panel.RefreshPlayersFilter();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            sel.SetPlayersQueryError(ex.Message);
            MessageBox.Show(this, ex.Message, "Consulta de jogadores", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void KickPlayer(object sender, RoutedEventArgs e)
    {
        var sel = panel.Selected;
        if (sel is null || sender is not Button { Tag: ConnectedPlayer player }) return;
        if (workerModeActive && workerBridge is not null)
        {
            try
            {
                if (MessageBox.Show(this, $"Expulsar o jogador '{player.Name}' (UserID {player.UserIdDisplay}) de '{sel.Data.Name}'?", "Expulsar jogador", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                var updated = await workerBridge.KickPlayerAsync(sel.Data.Id, player.SteamId ?? player.Name, "Expulso pelo administrador");
                panel.ApplyRemotePlayers(sel.Data.Id, updated);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
            {
                MessageBox.Show(this, ex.Message, "Expulsar jogador", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (rconService is null) return;
        try
        {
            string cmd = RconCommandBuilder.BuildKick(player, "Expulso pelo administrador");
            if (MessageBox.Show(this, $"Expulsar o jogador '{player.Name}' (UserID {player.UserIdDisplay}) de '{sel.Data.Name}'?", "Expulsar jogador", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;
            await ExecuteRconAsync(cmd);
            var updated = await rconService.QueryPlayersAsync(sel.Data.Id, sel.Data.Port);
            sel.ApplyPlayerQueryResult(updated);
            panel.RefreshPlayersFilter();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "Expulsar jogador", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void BanPlayer(object sender, RoutedEventArgs e)
    {
        var sel = panel.Selected;
        if (sel is null || sender is not Button { Tag: ConnectedPlayer player }) return;

        int? minutes = PromptBanDuration(player.Name);
        if (!minutes.HasValue) return;

        if (workerModeActive && workerBridge is not null)
        {
            try
            {
                string durLabel = minutes.Value == 0 ? "permanente" : $"{minutes.Value} minutos";
                if (MessageBox.Show(this, $"Confirmar banimento ({durLabel}) para '{player.Name}' (SteamID: {player.SteamIdDisplay}) em '{sel.Data.Name}'?", "Confirmar banimento", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
                var updated = await workerBridge.BanPlayerAsync(sel.Data.Id, player.SteamId ?? player.Name, minutes.Value);
                panel.ApplyRemotePlayers(sel.Data.Id, updated);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentOutOfRangeException or TimeoutException)
            {
                MessageBox.Show(this, ex.Message, "Banir jogador", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        if (rconService is null) return;
        try
        {
            string cmd = RconCommandBuilder.BuildBan(player, minutes.Value);
            string durLabel = minutes.Value == 0 ? "permanente" : $"{minutes.Value} minutos";
            if (MessageBox.Show(this, $"Confirmar banimento ({durLabel}) para '{player.Name}' (SteamID: {player.SteamIdDisplay}) em '{sel.Data.Name}'?", "Confirmar banimento", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            await ExecuteRconAsync(cmd);
            await ExecuteRconAsync("writeid");
            var updated = await rconService.QueryPlayersAsync(sel.Data.Id, sel.Data.Port);
            sel.ApplyPlayerQueryResult(updated);
            panel.RefreshPlayersFilter();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            MessageBox.Show(this, ex.Message, "Banir jogador", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private int? PromptBanDuration(string playerName)
    {
        var combo = new ComboBox { Margin = new Thickness(0, 8, 0, 12), SelectedIndex = 1 };
        var options = new (string Label, int Minutes)[]
        {
            ("15 minutos", 15),
            ("60 minutos (1 hora)", 60),
            ("1440 minutos (24 horas)", 1440),
            ("Permanente (0)", 0)
        };
        foreach (var opt in options) combo.Items.Add(opt.Label);

        var ok = new Button { Content = "Continuar", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8, 0, 0, 0) };
        var cancel = new Button { Content = "Cancelar", IsCancel = true, Padding = new Thickness(12, 6, 12, 6) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);

        var stack = new StackPanel { Margin = new Thickness(16) };
        stack.Children.Add(new TextBlock { Text = $"Duração do banimento para '{playerName}':", TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(combo);
        stack.Children.Add(buttons);

        var dialog = new Window
        {
            Title = "Banir jogador",
            Width = 360,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            Content = stack,
            ResizeMode = ResizeMode.NoResize
        };
        ok.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true && combo.SelectedIndex >= 0 ? options[combo.SelectedIndex].Minutes : null;
    }

    private void OpenHistory(object sender, RoutedEventArgs e)
    {
        NavigateToSection(NavSection.History);
    }

    private void OpenIntegrations(object sender, RoutedEventArgs e)
    {
        NavigateToSection(NavSection.Integrations);
    }

    private async Task<CS2Servers.Core.Integrations.SiteIntegrationSyncService> EnsureLocalSiteIntegrationSyncAsync(CancellationToken token)
    {
        if (localSiteIntegrationSync is null)
        {
            localSiteIntegrationSync = new CS2Servers.Core.Integrations.SiteIntegrationSyncService(
                AppMetadata.GetProfileDirectory(),
                () => panel.AllInstances
                    .Where(v => v.IsProfileMode)
                    .Select(v => new CS2Servers.Core.Integrations.SiteIntegrationInstanceInput(
                        v.Data.Id,
                        v.Data.Name,
                        v.Data.Port,
                        v.LifecycleState,
                        v.ConfirmedPlayersCount,
                        v.Data.MaxPlayers,
                        v.ConfirmedMapId))
                    .ToArray(),
                isWorkerOnlineProvider: () => false);
            await localSiteIntegrationSync.InitializeAsync(startBackgroundLoop: false, token);
        }
        return localSiteIntegrationSync;
    }

    private Views.IntegrationsView CreateIntegrationsView() => new(
        panel,
        async token => workerModeActive && workerBridge is not null
            ? await workerBridge.GetSiteIntegrationsAsync(token)
            : await (await EnsureLocalSiteIntegrationSyncAsync(token)).GetSnapshotAsync(token),
        async (req, token) => workerModeActive && workerBridge is not null
            ? await workerBridge.SaveSiteIntegrationAsync(req, token)
            : await (await EnsureLocalSiteIntegrationSyncAsync(token)).SaveSiteAsync(req, token),
        async (id, token) => workerModeActive && workerBridge is not null
            ? await workerBridge.DeleteSiteIntegrationAsync(id, token)
            : await (await EnsureLocalSiteIntegrationSyncAsync(token)).DeleteSiteAsync(id, token),
        async (id, paused, token) => workerModeActive && workerBridge is not null
            ? await workerBridge.SetSiteIntegrationPausedAsync(id, paused, token)
            : await (await EnsureLocalSiteIntegrationSyncAsync(token)).SetPausedAsync(id, paused, token),
        async (id, token) => workerModeActive && workerBridge is not null
            ? await workerBridge.TestSiteIntegrationAsync(id, token)
            : await (await EnsureLocalSiteIntegrationSyncAsync(token)).TestConnectionAsync(id, token),
        async (id, token) => workerModeActive && workerBridge is not null
            ? await workerBridge.SyncSiteIntegrationNowAsync(id, token)
            : await (await EnsureLocalSiteIntegrationSyncAsync(token)).SyncNowAsync(id, token: token),
        async (id, token) => workerModeActive && workerBridge is not null
            ? await workerBridge.RecoverSiteIntegrationSyncAsync(id, token)
            : await (await EnsureLocalSiteIntegrationSyncAsync(token)).RecoverSyncAsync(id, token),
        loadRetakeSnapshotAsync: async token =>
        {
            if (workerModeActive && workerBridge is not null)
                return await workerBridge.GetAutomaticRetakeSnapshotAsync(token);
            localRetakeStore ??= new CS2Servers.Core.Retake.AutomaticRetakeStore(AppMetadata.GetProfileDirectory());
            var doc = await localRetakeStore.LoadAsync(token);
            var instances = panel.AllInstances.Where(v => v.IsProfileMode).Select(v =>
            {
                var cfg = doc.Configs.FirstOrDefault(c => string.Equals(c.InstanceId, v.Data.Id, StringComparison.OrdinalIgnoreCase))
                    ?? CS2Servers.Contracts.AutomaticRetakeInstanceConfigDto.DefaultFor(v.Data.Id);
                var st = doc.States.FirstOrDefault(s => string.Equals(s.InstanceId, v.Data.Id, StringComparison.OrdinalIgnoreCase))
                    ?? new CS2Servers.Core.Retake.PersistedRetakeInstanceState { InstanceId = v.Data.Id };
                var (badge, tone, headline, subline) = CS2Servers.Core.Retake.AutomaticRetakeService.FormatPresentation(cfg, st);
                return new CS2Servers.Contracts.AutomaticRetakeInstanceStatusDto(
                    v.Data.Id, v.Data.Name, null, st.IntegrationId, cfg.Enabled, st.IsPaused, st.State,
                    st.CurrentProfile, st.DesiredProfile, st.BricsConfirmedLoaded, st.ActiveRoomId,
                    st.PlayersInRoom, st.MaxRoomPlayers, st.CaptainsCount, st.CaptainsSelected, st.RoomPhase,
                    st.MatchActive, st.ServerReleased, st.ApiEndpointSupported, st.LastCheckedAtUtc,
                    st.NextCheckAtUtc, st.LastTransitionAtUtc, st.LastRestartDurationSeconds,
                    st.ConsecutiveReleaseConfirmations, st.RecoveryAttempts, st.LastError,
                    st.CurrentProfile.ToString(), badge, tone, headline, subline);
            }).ToArray();
            return new CS2Servers.Contracts.AutomaticRetakeSnapshotDto(false, true, "Modo local (inicie o Worker 24/7 para automação contínua).", doc.Configs, instances, doc.History, DateTimeOffset.UtcNow);
        },
        saveRetakeConfigAsync: async (req, token) =>
        {
            if (workerModeActive && workerBridge is not null)
                return await workerBridge.SaveAutomaticRetakeConfigAsync(req, token);
            localRetakeStore ??= new CS2Servers.Core.Retake.AutomaticRetakeStore(AppMetadata.GetProfileDirectory());
            var doc = await localRetakeStore.LoadAsync(token);
            var norm = CS2Servers.Core.Retake.AutomaticRetakeSettingsNormalizer.Normalize(req.Config);
            doc.Configs.RemoveAll(c => string.Equals(c.InstanceId, norm.InstanceId, StringComparison.OrdinalIgnoreCase));
            doc.Configs.Add(norm);
            await localRetakeStore.SaveAsync(doc, token);
            return new CS2Servers.Contracts.AutomaticRetakeActionResultDto(true, "Configuração guardada (inicie o Worker 24/7 para ativar a monitorização).");
        },
        executeRetakeActionAsync: async (req, token) =>
        {
            if (workerModeActive && workerBridge is not null)
                return await workerBridge.ExecuteAutomaticRetakeActionAsync(req, token);
            return new CS2Servers.Contracts.AutomaticRetakeActionResultDto(false, "Inicie o Worker 24/7 para executar ações de Retake automático.");
        },
        validateRetakeConfig: (cfg, dotrakId) =>
        {
            var inst = Installation.TryCreate(InstallationPathStore.SelectedRoot, out _);
            var prof = GetAllLaunchProfiles().FirstOrDefault(p => string.Equals(p.Instance.Id, cfg.InstanceId, StringComparison.OrdinalIgnoreCase));
            return CS2Servers.Core.Retake.RetakeProfileService.ValidateConfig(inst, prof, cfg, null, dotrakId > 0 ? dotrakId : null);
        },
        getAvailableMaps: () =>
        {
            var inst = Installation.TryCreate(InstallationPathStore.SelectedRoot, out _);
            if (inst is null) return [];
            try
            {
                return new CS2Servers.Core.Maps.MapCatalogService().ScanMaps(inst).Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
            }
            catch { return []; }
        });

    private void ToggleNotificationCenterClick(object sender, RoutedEventArgs e)
    {
        panel.IsNotificationCenterOpen = !panel.IsNotificationCenterOpen;
        if (panel.IsNotificationCenterOpen)
            _ = RefreshNotificationCenterAsync();
    }

    private void OpenSystemHealthDiagnosticClick(object sender, RoutedEventArgs e)
    {
        NavigateTargetFromKey(panel.SystemHealthTargetModule);
    }

    private void InitializeSettingsNavigation()
    {
        SettingsRightNavList.Children.Clear();
        settingsNavButtons.Clear();

        foreach (var meta in SettingsSearchCatalog.Sections)
        {
            var icon = new TextBlock
            {
                Text = meta.IconGlyph,
                FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
                FontSize = 14,
                Width = 22,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var label = new TextBlock
            {
                Text = meta.Title,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(icon);
            content.Children.Add(label);

            var btn = new Button
            {
                Tag = meta.Id,
                Content = content,
                ToolTip = meta.Title,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 8, 8, 8),
                Margin = new Thickness(0, 0, 0, 4),
                BorderThickness = new Thickness(1),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            System.Windows.Automation.AutomationProperties.SetName(btn, meta.Title);
            System.Windows.Automation.AutomationProperties.SetAutomationId(btn, meta.AutomationId);
            btn.Click += (_, _) => SelectSettingsSection(meta.Id);

            settingsNavButtons[meta.Id] = btn;
            SettingsRightNavList.Children.Add(btn);
        }

        AutonomousModeControl.DirtyStateChanged += UpdateSettingsUnsavedBar;
        ManagerUpdateControl.DirtyStateChanged += UpdateSettingsUnsavedBar;
        SettingsGovernanceControl.DirtyStateChanged += UpdateSettingsUnsavedBar;

        SelectSettingsSection(activeSettingsSection);
    }

    private void SelectSettingsSection(SettingsSectionId section)
    {
        activeSettingsSection = section;
        var meta = SettingsSearchCatalog.GetSection(section);
        SettingsSectionTitleText.Text = meta.Title;
        SettingsSectionSubtitleText.Text = meta.Subtitle;

        SettingsGeneralPanel.Visibility = section == SettingsSectionId.General ? Visibility.Visible : Visibility.Collapsed;
        SettingsCardsGrid.Visibility = section == SettingsSectionId.General ? Visibility.Visible : Visibility.Collapsed;
        SettingsCardGeneral1.Visibility = section == SettingsSectionId.General ? Visibility.Visible : Visibility.Collapsed;
        SettingsCardGeneral2.Visibility = section == SettingsSectionId.General ? Visibility.Visible : Visibility.Collapsed;
        SettingsCardAboutInfo.Visibility = section == SettingsSectionId.General ? Visibility.Visible : Visibility.Collapsed;

        AutonomousModeControl.Visibility = section == SettingsSectionId.StartupWorker ? Visibility.Visible : Visibility.Collapsed;
        ManagerUpdateControl.Visibility = section == SettingsSectionId.Updates ? Visibility.Visible : Visibility.Collapsed;

        bool isGovSection = section is SettingsSectionId.OperationProfiles
            or SettingsSectionId.Updates
            or SettingsSectionId.Maintenance
            or SettingsSectionId.Backups
            or SettingsSectionId.Alerts
            or SettingsSectionId.Security;
        SettingsGovernanceControl.Visibility = isGovSection ? Visibility.Visible : Visibility.Collapsed;
        if (isGovSection && IsLoaded)
            SyncGovernanceControlsFromPanel();
        SettingsGovernanceControl.SetVisibleSettingsSection(section);

        SettingsCardBackupsTools.Visibility = section == SettingsSectionId.Backups ? Visibility.Visible : Visibility.Collapsed;
        SettingsCardInterface10.Visibility = section == SettingsSectionId.Interface ? Visibility.Visible : Visibility.Collapsed;
        SettingsDiagnosticsPanel.Visibility = section == SettingsSectionId.Diagnostics ? Visibility.Visible : Visibility.Collapsed;

        UpdateSettingsNavVisuals();
        SettingsContentScroll.ScrollToTop();

        if (section == SettingsSectionId.Diagnostics)
            _ = RefreshCentralDiagnosticsAsync();
    }

    private void UpdateSettingsNavVisuals()
    {
        var accent = TryFindResource("AccentPrimary") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Teal;
        var accentBg = TryFindResource("AccentPrimarySubtle") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Transparent;
        var textPrimary = TryFindResource("TextPrimary") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.White;
        var textSecondary = TryFindResource("TextSecondary") as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Gray;

        SettingsRightNavHeaderText.Visibility = settingsRightNavCollapsed ? Visibility.Collapsed : Visibility.Visible;
        SettingsRightNavToggleBtn.HorizontalAlignment = settingsRightNavCollapsed ? HorizontalAlignment.Center : HorizontalAlignment.Right;

        foreach (var (id, btn) in settingsNavButtons)
        {
            bool active = id == activeSettingsSection;
            btn.Background = active ? accentBg : System.Windows.Media.Brushes.Transparent;
            btn.BorderBrush = active ? accent : System.Windows.Media.Brushes.Transparent;
            btn.HorizontalContentAlignment = settingsRightNavCollapsed ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            btn.Padding = settingsRightNavCollapsed ? new Thickness(4, 8, 4, 8) : new Thickness(8, 8, 8, 8);

            if (btn.Content is StackPanel sp && sp.Children.Count == 2)
            {
                if (sp.Children[0] is TextBlock icon)
                    icon.Foreground = active ? accent : textSecondary;
                if (sp.Children[1] is TextBlock label)
                {
                    label.Visibility = settingsRightNavCollapsed ? Visibility.Collapsed : Visibility.Visible;
                    label.Foreground = active ? textPrimary : textSecondary;
                    label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
                }
            }
        }
    }

    private void UpdateSettingsRightNavLayout(double centralWidth)
    {
        if (SettingsRightNavColumn is null || settingsNavButtons.Count == 0) return;
        bool collapsed = settingsRightNavUserOverride ?? (centralWidth < 860);
        settingsRightNavCollapsed = collapsed;
        SettingsRightNavColumn.Width = collapsed ? new GridLength(54) : new GridLength(220);
        UpdateSettingsNavVisuals();
    }

    private void ToggleSettingsRightNavClick(object sender, RoutedEventArgs e)
    {
        settingsRightNavUserOverride = !settingsRightNavCollapsed;
        settingsRightNavCollapsed = settingsRightNavUserOverride.Value;
        SettingsRightNavColumn.Width = settingsRightNavCollapsed ? new GridLength(54) : new GridLength(220);
        UpdateSettingsNavVisuals();
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double leftW = panel.IsSidebarCollapsed ? 64 : 228;
        double settingsBodyW = Math.Max(260, w - leftW - (settingsRightNavCollapsed ? 54 : 220) - 48);
        SettingsGovernanceControl.ApplyResponsiveLayout(settingsBodyW);
    }

    private void OnSettingsSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        string query = SettingsSearchBox.Text ?? "";
        SettingsSearchClearBtn.Visibility = string.IsNullOrEmpty(query) ? Visibility.Collapsed : Visibility.Visible;
        SettingsSearchShortcutBadge.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;
        if (string.IsNullOrWhiteSpace(query))
        {
            SettingsSearchResultsPanel.Visibility = Visibility.Collapsed;
            SettingsSearchResultsList.ItemsSource = null;
            return;
        }

        var hits = SettingsSearchCatalog.Search(query);
        SettingsSearchResultsList.ItemsSource = hits;
        SettingsSearchEmptyText.Visibility = hits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SettingsSearchResultsPanel.Visibility = Visibility.Visible;
    }

    private void ClearSettingsSearchClick(object sender, RoutedEventArgs e)
    {
        SettingsSearchBox.Clear();
        SettingsSearchBox.Focus();
    }

    private void OnSettingsSearchResultClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SettingsSectionId targetSection })
        {
            SelectSettingsSection(targetSection);
            SettingsSearchBox.Clear();
            SettingsSearchResultsPanel.Visibility = Visibility.Collapsed;
        }
    }

    private bool HasAnyUnsavedSettingsChanges() =>
        (SettingsGovernanceControl?.HasUnsavedChanges == true)
        || (AutonomousModeControl?.HasUnsavedChanges == true)
        || (ManagerUpdateControl?.HasUnsavedChanges == true);

    private void UpdateSettingsUnsavedBar()
    {
        if (SettingsUnsavedBar is null) return;
        SettingsUnsavedBar.Visibility = HasAnyUnsavedSettingsChanges() ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task SaveAllPendingSettingsChangesAsync()
    {
        if (AutonomousModeControl.HasUnsavedChanges)
            await AutonomousModeControl.SavePendingChangesAsync();
        if (ManagerUpdateControl.HasUnsavedChanges)
            await ManagerUpdateControl.SavePendingChangesAsync();
        if (SettingsGovernanceControl.HasUnsavedChanges)
            await SettingsGovernanceControl.SavePendingChangesAsync(this);
        UpdateSettingsUnsavedBar();
    }

    private void DiscardAllPendingSettingsChanges()
    {
        AutonomousModeControl.DiscardChanges();
        ManagerUpdateControl.DiscardChanges();
        SettingsGovernanceControl.DiscardChanges();
        UpdateSettingsUnsavedBar();
    }

    private async void OnSaveSettingsChangesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await SaveAllPendingSettingsChangesAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Erro ao guardar configurações", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnDiscardSettingsChangesClick(object sender, RoutedEventArgs e) =>
        DiscardAllPendingSettingsChanges();

    private bool ConfirmLeaveSettingsIfDirty()
    {
        if (!HasAnyUnsavedSettingsChanges())
            return true;

        var choice = MessageBox.Show(
            this,
            "Existem alterações não guardadas nas Configurações.\n\nSim — Guardar alterações e sair\nNão — Descartar alterações e sair\nCancelar — Permanecer nas Configurações",
            "Alterações por guardar",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);

        if (choice == MessageBoxResult.Cancel)
            return false;

        if (choice == MessageBoxResult.Yes)
        {
            _ = SaveAllPendingSettingsChangesAsync();
            return true;
        }

        DiscardAllPendingSettingsChanges();
        return true;
    }

    private void SelectSettingsSectionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string raw } || !int.TryParse(raw, out int sec))
            return;

        SettingsSectionId mapped = sec switch
        {
            1 or 2 => SettingsSectionId.General,
            3 => SettingsSectionId.OperationProfiles,
            4 => SettingsSectionId.Updates,
            5 or 6 => SettingsSectionId.Maintenance,
            7 => SettingsSectionId.Backups,
            8 => SettingsSectionId.Alerts,
            9 => SettingsSectionId.Security,
            10 => SettingsSectionId.Interface,
            11 => SettingsSectionId.Diagnostics,
            _ => SettingsSectionId.General
        };
        SelectSettingsSection(mapped);
    }

    private void NavigateTargetFromKey(string? target)
    {
        switch (target)
        {
            case "Automations": NavigateToSection(NavSection.Automations); break;
            case "Cs2Base": NavigateToSection(NavSection.Cs2Base); break;
            case "Extensions": NavigateToSection(NavSection.Extensions); break;
            case "MapsWorkshop": NavigateToSection(NavSection.MapsWorkshop); break;
            case "Backups": NavigateToSection(NavSection.Backups); break;
            case "History": NavigateToSection(NavSection.History); break;
            case "Integrations": NavigateToSection(NavSection.Integrations); break;
            case "Servers": NavigateToSection(NavSection.Servers); break;
            default:
                NavigateToSection(NavSection.Settings);
                _ = RefreshCentralDiagnosticsAsync();
                break;
        }
    }

    private void WireGovernanceAndNotificationControls()
    {
        panelGovernanceStateUpdatedHandler = () =>
        {
            if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(SyncGovernanceControlsFromPanel); return; }
            SyncGovernanceControlsFromPanel();
        };
        panel.GovernanceStateUpdated += panelGovernanceStateUpdatedHandler;

        NotificationCenterControl.CloseRequested += () => panel.IsNotificationCenterOpen = false;
        NotificationCenterControl.OpenModuleRequested += target =>
        {
            panel.IsNotificationCenterOpen = false;
            NavigateTargetFromKey(target);
        };
        NotificationCenterControl.QueryRequested += async q => await RefreshNotificationCenterAsync(q);
        NotificationCenterControl.MarkReadRequested += async id =>
        {
            if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
                await workerBridge.SendNotificationActionAsync(new NotificationActionRequest("MarkRead", NotificationId: id));
            await RefreshNotificationCenterAsync();
        };
        NotificationCenterControl.MarkAllReadRequested += async () =>
        {
            if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
                await workerBridge.SendNotificationActionAsync(new NotificationActionRequest("MarkAllRead"));
            await RefreshNotificationCenterAsync();
        };
        NotificationCenterControl.ArchiveRequested += async id =>
        {
            if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
                await workerBridge.SendNotificationActionAsync(new NotificationActionRequest("Archive", NotificationId: id));
            await RefreshNotificationCenterAsync();
        };

        SettingsGovernanceControl.NavigateModuleRequested += NavigateTargetFromKey;
        SettingsGovernanceControl.SaveGovernanceRequested += async (settings, plainWebhook) =>
        {
            if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
            {
                var saved = await workerBridge.SaveGovernanceSettingsAsync(settings, plainWebhook);
                panel.LatestGovernanceSettings = saved;
            }
            else
            {
                MessageBox.Show(this, "Ligue o Worker para guardar alterações globais de governança.", "Worker offline", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        };
        SettingsGovernanceControl.PreviewProfileRequested += async profile =>
        {
            if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
                return await workerBridge.PreviewAutonomousProfileAsync(profile);
            return null;
        };
        SettingsGovernanceControl.ApplyProfileRequested += async req =>
        {
            if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
            {
                var prev = await workerBridge.ApplyAutonomousProfileAsync(req);
                await RefreshGovernanceAndNotificationsAsync();
                return prev;
            }
            return null;
        };
        SettingsGovernanceControl.TestExternalAlertRequested += async () =>
        {
            if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
                return await workerBridge.TestExternalAlertChannelAsync(windowLifetimeCts.Token);
            return new GenericActionResponse(false, "Worker offline.");
        };
        SettingsGovernanceControl.ToggleAutomationPauseRequested += async (paused, reason) =>
        {
            if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
            {
                var saved = await workerBridge.SetAutomationPauseAsync(paused, reason, windowLifetimeCts.Token);
                panel.LatestGovernanceSettings = saved;
                await RefreshGovernanceAndNotificationsAsync();
            }
            else
            {
                MessageBox.Show(this, "Ligue o Worker para pausar ou retomar automações.", "Worker offline", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        };
        SettingsGovernanceControl.ConfirmPendingMaintenanceRequested += async () =>
        {
            if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
            {
                await workerBridge.ConfirmPendingMaintenanceAsync(null, windowLifetimeCts.Token);
                await RefreshGovernanceAndNotificationsAsync();
            }
            else
            {
                MessageBox.Show(this, "Ligue o Worker para confirmar operações pendentes.", "Worker offline", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        };

        CentralDiagnosticsControl.RefreshRequested += RefreshCentralDiagnosticsAsync;
        CentralDiagnosticsControl.CatalogDiagnosticsRequested += () =>
            new DiagnosticsWindow { Owner = this, DataContext = panel }.ShowDialog();
    }

    private void SyncGovernanceControlsFromPanel()
    {
        var activeInstances = panel.AllInstances
            .Select(i => new Views.InstancePolicyDisplayItem(i.Data.Id, i.Data.Name))
            .ToArray();
        SettingsGovernanceControl.ApplyInstances(activeInstances);

        if (panel.LatestGovernanceSettings is { } gs)
            SettingsGovernanceControl.ApplySettings(gs);
        else if (TryReadLocalGovernanceSettingsFallback() is { } localGs)
            SettingsGovernanceControl.ApplySettings(localGs);

        SettingsGovernanceControl.ApplyComponentMatrix(panel.LatestComponentUpdatesDocument, panel.LatestSelfUpdateStatus);
    }

    private static GovernanceSettingsDto? TryReadLocalGovernanceSettingsFallback()
    {
        try
        {
            string profDir = CS2Servers.Core.AppMetadata.GetProfileDirectory();
            string metaPath = Path.Combine(profDir, "governance-settings.json");
            if (!File.Exists(metaPath)) return null;
            string raw = File.ReadAllText(metaPath);
            var opts = new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
            var meta = System.Text.Json.JsonSerializer.Deserialize<CS2Servers.Core.Governance.GovernanceMetaDocument>(raw, opts);
            if (meta is null) return null;
            bool hasExplicit = meta.HasExplicitProfileChoice || (meta.SchemaVersion < 2 && meta.SelectedProfile != AutonomousOperationProfile.Custom);
            var profile = (!hasExplicit && meta.SelectedProfile == AutonomousOperationProfile.Custom) ? AutonomousOperationProfile.Manual : meta.SelectedProfile;
            var alerts = (meta.ExternalAlerts ?? new ExternalAlertSettingsDto()) with { ProtectedWebhookUrl = null };
            return new GovernanceSettingsDto(
                profile,
                CS2Servers.Core.Governance.GovernanceManagerService.ToDto(new CS2Servers.Core.Maintenance.MaintenancePolicy()),
                new NotificationRetentionSettingsDto(),
                alerts,
                "Leitura local offline (Worker desligado).",
                meta.InstancePolicies ?? [],
                meta.IsAutomationPaused,
                meta.AutomationPausedAtUtc,
                meta.AutomationPauseReason,
                hasExplicit,
                null);
        }
        catch { return null; }
    }

    private async Task RefreshGovernanceAndNotificationsAsync()
    {
        if (windowLifetimeCts.IsCancellationRequested) return;
        if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
        {
            try
            {
                var gov = await workerBridge.GetGovernanceSettingsAsync(windowLifetimeCts.Token);
                panel.LatestGovernanceSettings = gov;
            }
            catch { }

            try
            {
                var health = await workerBridge.GetSystemHealthAsync(windowLifetimeCts.Token);
                panel.ApplySystemHealth(health, isDataFresh: true);
            }
            catch { }
        }
        await RefreshNotificationCenterAsync();
    }

    private async Task RefreshNotificationCenterAsync(NotificationQueryRequest? query = null)
    {
        if (windowLifetimeCts.IsCancellationRequested) return;
        var req = query ?? NotificationCenterControl.CurrentQuery;
        try
        {
            if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
            {
                var resp = await workerBridge.GetNotificationsAsync(req, windowLifetimeCts.Token);
                NotificationCenterControl.ApplyResponse(resp);
                panel.ApplyNotificationSummary(resp);
            }
            else
            {
                var local = new CS2Servers.Core.Notifications.NotificationCenterService(AppMetadata.GetProfileDirectory());
                await local.InitializeAsync(windowLifetimeCts.Token);
                var resp = local.Query(req);
                NotificationCenterControl.ApplyResponse(resp);
                panel.ApplyNotificationSummary(resp);
            }
        }
        catch { }
    }

    private async Task<UnifiedHistoryQueryResponse> QueryUnifiedHistoryFromHostAsync(UnifiedHistoryQueryRequest req)
    {
        if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
            return await workerBridge.QueryUnifiedHistoryAsync(req, windowLifetimeCts.Token);

        var localNotifs = new CS2Servers.Core.Notifications.NotificationCenterService(AppMetadata.GetProfileDirectory());
        await localNotifs.InitializeAsync(windowLifetimeCts.Token);
        var local = new CS2Servers.Core.Notifications.UnifiedHistoryService(
            AppMetadata.GetProfileDirectory(),
            () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _)?.Root,
            localNotifs);
        return await local.QueryAsync(req, windowLifetimeCts.Token);
    }

    private async Task<HistoryExportResponse> ExportUnifiedHistoryFromHostAsync(HistoryExportRequest req)
    {
        if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
            return await workerBridge.ExportUnifiedHistoryAsync(req, windowLifetimeCts.Token);

        var localNotifs = new CS2Servers.Core.Notifications.NotificationCenterService(AppMetadata.GetProfileDirectory());
        await localNotifs.InitializeAsync(windowLifetimeCts.Token);
        var local = new CS2Servers.Core.Notifications.UnifiedHistoryService(
            AppMetadata.GetProfileDirectory(),
            () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _)?.Root,
            localNotifs);
        return await local.ExportAsync(req, windowLifetimeCts.Token);
    }

    private void SaveHistoryExportToFile(HistoryExportResponse export)
    {
        string ext = string.Equals(export.Format, "csv", StringComparison.OrdinalIgnoreCase) ? "csv" : "json";
        var dlg = new SaveFileDialog
        {
            Title = "Exportar histórico sanitizado",
            Filter = ext == "csv" ? "CSV (*.csv)|*.csv" : "JSON (*.json)|*.json",
            FileName = export.SuggestedFileName,
            AddToRecent = false
        };
        if (dlg.ShowDialog(this) == true)
        {
            File.WriteAllText(dlg.FileName, export.Content, System.Text.Encoding.UTF8);
            panel.AddActivity($"Histórico exportado ({export.ExportedCount} registos): {Path.GetFileName(dlg.FileName)}", "Histórico");
        }
    }

    private async Task RefreshCentralDiagnosticsAsync()
    {
        if (windowLifetimeCts.IsCancellationRequested) return;
        if (workerModeActive && workerBridge is not null && panel.IsWorkerConnected)
        {
            try
            {
                var report = await workerBridge.GetCentralDiagnosticsAsync(windowLifetimeCts.Token);
                CentralDiagnosticsControl.ApplyReport(report);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                CentralDiagnosticsControl.ApplyReport(null, ex.Message);
                return;
            }
        }
        CentralDiagnosticsControl.ApplyReport(null, "Worker autónomo desligado.");
    }
}
