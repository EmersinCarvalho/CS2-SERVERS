using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CS2Servers.Core;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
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
                panel.UpdateCs2StatusText = invalidMsg;
                return;
            }
            var inspection = await Task.Run(() => install.InspectAsync());
            if (inspection.IsBaseVerified)
            {
                string verLabel = string.IsNullOrWhiteSpace(inspection.BuildId)
                    ? "Base verificada"
                    : $"Build {inspection.BuildId}";
                panel.Cs2BaseSummaryText = $"Base verificada · {verLabel}";
                panel.UpdateCs2StatusText = verLabel;
            }
            else
            {
                string pending = string.IsNullOrWhiteSpace(inspection.OperationStatus)
                    ? (inspection.SteamCmdPresent ? "SteamCMD pronto · CS2 pendente" : "Base CS2 não instalada")
                    : inspection.OperationStatus;
                panel.Cs2BaseSummaryText = pending;
                panel.UpdateCs2StatusText = pending;
            }
        }
        catch
        {
            panel.Cs2BaseSummaryText = "Estado indisponível";
            panel.UpdateCs2StatusText = "Desconhecido";
        }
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
            await automationScheduler.InitializeAsync();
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

        bool restartNeeded = lifecycle is not null &&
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
            lifecycle?.RefreshRotation(instanceId, updatedRotation);
        }
        if (restartNeeded && lifecycle is not null)
        {
            autoRecovery?.MarkIntentionalStop(instanceId);
            var updatedEntry = ProfileStore.Entries(snapshot!).OfType<JsonObject>().Single(x => x["id"]!.GetValue<string>() == instanceId);
            await lifecycle.RestartAsync(ServerConfigGenerator.ExtractLaunchProfile(updatedEntry));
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
            () => editingProfile);
        sharedAutomationHttp = FrameworkManagerService.CreateDefaultHttpClient();
        sharedWorkshopService = new SteamWorkshopService(sharedAutomationHttp);
        backupService = new BackupService(
            backupMetadataStore.ProfileDirectory,
            () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _),
            lifecycle,
            () => editingProfile,
            backupMetadataStore);
        automationScheduler = new AutomationSchedulerService(
            automationStore,
            autoRecovery,
            lifecycle,
            () => Installation.TryCreate(InstallationPathStore.SelectedRoot, out _),
            GetAllLaunchProfiles,
            () => editingProfile,
            rconService,
            new FrameworkManagerService(sharedAutomationHttp),
            sharedWorkshopService,
            backupService: backupService);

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
                panel.ManagerRamText = ram;
                panel.ManagerUiLatencyText = ui;
                panel.SystemHealthSummaryText = panel.AttentionServersCount > 0
                    ? $"{panel.AttentionServersCount} alerta(s)"
                    : "Operacional";
                panel.ManagerMetricsText = $"Gestor: CPU {cpu} · RAM {ram} · UI {ui}";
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
        panelSelectedChangedHandler = () =>
        {
            RefreshSelectedLogView();
            RefreshSelectedConsole(panel.Selected?.Data.Id);
            RefreshAvailableCfgs();
            _ = RefreshSelectedInstanceContextAsync();
        };
        panelConsoleFilterChangedHandler = () => RefreshSelectedConsole(panel.Selected?.Data.Id);

        lifecycle.SnapshotChanged += lifecycleSnapshotHandler;
        observation.ObservationUpdated += observationUpdatedHandler;
        observation.LogBatchReady += logBatchReadyHandler;
        observation.ManagerMetricsUpdated += managerMetricsUpdatedHandler;
        rconService.ConsoleUpdated += consoleUpdatedHandler;
        rconService.RconActivityObserved += rconActivityHandler;
        autoRecovery.RecoveryEventRecorded += recoveryEventHandler;
        automationScheduler.HistoryChanged += automationHistoryHandler;
        panel.SelectedChanged += panelSelectedChangedHandler;
        panel.ConsoleFilterChanged += panelConsoleFilterChangedHandler;

        StartOptionalDispatcherTelemetryProbe();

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

    private void RefreshSelectedLogView()
    {
        panel.ClipboardNotice = "";
        var sel = panel.Selected;
        if (sel is null || observation is null || !sel.IsProfileMode)
        {
            panel.ApplyLogSnapshot("", new InstanceLogSnapshot([], 0, 0, false));
            return;
        }
        var logSnap = observation.GetOrCreateLogStore(sel.Data.Id).GetSnapshot(panel.LogQuery);
        panel.ApplyLogSnapshot(sel.Data.Id, logSnap);
    }

    private void RefreshSelectedConsole(string? instanceId)
    {
        if (rconService is null || string.IsNullOrEmpty(instanceId) || panel.Selected?.Data.Id != instanceId) return;
        panel.ApplyConsoleSnapshot(instanceId, rconService.GetConsoleSnapshot(instanceId, panel.ConsoleQuery));
        ScrollConsoleToBottomIfAuto();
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
        SystemEvents.TimeChanged -= OnSystemTimeChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        telemetryCts?.Cancel();
        telemetryCts?.Dispose();
        telemetryCts = null;
        windowLifetimeCts.Cancel();
        windowLifetimeCts.Dispose();
        logFlushTimer?.Stop();
        metricsTimer?.Stop();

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
        if (panelSelectedChangedHandler is not null)
            panel.SelectedChanged -= panelSelectedChangedHandler;
        if (panelConsoleFilterChangedHandler is not null)
            panel.ConsoleFilterChanged -= panelConsoleFilterChangedHandler;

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
            if (id is not null && lifecycle is not null)
            {
                var state = lifecycle.GetSnapshot(id).State;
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

        if (editor.ShowDialog() == true && restartAfterSave && id is not null && lifecycle is not null)
        {
            try
            {
                autoRecovery?.MarkIntentionalStop(id);
                var launch = ServerConfigGenerator.ExtractLaunchProfile(editor.Result);
                await lifecycle.RestartAsync(launch);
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
        if (lifecycle is not null)
        {
            var state = lifecycle.GetSnapshot(id).State;
            if (state == InstanceLifecycleState.ExternalConflict)
            {
                MessageBox.Show(this, "Existe um processo ou porta em conflito cuja identidade não foi confirmada. Resolva o conflito antes de arquivar.", "Conflito externo", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (state is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready or InstanceLifecycleState.Stopping)
            {
                if (MessageBox.Show(this, "Esta instância está ativa. Deseja pará-la antes de arquivar?", "Arquivar", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                    return;
                autoRecovery?.MarkIntentionalStop(id);
                await lifecycle.StopAsync(id);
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
        if (lifecycle is null || !RequireProfile()) return;
        string name = panel.VisibleInstances.FirstOrDefault(v => v.Data.Id == id)?.Data.Name ?? id;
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
        if (sel is null || rconService is null) return;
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
        if (sel is null || rconService is null) return;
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
        if (sel is null || rconService is null || sender is not Button { Tag: ConnectedPlayer player }) return;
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
        if (sel is null || rconService is null || sender is not Button { Tag: ConnectedPlayer player }) return;

        int? minutes = PromptBanDuration(player.Name);
        if (!minutes.HasValue) return;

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
}
