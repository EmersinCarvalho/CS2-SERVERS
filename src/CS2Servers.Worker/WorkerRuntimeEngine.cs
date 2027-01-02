using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Diagnostics;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Governance;
using CS2Servers.Core.Integrations;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Core.SelfUpdate;
using CS2Servers.Core.Updates;

namespace CS2Servers.Worker;

public sealed class WorkerRuntimeEngine : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string profileDirectory;
    private readonly IManagedProcessLauncher? customLauncher;
    private readonly IPortProbe? customPortProbe;
    private readonly IProcessInspector? customProcessInspector;
    private readonly IRconClient? customRconClient;
    private readonly HttpMessageHandler? customHttpHandler;
    private readonly QueryValveBuildDelegate? customRemoteBuildQuery;
        private readonly PublicIpDiscoveryService? customPublicIpDiscovery;
        private readonly bool allowLoopbackSiteSync;
    private readonly TimeProvider timeProvider;

    private readonly ProfileStore profileStore;
    private readonly MapRotationStore rotationStore;
    private readonly AutomationStore automationStore;
    private readonly BackupMetadataStore backupMetadataStore;
    private readonly OperationalIntentStore intentStore;
    private readonly AutonomousSettingsStore autonomousSettingsStore;
    private readonly OperationDecisionStore operationDecisionStore;
    private readonly NotificationCenterService notificationCenter;
    private readonly UnifiedHistoryService unifiedHistory;
    private readonly WorkerFileLogger logger;
    private readonly IProcessRunner? customAutostartRunner;

    private readonly object activitySync = new();
    private readonly List<string> recentActivities = [];
    private readonly ConcurrentDictionary<string, DateTimeOffset> lastObservationSampleUtc = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, InstanceLifecycleState> lastNotifiedLifecycleStates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> lastNotifiedComponentKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> notifiedMaintenanceTerminalKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> activeBlockedBaseKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly object notifyStateSync = new();
    private string? lastSelfUpdateNotifyKey;

    private WorkerSingleInstanceGuard? singleInstanceGuard;
    private ProfileSnapshot? snapshot;
    private InstanceLaunchProfile[] cachedProfiles = [];
    private HttpClient? sharedHttp;
    private SteamWorkshopService? workshopService;
    private FrameworkManagerService? frameworkService;
    private PluginManagerService? pluginService;
    private InstanceLifecycleManager? lifecycle;
    private InstanceObservationService? observation;
    private RconService? rconService;
    private AutoRecoveryCoordinator? autoRecovery;
    private MaintenanceOrchestratorService? maintenanceOrchestrator;
    private BackupService? backupService;
    private AutomationSchedulerService? automationScheduler;
    private PluginAutoUpdateService? pluginAutoUpdate;
    private CentralUpdateCoordinatorService? centralUpdateCoordinator;
    private SelfUpdateCoordinatorService? selfUpdateCoordinator;
    private GovernanceManagerService? governanceManager;
    private SiteIntegrationSyncService? siteIntegrationSync;
    private IExternalAlertChannel? externalAlertChannel;
    private Timer? observationTimer;

    private readonly TrustedPublicKeyRing? customSelfUpdateKeyRing;
    private readonly bool allowLoopbackSelfUpdateChannel;
    private readonly string installDirectory;

    private DateTimeOffset startedAtUtc;
    private DateTimeOffset? lastActivityUtc;
    private string? activeInstallationRoot;
    private string? activeBaseCanonical;
    private int started;
    private int disposed;
    private bool stopServersOnDispose;
    private int observationTickBusy;
    private long totalRequestsHandled;
    private long rejectedRequests;
    private int activeEventSubscribers;
    private int ipcServerAttached;
    private AutonomousSettingsDto? cachedAutonomousSettings;
    private string cachedUserSid = "";
    private string cachedWindowsAccount = "";

    public WorkerRuntimeEngine(
        string? profileDirectoryOverride = null,
        IManagedProcessLauncher? customLauncher = null,
        IPortProbe? customPortProbe = null,
        IProcessInspector? customProcessInspector = null,
        IRconClient? customRconClient = null,
        HttpMessageHandler? customHttpHandler = null,
        QueryValveBuildDelegate? customRemoteBuildQuery = null,
        TimeProvider? timeProvider = null,
        TrustedPublicKeyRing? customSelfUpdateKeyRing = null,
        bool allowLoopbackSelfUpdateChannel = false,
        string? installDirectoryOverride = null,
        IProcessRunner? customAutostartRunner = null,
        PublicIpDiscoveryService? customPublicIpDiscovery = null,
        bool allowLoopbackSiteSync = false)
    {
        profileDirectory = Path.GetFullPath(profileDirectoryOverride ?? AppMetadata.GetProfileDirectory());
        installDirectory = Path.GetFullPath(installDirectoryOverride ?? AppContext.BaseDirectory);
        this.customLauncher = customLauncher;
        this.customPortProbe = customPortProbe;
        this.customProcessInspector = customProcessInspector;
        this.customRconClient = customRconClient;
        this.customHttpHandler = customHttpHandler;
        this.customRemoteBuildQuery = customRemoteBuildQuery;
        this.customPublicIpDiscovery = customPublicIpDiscovery;
        this.allowLoopbackSiteSync = allowLoopbackSiteSync;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.customSelfUpdateKeyRing = customSelfUpdateKeyRing;
        this.allowLoopbackSelfUpdateChannel = allowLoopbackSelfUpdateChannel;
        this.customAutostartRunner = customAutostartRunner;

        SessionRunId = Guid.NewGuid().ToString("N")[..12];
        profileStore = new ProfileStore(profileDirectory);
        rotationStore = new MapRotationStore(profileDirectory);
        automationStore = new AutomationStore(profileDirectory);
        backupMetadataStore = new BackupMetadataStore(profileDirectory);
        intentStore = new OperationalIntentStore(profileDirectory);
        autonomousSettingsStore = new AutonomousSettingsStore(profileDirectory);
        operationDecisionStore = new OperationDecisionStore(profileDirectory);
        notificationCenter = new NotificationCenterService(profileDirectory, this.timeProvider);
        unifiedHistory = new UnifiedHistoryService(profileDirectory, () => ResolveInstallation()?.Root, notificationCenter);
        logger = new WorkerFileLogger(profileDirectory);
    }

    public string ProfileDirectory => profileDirectory;
    public string SessionRunId { get; }
    public WorkerFileLogger Logger => logger;
    public WorkerLockMetadata? LockMetadata => singleInstanceGuard?.Metadata;

    public event Action<IpcEventEnvelope>? EventEmitted;
    public event Action<bool>? ShutdownRequested;

    public async Task StartAsync(CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
            return;

        startedAtUtc = timeProvider.GetUtcNow();
        activeInstallationRoot = InstallationPathConfig.ReadSelectedRoot(profileDirectory);
        var inst = Installation.TryCreate(activeInstallationRoot, out _);
        if (inst is not null && BasePathNormalizer.TryNormalize(inst.BaseDirectory, out var normBase, out _) && normBase is not null)
            activeBaseCanonical = normBase.CanonicalKey;

        // 1. Acquire exclusive single-instance locks (profile + physical base CS2)
        singleInstanceGuard = WorkerSingleInstanceGuard.Acquire(
            profileDirectory,
            activeInstallationRoot,
            AppMetadata.Version,
            out _);

        var (sid, account) = WorkerSingleInstanceGuard.ResolveCurrentWindowsIdentity();
        cachedUserSid = sid;
        cachedWindowsAccount = account;
        cachedAutonomousSettings = await autonomousSettingsStore.LoadAsync(token).ConfigureAwait(false);

        logger.LogWorker("INFO", "Startup", $"Worker v{AppMetadata.Version} (Session={SessionRunId}) iniciado para perfil '{profileDirectory}' e base '{activeInstallationRoot}'.");

        // 2. Load notification center & DPAPI CurrentUser profiles
        await notificationCenter.InitializeAsync(token).ConfigureAwait(false);
        await ReloadProfilesAsync(token).ConfigureAwait(false);

        // 3. Instantiate exclusive Core services (zero WPF dependencies)
        lifecycle = new InstanceLifecycleManager(
            ResolveInstallation,
            customLauncher,
            customPortProbe,
            customProcessInspector,
            resolveRotation: async id =>
            {
                string fallbackMap = ResolveProfiles().FirstOrDefault(p => p.Instance.Id == id)?.Instance.Map ?? "de_mirage";
                return await rotationStore.GetRotationAsync(id, fallbackMap, CancellationToken.None).ConfigureAwait(false);
            },
            rconClient: customRconClient);

        observation = new InstanceObservationService(lifecycle, () => ResolveInstallation()?.Root);
        rconService = new RconService(
            ResolveInstallation,
            lifecycle,
            customRconClient,
            resolveServerPassword: id => ResolveProfiles().FirstOrDefault(p => p.Instance.Id == id)?.Password);

        autoRecovery = new AutoRecoveryCoordinator(
            lifecycle,
            id => ResolveProfiles().FirstOrDefault(p => p.Instance.Id == id),
            () => true,
            timeProvider: timeProvider);

        sharedHttp = customHttpHandler is not null
            ? new HttpClient(customHttpHandler) { Timeout = TimeSpan.FromSeconds(30) }
            : FrameworkManagerService.CreateDefaultHttpClient();
        var extHistoryStore = new ExtensionHistoryStore();
        workshopService = new SteamWorkshopService(sharedHttp);
        frameworkService = new FrameworkManagerService(sharedHttp, extHistoryStore);
        pluginService = new PluginManagerService(sharedHttp, extHistoryStore);

        maintenanceOrchestrator = new MaintenanceOrchestratorService(
            profileDirectory,
            ResolveInstallation,
            ResolveProfiles,
            lifecycle,
            autoRecovery,
            rconService,
            timeProvider: timeProvider,
            isAutomationPaused: () => governanceManager?.IsAutomationPaused() == true,
            getOperationProfile: () => governanceManager?.GetActiveProfile() ?? AutonomousOperationProfile.Manual,
            getInstancePolicy: id => governanceManager?.GetInstancePolicy(id),
            recordDecisionAsync: (rec, ct) => operationDecisionStore.RecordAsync(rec, ct));
        lifecycle.SetMaintenanceStartGuard(id => maintenanceOrchestrator.IsInstanceStartBlocked(id));

        backupService = new BackupService(
            backupMetadataStore.ProfileDirectory,
            ResolveInstallation,
            lifecycle,
            () => true,
            backupMetadataStore,
            timeProvider: timeProvider,
            orchestrator: maintenanceOrchestrator);

        automationScheduler = new AutomationSchedulerService(
            automationStore,
            autoRecovery,
            lifecycle,
            ResolveInstallation,
            ResolveProfiles,
            () => true,
            rconService,
            frameworkService,
            workshopService,
            timeProvider: timeProvider,
            backupService: backupService,
            orchestrator: maintenanceOrchestrator,
            isAutomationPaused: () => governanceManager?.IsAutomationPaused() == true,
            getOperationProfile: () => governanceManager?.GetActiveProfile() ?? AutonomousOperationProfile.Manual);

        pluginAutoUpdate = new PluginAutoUpdateService(
            ResolveInstallation,
            ResolveProfiles,
            lifecycle,
            autoRecovery,
            rconService,
            frameworkService,
            pluginService,
            backupService: backupService,
            orchestrator: maintenanceOrchestrator,
            timeProvider: timeProvider,
            isAutomationPaused: () => governanceManager?.IsAutomationPaused() == true,
            getOperationProfile: () => governanceManager?.GetActiveProfile() ?? AutonomousOperationProfile.Manual);

        centralUpdateCoordinator = new CentralUpdateCoordinatorService(
            profileDirectory,
            ResolveInstallation,
            ResolveProfiles,
            lifecycle,
            maintenanceOrchestrator,
            frameworkService,
            workshopService,
            pluginService,
            pluginAutoUpdate,
            backupService,
            rconService,
            rotationStore,
            customRemoteBuildQuery,
            timeProvider: timeProvider,
            isAutomationPaused: () => governanceManager?.IsAutomationPaused() == true,
            getOperationProfile: () => governanceManager?.GetActiveProfile() ?? AutonomousOperationProfile.Manual);

        selfUpdateCoordinator = new SelfUpdateCoordinatorService(
            profileDirectory,
            installDirectory,
            sharedHttp,
            customSelfUpdateKeyRing,
            timeProvider,
            allowLoopbackSelfUpdateChannel,
            _ => Task.FromResult(maintenanceOrchestrator.GetSnapshot().Queue.Any(q => q.State.IsInProgress())));

        governanceManager = new GovernanceManagerService(
            profileDirectory,
            autonomousSettingsStore,
            maintenanceOrchestrator,
            centralUpdateCoordinator,
            selfUpdateCoordinator,
            backupMetadataStore,
            notificationCenter,
            () => ResolveInstallation()?.Root,
            operationDecisionStore,
            () => automationScheduler?.GetTasksSnapshot() ?? [],
            timeProvider,
            (enable, ct) => SetAutostartAsync(enable, null, null, ct));

        externalAlertChannel = new DiscordWebhookAlertChannel(customHttpHandler, timeProvider);
        notificationCenter.SetExternalAlertHook(DispatchExternalAlertNonBlockingAsync);

        siteIntegrationSync = new SiteIntegrationSyncService(
            profileDirectory,
            BuildSiteIntegrationInstances,
            isWorkerOnlineProvider: () => disposed == 0,
            ipDiscovery: customPublicIpDiscovery,
            httpHandler: customHttpHandler,
            timeProvider: timeProvider,
            allowLoopbackHttpsForTesting: allowLoopbackSiteSync);
        siteIntegrationSync.StateChanged += () =>
        {
            if (disposed != 0) return;
            EmitEvent(IpcEventKind.SiteIntegrationsChanged, null, null);
        };
        siteIntegrationSync.SyncIncidentChanged += evt =>
        {
            if (disposed != 0) return;
            string dedupKey = string.IsNullOrWhiteSpace(evt.InstanceId)
                ? $"site-sync:{evt.SiteId}"
                : $"site-sync:{evt.SiteId}:{evt.InstanceId}:{evt.ErrorCode}";

            if (evt.IsResolved)
            {
                if (string.IsNullOrWhiteSpace(evt.InstanceId))
                {
                    _ = notificationCenter.ResolveByKeyAsync($"site-sync:{evt.SiteId}", evt.FriendlyMessage, CancellationToken.None);
                    _ = notificationCenter.ResolveByPrefixAsync($"site-sync:{evt.SiteId}:", evt.FriendlyMessage, CancellationToken.None);
                }
                else
                {
                    _ = notificationCenter.ResolveByPrefixAsync($"site-sync:{evt.SiteId}:{evt.InstanceId}:", evt.FriendlyMessage, CancellationToken.None);
                }

                string recoveryKey = string.IsNullOrWhiteSpace(evt.InstanceId)
                    ? $"site-sync-recovered:{evt.SiteId}"
                    : $"site-sync-recovered:{evt.SiteId}:{evt.InstanceId}";
                _ = notificationCenter.RecordOrUpdateAsync(
                    "Sincronização restabelecida com sucesso",
                    evt.FriendlyMessage,
                    NotificationSource.Integrations,
                    NotificationCategory.Success,
                    recoveryKey,
                    instanceOrComponentId: evt.InstanceId ?? evt.SiteId,
                    targetModule: "Integrations",
                    errorCode: "RECOVERED",
                    displaySourceName: evt.InstanceName ?? evt.SiteName,
                    integrationId: evt.SiteId);
            }
            else
            {
                string title = evt.ErrorCode == SiteIntegrationErrorCatalog.ServerArchived
                    ? "Servidor arquivado no MixCS2.pt"
                    : evt.IsAuthError
                        ? "Falha de autenticação na integração"
                        : "Falha na sincronização";
                _ = notificationCenter.RecordOrUpdateAsync(
                    title,
                    evt.FriendlyMessage,
                    NotificationSource.Integrations,
                    evt.IsAuthError ? NotificationCategory.Critical : NotificationCategory.Error,
                    dedupKey,
                    isResolvableAlert: true,
                    instanceOrComponentId: evt.InstanceId ?? evt.SiteId,
                    targetModule: "Integrations",
                    errorCode: evt.ErrorCode,
                    displaySourceName: evt.InstanceName ?? evt.SiteName,
                    integrationId: evt.SiteId);
            }
        };
        siteIntegrationSync.AlertRaised += (siteName, message, isAuth) =>
        {
            if (disposed != 0) return;
            _ = notificationCenter.RecordOrUpdateAsync(
                isAuth ? "Falha de autenticação na integração" : "Falha na sincronização",
                message,
                NotificationSource.Integrations,
                isAuth ? NotificationCategory.Critical : NotificationCategory.Warning,
                $"site-sync-legacy:{siteName.ToLowerInvariant()}",
                isResolvableAlert: true,
                instanceOrComponentId: siteName,
                targetModule: "Integrations",
                displaySourceName: siteName);
        };

        SubscribeCoreEvents();

        // 4. Initialize recovery & persistent queues
        await maintenanceOrchestrator.InitializeAndRecoverAsync(token: token).ConfigureAwait(false);
        await pluginAutoUpdate.InitializeAndRecoverAsync(token).ConfigureAwait(false);
        await centralUpdateCoordinator.InitializeAsync(token).ConfigureAwait(false);
        await selfUpdateCoordinator.InitializeAsync(token).ConfigureAwait(false);
        await governanceManager.InitializeAsync(token).ConfigureAwait(false);
        // One-shot v2.2.15 -> v2.2.16 legacy Retake cleanup (creates backup, never stops running CS2 processes).
        var runningIds = cachedProfiles
            .Select(p => lifecycle.GetSnapshot(p.Instance.Id))
            .Where(s => s.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
            .Select(s => s.InstanceId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var legacyCleanup = await LegacyRetakeCleanupService.RunIfNeededAsync(profileDirectory, runningIds, notificationCenter, timeProvider, token).ConfigureAwait(false);
        if (legacyCleanup.Migrated)
            logger.LogWorker("INFO", "Migration", legacyCleanup.Summary);

        await siteIntegrationSync.InitializeAsync(startBackgroundLoop: true, token).ConfigureAwait(false);

        // Validate base CS2 ownership before scheduler ticks or automatic writes
        var baseSafety = BasePathSafetyValidator.Assess(activeInstallationRoot);
        if (baseSafety.Status is BasePathSafetyStatus.BlockedV1Path or BasePathSafetyStatus.UncertainOwnership or BasePathSafetyStatus.InvalidPath)
        {
            logger.LogWorker("WARN", "BaseSafety", baseSafety.Message);
            await notificationCenter.RecordOrUpdateAsync(
                baseSafety.Status == BasePathSafetyStatus.BlockedV1Path
                    ? "Caminho da base CS2 aponta para a V1 — escrita automática bloqueada"
                    : "Propriedade da base CS2 incerta — escrita automática bloqueada",
                baseSafety.Message,
                NotificationSource.Security,
                baseSafety.Status == BasePathSafetyStatus.BlockedV1Path ? NotificationCategory.Critical : NotificationCategory.Warning,
                "base-path-unsafe",
                isResolvableAlert: true,
                instanceOrComponentId: "Base CS2",
                targetModule: "Cs2Base",
                token: token).ConfigureAwait(false);
            await operationDecisionStore.RecordAsync(new OperationDecisionRecord(
                Guid.NewGuid().ToString("N")[..12],
                "Validação da base CS2",
                null,
                baseSafety.Message,
                startedAtUtc,
                timeProvider.GetUtcNow(),
                false,
                "Bloqueada",
                "Segurança"), token).ConfigureAwait(false);
        }
        else if (baseSafety.Status == BasePathSafetyStatus.ConfirmedV2)
        {
            await notificationCenter.ResolveByKeyAsync("base-path-unsafe", "Base exclusiva da V2 confirmada.", token).ConfigureAwait(false);
        }

        // Reconcile Windows autostart entry if pointing to a moved/old Worker executable (never pollute registry in unit tests)
        try
        {
            var autoCfg = await autonomousSettingsStore.LoadAsync(token).ConfigureAwait(false);
            string? procExe = Environment.ProcessPath;
            bool isWorkerBinary = !string.IsNullOrWhiteSpace(procExe) &&
                                  string.Equals(Path.GetFileName(procExe), "CS2Servers.Worker.exe", StringComparison.OrdinalIgnoreCase);
            if (isWorkerBinary || customAutostartRunner is not null)
            {
                await new WindowsAutostartManager(customAutostartRunner)
                    .ReconcileExecutablePathAsync(procExe ?? Path.Combine(installDirectory, "CS2Servers.Worker.exe"), profileDirectory, autoCfg.StartWithWindows, token: token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogWorker("WARN", "Autostart", $"Não foi possível reconciliar arranque automático: {ex.Message}");
        }

        await automationScheduler.InitializeAsync(startTimer: true, token).ConfigureAwait(false);

        automationScheduler.PeriodicTickAsync += OnSchedulerTickAsync;

        // 5. Reconcile running CS2 processes cleanly without duplicates or external kills
        var profiles = ResolveProfiles();
        foreach (var p in profiles)
            observation.RegisterInstanceCapacity(p.Instance.Id, p.Instance.MaxPlayers);

        var reconciled = await lifecycle.ReconcileAllAsync(profiles.Select(p => (p.Instance.Id, p.Instance.Port)).ToArray(), token).ConfigureAwait(false);
        foreach (var kv in reconciled)
        {
            if (kv.Value.State is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated)
            {
                await intentStore.SetIntentAsync(kv.Key, ServerOperationalIntent.ShouldRun, "Reconciliado ativo no arranque do Worker", kv.Value.ProcessId, kv.Value.RunId, authorizedForRestoreOverride: true, token).ConfigureAwait(false);
                logger.LogWorker("INFO", "Reconcile", $"Instância '{kv.Key}' reconciliada em execução (PID={kv.Value.ProcessId}).");
                await operationDecisionStore.RecordAsync(new OperationDecisionRecord(
                    Guid.NewGuid().ToString("N")[..12],
                    "Reconciliação de processo ativo",
                    kv.Key,
                    $"Identidade V2 confirmada (PID={kv.Value.ProcessId}); sem arranque duplicado.",
                    startedAtUtc,
                    timeProvider.GetUtcNow(),
                    true,
                    "Reconciliada",
                    "Sistema"), token).ConfigureAwait(false);
            }
            else if (kv.Value.State == InstanceLifecycleState.ExternalConflict)
            {
                logger.LogWorker("WARN", "Reconcile", $"Instância '{kv.Key}' com conflito externo: {kv.Value.Message}");
                await operationDecisionStore.RecordAsync(new OperationDecisionRecord(
                    Guid.NewGuid().ToString("N")[..12],
                    "Reconciliação de processo",
                    kv.Key,
                    kv.Value.Message,
                    startedAtUtc,
                    timeProvider.GetUtcNow(),
                    false,
                    "Conflito externo",
                    "Sistema"), token).ConfigureAwait(false);
            }
        }

        // 6. Restore ONLY instances authorized by the active profile & preferences
        var settings = await autonomousSettingsStore.LoadAsync(token).ConfigureAwait(false);
        var intentsDoc = await intentStore.LoadAsync(token).ConfigureAwait(false);
        var govSettings = governanceManager.GetCurrentSettings();

        if (govSettings.IsAutomationPaused)
        {
            logger.LogWorker("INFO", "Restore", "Automações pausadas: nenhum servidor parado foi iniciado automaticamente.");
            await operationDecisionStore.RecordAsync(new OperationDecisionRecord(
                Guid.NewGuid().ToString("N")[..12],
                "Arranque automático no início do Worker",
                null,
                "Ignorado: automações pausadas temporariamente.",
                startedAtUtc,
                timeProvider.GetUtcNow(),
                true,
                "Adiada",
                "Automática"), token).ConfigureAwait(false);
        }
        else if (govSettings.SelectedProfile == AutonomousOperationProfile.Manual && govSettings.HasExplicitProfileChoice)
        {
            logger.LogWorker("INFO", "Restore", "Perfil Manual ativo: nenhum servidor parado foi iniciado automaticamente.");
        }
        else
        {
            bool explicitAutoOrAssisted = govSettings.SelectedProfile is AutonomousOperationProfile.Assisted or AutonomousOperationProfile.ConservativeAutonomous;
            foreach (var p in profiles)
            {
                var instPolicy = governanceManager.GetInstancePolicy(p.Instance.Id);
                bool hasAuthorizedIntent = settings.RestorePreviouslyActiveServers &&
                    intentsDoc.Intents.TryGetValue(p.Instance.Id, out var rec) &&
                    rec.AuthorizedForRestore &&
                    rec.Intent == ServerOperationalIntent.ShouldRun;

                // Never infer AutoStartWithManager when profile is implicit Manual; only honor prior explicit ShouldRun intent.
                bool allowAutoStart = explicitAutoOrAssisted && instPolicy.AutoStartWithManager;
                if (!allowAutoStart && !hasAuthorizedIntent)
                    continue;

                var snap = lifecycle.GetSnapshot(p.Instance.Id);
                if (snap.State is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.StartRequested or InstanceLifecycleState.ExternalConflict)
                    continue;

                var recPolicy = autoRecovery.GetPolicy(p.Instance.Id);
                if (recPolicy.IsCircuitBroken)
                {
                    await intentStore.SetIntentAsync(p.Instance.Id, ServerOperationalIntent.RecoveryBlocked, "Bloqueado pelo circuit breaker", token: token).ConfigureAwait(false);
                    continue;
                }

                string startReason = instPolicy.AutoStartWithManager
                    ? $"Arranque automático ({govSettings.SelectedProfile})"
                    : "Restaurado pelo Worker após arranque";
                try
                {
                    await StartInstanceAsync(p.Instance.Id, startReason, token, MaintenanceOperationOrigin.Automatic).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogWorker("WARN", "Restore", $"Falha ao restaurar '{p.Instance.Id}': {ex.Message}");
                    await intentStore.SetIntentAsync(p.Instance.Id, ServerOperationalIntent.Failed, ex.Message, token: token).ConfigureAwait(false);
                }
            }
        }

        observation.SampleActiveInstancesAndManager(profiles.Select(p => p.Instance.Id).ToArray());
        // First tick after 1s delivers a real Worker CPU% quickly; steady-state stays at 5s for minimal overhead.
        observationTimer = new Timer(_ => _ = OnObservationTimerAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        await notificationCenter.RecordOrUpdateAsync(
            "Worker autónomo 24/7 operacional",
            $"Worker v{AppMetadata.Version} (sessão {SessionRunId}) iniciado com {profiles.Count} instância(s).",
            NotificationSource.Worker,
            NotificationCategory.Info,
            $"worker-startup",
            targetModule: "Settings",
            token: token).ConfigureAwait(false);
        RecordActivity("Worker autónomo 24/7 pronto.");
        EmitEvent(IpcEventKind.WorkerStatusChanged, null, JsonSerializer.Serialize(GetWorkerStatus(), JsonOptions));
        EmitEvent(IpcEventKind.SystemHealthChanged, null, JsonSerializer.Serialize(GetSystemHealth(), JsonOptions));
    }

    public async Task ReloadProfilesAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        snapshot = await profileStore.ReadAsync().ConfigureAwait(false);
        cachedProfiles = ProfileStore.Entries(snapshot)
            .OfType<JsonObject>()
            .Where(e => e["archived"]?.GetValue<bool>() != true)
            .Select((e, idx) => ServerConfigGenerator.ExtractLaunchProfile(e, idx))
            .ToArray();

        if (observation is not null)
        {
            foreach (var p in cachedProfiles)
                observation.RegisterInstanceCapacity(p.Instance.Id, p.Instance.MaxPlayers);
        }
        EmitEvent(IpcEventKind.SnapshotRefreshRequired, null, null);
    }

    public async Task<InstanceRuntimeSnapshot> StartInstanceAsync(
        string instanceId,
        string? reason = null,
        CancellationToken token = default,
        MaintenanceOperationOrigin origin = MaintenanceOperationOrigin.Manual)
    {
        EnsureStarted();
        var profile = ResolveProfiles().FirstOrDefault(p => p.Instance.Id == instanceId)
            ?? throw new KeyNotFoundException($"Instância '{instanceId}' não encontrada.");

        string effectiveReason = reason ?? "Arranque autorizado";
        var install = ResolveInstallation();
        if (install is not null && maintenanceOrchestrator is not null)
        {
            return await maintenanceOrchestrator.ExecuteCoordinatedActionAsync(
                new MaintenanceOperationRequest(
                    MaintenanceOperationKind.InstanceStart,
                    origin,
                    $"Iniciar {profile.Instance.Name}",
                    install.BaseDirectory,
                    [instanceId],
                    DeduplicationKey: $"inst-start:{instanceId}",
                    ForceAuthorization: origin == MaintenanceOperationOrigin.Manual),
                async (_, ctx, ct) =>
                {
                    ctx.AuthorizeInstanceStart(instanceId);
                    await intentStore.SetIntentAsync(instanceId, ServerOperationalIntent.ShouldRun, effectiveReason, authorizedForRestoreOverride: true, token: ct).ConfigureAwait(false);
                    var s = await lifecycle!.StartAsync(profile, ct).ConfigureAwait(false);
                    await intentStore.SetIntentAsync(instanceId, ServerOperationalIntent.ShouldRun, effectiveReason, s.ProcessId, s.RunId, authorizedForRestoreOverride: true, token: ct).ConfigureAwait(false);
                    RecordActivity($"Instância '{profile.Instance.Name}' iniciada pelo Worker.");
                    return (s, new MaintenanceHandlerResult(true, effectiveReason));
                },
                token).ConfigureAwait(false);
        }

        await intentStore.SetIntentAsync(instanceId, ServerOperationalIntent.ShouldRun, effectiveReason, authorizedForRestoreOverride: true, token: token).ConfigureAwait(false);
        var snap = await lifecycle!.StartAsync(profile, token).ConfigureAwait(false);
        await intentStore.SetIntentAsync(instanceId, ServerOperationalIntent.ShouldRun, effectiveReason, snap.ProcessId, snap.RunId, authorizedForRestoreOverride: true, token: token).ConfigureAwait(false);
        RecordActivity($"Instância '{profile.Instance.Name}' iniciada pelo Worker.");
        return snap;
    }

    public async Task<InstanceRuntimeSnapshot> StopInstanceAsync(
        string instanceId,
        string? reason = null,
        CancellationToken token = default,
        MaintenanceOperationOrigin origin = MaintenanceOperationOrigin.Manual)
    {
        EnsureStarted();
        string effectiveReason = reason ?? "Paragem manual";
        var install = ResolveInstallation();
        if (install is not null && maintenanceOrchestrator is not null)
        {
            return await maintenanceOrchestrator.ExecuteCoordinatedActionAsync(
                new MaintenanceOperationRequest(
                    MaintenanceOperationKind.InstanceStop,
                    origin,
                    $"Parar {instanceId}",
                    install.BaseDirectory,
                    [instanceId],
                    DeduplicationKey: $"inst-stop:{instanceId}",
                    ForceAuthorization: origin == MaintenanceOperationOrigin.Manual),
                async (_, _, ct) =>
                {
                    autoRecovery!.MarkIntentionalStop(instanceId);
                    await intentStore.SetIntentAsync(instanceId, ServerOperationalIntent.ManuallyStopped, effectiveReason, authorizedForRestoreOverride: false, token: ct).ConfigureAwait(false);
                    var s = await lifecycle!.StopAsync(instanceId, ct).ConfigureAwait(false);
                    RecordActivity($"Instância '{instanceId}' parada.");
                    return (s, new MaintenanceHandlerResult(true, effectiveReason));
                },
                token).ConfigureAwait(false);
        }

        autoRecovery!.MarkIntentionalStop(instanceId);
        await intentStore.SetIntentAsync(instanceId, ServerOperationalIntent.ManuallyStopped, effectiveReason, authorizedForRestoreOverride: false, token: token).ConfigureAwait(false);
        var snap = await lifecycle!.StopAsync(instanceId, token).ConfigureAwait(false);
        RecordActivity($"Instância '{instanceId}' parada manualmente.");
        return snap;
    }

    public async Task<InstanceRuntimeSnapshot> RestartInstanceAsync(
        string instanceId,
        string? reason = null,
        CancellationToken token = default,
        MaintenanceOperationOrigin origin = MaintenanceOperationOrigin.Manual)
    {
        EnsureStarted();
        var profile = ResolveProfiles().FirstOrDefault(p => p.Instance.Id == instanceId)
            ?? throw new KeyNotFoundException($"Instância '{instanceId}' não encontrada.");

        string effectiveReason = reason ?? "Reinício autorizado";
        var install = ResolveInstallation();
        if (install is not null && maintenanceOrchestrator is not null)
        {
            return await maintenanceOrchestrator.ExecuteCoordinatedActionAsync(
                new MaintenanceOperationRequest(
                    MaintenanceOperationKind.InstanceRestart,
                    origin,
                    $"Reiniciar {profile.Instance.Name}",
                    install.BaseDirectory,
                    [instanceId],
                    DeduplicationKey: $"inst-restart:{instanceId}",
                    ForceAuthorization: origin == MaintenanceOperationOrigin.Manual),
                async (_, ctx, ct) =>
                {
                    ctx.AuthorizeInstanceStart(instanceId);
                    await intentStore.SetIntentAsync(instanceId, ServerOperationalIntent.ShouldRun, effectiveReason, authorizedForRestoreOverride: true, token: ct).ConfigureAwait(false);
                    var s = await lifecycle!.RestartAsync(profile, ct).ConfigureAwait(false);
                    await intentStore.SetIntentAsync(instanceId, ServerOperationalIntent.ShouldRun, effectiveReason, s.ProcessId, s.RunId, authorizedForRestoreOverride: true, token: ct).ConfigureAwait(false);
                    RecordActivity($"Instância '{profile.Instance.Name}' reiniciada.");
                    return (s, new MaintenanceHandlerResult(true, effectiveReason));
                },
                token).ConfigureAwait(false);
        }

        await intentStore.SetIntentAsync(instanceId, ServerOperationalIntent.ShouldRun, effectiveReason, authorizedForRestoreOverride: true, token: token).ConfigureAwait(false);
        var snap = await lifecycle!.RestartAsync(profile, token).ConfigureAwait(false);
        await intentStore.SetIntentAsync(instanceId, ServerOperationalIntent.ShouldRun, effectiveReason, snap.ProcessId, snap.RunId, authorizedForRestoreOverride: true, token: token).ConfigureAwait(false);
        RecordActivity($"Instância '{profile.Instance.Name}' reiniciada.");
        return snap;
    }

    public async Task<GovernanceSettingsDto> SetAutomationPauseAsync(bool paused, string? reason = null, CancellationToken token = default)
    {
        EnsureStarted();
        var saved = await governanceManager!.SetAutomationPauseAsync(paused, reason, token).ConfigureAwait(false);
        RecordActivity(paused ? $"Automações pausadas: {reason ?? "pedido do utilizador"}" : "Automações retomadas.");
        EmitEvent(IpcEventKind.GovernanceSettingsChanged, null, JsonSerializer.Serialize(saved, JsonOptions));
        if (!paused && maintenanceOrchestrator is not null)
            await maintenanceOrchestrator.ProcessPendingAsync(token).ConfigureAwait(false);
        return saved;
    }

    public async Task<GenericActionResponse> ConfirmPendingMaintenanceAsync(string? operationId = null, CancellationToken token = default)
    {
        EnsureStarted();
        int count = await maintenanceOrchestrator!.ConfirmPendingOperationsAsync(operationId, token).ConfigureAwait(false);
        RecordActivity(count > 0 ? $"{count} operação(ões) confirmada(s) pelo utilizador." : "Nenhuma operação pendente para confirmar.");
        EmitEvent(IpcEventKind.GovernanceSettingsChanged, null, JsonSerializer.Serialize(governanceManager!.GetCurrentSettings(), JsonOptions));
        return new GenericActionResponse(true, count > 0 ? $"{count} operação(ões) confirmada(s) para execução." : "Nenhuma operação pendente.");
    }

    public async Task<RconCommandResponse> SendRconAsync(string instanceId, string command, CancellationToken token = default)
    {
        EnsureStarted();
        var profile = ResolveProfiles().FirstOrDefault(p => p.Instance.Id == instanceId)
            ?? throw new KeyNotFoundException($"Instância '{instanceId}' não encontrada.");

        try
        {
            var lines = await rconService!.SendCommandAsync(instanceId, profile.Instance.Port, command, token).ConfigureAwait(false);
            RecordActivity($"RCON [{instanceId}]: {command.Split(' ', 2)[0]}");
            return new RconCommandResponse(instanceId, true, lines, null);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            return new RconCommandResponse(instanceId, false, [], ex.Message);
        }
    }

    public async Task<PlayersSnapshotDto> QueryPlayersAsync(string instanceId, CancellationToken token = default)
    {
        EnsureStarted();
        var profile = ResolveProfiles().FirstOrDefault(p => p.Instance.Id == instanceId)
            ?? throw new KeyNotFoundException($"Instância '{instanceId}' não encontrada.");

        try
        {
            var res = await rconService!.QueryPlayersAsync(instanceId, profile.Instance.Port, token).ConfigureAwait(false);
            var players = res.Players.Select(p => new ConnectedPlayerDto(p.Name, p.SteamId, p.UserId?.ToString(), p.ConnectedDuration, p.PingMs)).ToArray();
            return new PlayersSnapshotDto(instanceId, res.IsParsed, res.Message, players, timeProvider.GetUtcNow());
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new PlayersSnapshotDto(instanceId, false, ex.Message, [], timeProvider.GetUtcNow());
        }
    }

    public Task<InstanceLogsResponse> GetInstanceLogsAsync(string instanceId, string? query = null)
    {
        EnsureStarted();
        var logStore = observation!.GetOrCreateLogStore(instanceId);
        var snap = logStore.GetSnapshot(query);
        var lines = snap.Entries.Select(e => e.Formatted).ToList();

        string? logsDir = ResolveInstallation()?.Root is string root
            ? ServerConfigGenerator.GetInstanceLogsDirectory(root, instanceId)
            : null;
        bool hasRotatedHistory = false;
        if (!string.IsNullOrWhiteSpace(logsDir) && Directory.Exists(logsDir))
        {
            string mainLog = Path.Combine(logsDir, "server.log");
            hasRotatedHistory = Directory.EnumerateFiles(logsDir, "server.log.*").Any();
            if (lines.Count == 0 && File.Exists(mainLog))
            {
                try
                {
                    using var fs = new FileStream(mainLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs);
                    var diskLines = new List<string>();
                    while (sr.ReadLine() is { } l)
                    {
                        if (string.IsNullOrWhiteSpace(query) || l.Contains(query, StringComparison.OrdinalIgnoreCase))
                            diskLines.Add(l);
                    }
                    lines = diskLines.TakeLast(200).ToList();
                }
                catch { }
            }
        }

        string statusText = lines.Count == 0
            ? "Sem registos"
            : $"{lines.Count} linha(s)" + (hasRotatedHistory ? " · histórico em disco disponível" : "");
        return Task.FromResult(new InstanceLogsResponse(instanceId, lines, statusText, hasRotatedHistory));
    }

    public ConsoleHistoryResponse GetConsoleHistory(string instanceId, string? query = null)
    {
        EnsureStarted();
        var snap = rconService!.GetConsoleSnapshot(instanceId, query);
        var lines = snap.Entries.Select(e => e.Formatted).ToArray();
        return new ConsoleHistoryResponse(instanceId, lines);
    }

    public async Task<PlayersSnapshotDto> KickPlayerAsync(KickPlayerRequest req, CancellationToken token = default)
    {
        EnsureStarted();
        var profile = ResolveProfiles().FirstOrDefault(p => p.Instance.Id == req.InstanceId)
            ?? throw new KeyNotFoundException($"Instância '{req.InstanceId}' não encontrada.");
        var current = await rconService!.QueryPlayersAsync(req.InstanceId, profile.Instance.Port, token).ConfigureAwait(false);
        var match = current.Players.FirstOrDefault(p =>
            string.Equals(p.Name, req.Target, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.SteamId, req.Target, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.UserIdDisplay, req.Target, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new KeyNotFoundException($"Jogador '{req.Target}' não encontrado na instância '{req.InstanceId}'.");

        string cmd = RconCommandBuilder.BuildKick(match, string.IsNullOrWhiteSpace(req.Reason) ? "Expulso pelo administrador" : req.Reason);
        await rconService.SendCommandAsync(req.InstanceId, profile.Instance.Port, cmd, token).ConfigureAwait(false);
        RecordActivity($"Jogador expulso em '{req.InstanceId}': {match.Name}");
        return await QueryPlayersAsync(req.InstanceId, token).ConfigureAwait(false);
    }

    public async Task<PlayersSnapshotDto> BanPlayerAsync(BanPlayerRequest req, CancellationToken token = default)
    {
        EnsureStarted();
        var profile = ResolveProfiles().FirstOrDefault(p => p.Instance.Id == req.InstanceId)
            ?? throw new KeyNotFoundException($"Instância '{req.InstanceId}' não encontrada.");
        var current = await rconService!.QueryPlayersAsync(req.InstanceId, profile.Instance.Port, token).ConfigureAwait(false);
        var match = current.Players.FirstOrDefault(p =>
            string.Equals(p.Name, req.Target, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.SteamId, req.Target, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.UserIdDisplay, req.Target, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new KeyNotFoundException($"Jogador '{req.Target}' não encontrado na instância '{req.InstanceId}'.");

        string cmd = RconCommandBuilder.BuildBan(match, req.DurationMinutes);
        await rconService.SendCommandAsync(req.InstanceId, profile.Instance.Port, cmd, token).ConfigureAwait(false);
        await rconService.SendCommandAsync(req.InstanceId, profile.Instance.Port, "writeid", token).ConfigureAwait(false);
        RecordActivity($"Jogador banido em '{req.InstanceId}': {match.Name} ({req.DurationMinutes} min)");
        return await QueryPlayersAsync(req.InstanceId, token).ConfigureAwait(false);
    }

    public async Task<RconCommandResponse> ChangeMapAsync(ChangeMapRequest req, CancellationToken token = default)
    {
        EnsureStarted();
        string target = req.MapIdOrWorkshop.Trim();
        string normalized = long.TryParse(target, out _) ? $"workshop:{target}" : target;
        string cmd = RconCommandBuilder.BuildChangeLevel(normalized);
        return await SendRconAsync(req.InstanceId, cmd, token).ConfigureAwait(false);
    }

    public async Task<GenericActionResponse> ResetCircuitBreakerAsync(string instanceId, CancellationToken token = default)
    {
        EnsureStarted();
        autoRecovery!.ResetCircuitBreaker(instanceId);
        var intentsDoc = await intentStore.LoadAsync(token).ConfigureAwait(false);
        if (intentsDoc.Intents.TryGetValue(instanceId, out var intent) &&
            intent.Intent == ServerOperationalIntent.RecoveryBlocked)
        {
            await intentStore.SetIntentAsync(instanceId, ServerOperationalIntent.ManuallyStopped, "Circuit breaker rearmado pelo utilizador", authorizedForRestoreOverride: false, token: token).ConfigureAwait(false);
        }
        RecordActivity($"Circuit breaker rearmado para '{instanceId}'.");
        return new GenericActionResponse(true, $"Circuit breaker rearmado para '{instanceId}'.");
    }

    public async Task<GenericActionResponse> SetAutostartAsync(bool enable, string? workerExePath = null, string? customTaskName = null, CancellationToken token = default)
    {
        var current = await autonomousSettingsStore.LoadAsync(token).ConfigureAwait(false);
        var mgr = new WindowsAutostartManager(customAutostartRunner);
        AutostartStatusResult result = enable
            ? await mgr.EnableAsync(workerExePath ?? Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "CS2Servers.Worker.exe"), profileDirectory, customTaskName, token).ConfigureAwait(false)
            : await mgr.DisableAsync(customTaskName, token).ConfigureAwait(false);

        await SaveAutonomousSettingsAsync(current with { StartWithWindows = result.IsEnabled }, token).ConfigureAwait(false);
        return new GenericActionResponse(true, result.Detail, JsonSerializer.Serialize(result, JsonOptions));
    }

    public async Task<AutonomousSettingsDto> SaveAutonomousSettingsAsync(AutonomousSettingsDto settings, CancellationToken token = default)
    {
        var saved = await autonomousSettingsStore.SaveAsync(settings, token).ConfigureAwait(false);
        Volatile.Write(ref cachedAutonomousSettings, saved);
        RecordActivity("Definições do modo autónomo atualizadas.");
        EmitEvent(IpcEventKind.WorkerStatusChanged, null, JsonSerializer.Serialize(GetWorkerStatus(), JsonOptions));
        return saved;
    }

    public async Task<DashboardUpdateSummary> CheckAllUpdatesNowAsync(CancellationToken token = default)
    {
        EnsureStarted();
        await centralUpdateCoordinator!.CheckAllNowAsync(token).ConfigureAwait(false);
        return centralUpdateCoordinator.GetDashboardSummary();
    }

    public async Task<DashboardUpdateSummary> SyncUpdatesFromDiskAsync(CancellationToken token = default)
    {
        EnsureStarted();
        return await centralUpdateCoordinator!.SyncFromPersistedVerificationAsync(token).ConfigureAwait(false);
    }

    public async Task<DashboardUpdateSummary> GetUpdatesWithFreshSyncAsync(CancellationToken token = default)
    {
        EnsureStarted();
        if (centralUpdateCoordinator!.HasNewerPersistedVerificationFiles())
            return await centralUpdateCoordinator.SyncFromPersistedVerificationAsync(token).ConfigureAwait(false);
        return centralUpdateCoordinator.GetDashboardSummary();
    }

    public Task<ComponentUpdateRecord> CheckSingleUpdateNowAsync(ManagedComponentKind kind, CancellationToken token = default)
    {
        EnsureStarted();
        return centralUpdateCoordinator!.CheckComponentNowAsync(kind, token);
    }

    public Task EnqueueSingleUpdateNowAsync(ManagedComponentKind kind, CancellationToken token = default)
    {
        EnsureStarted();
        return centralUpdateCoordinator!.EnqueueUpdateNowAsync(kind, token);
    }

    public Task<int> EnqueueGroupedUpdatesAsync(CancellationToken token = default)
    {
        EnsureStarted();
        return centralUpdateCoordinator!.EnqueueGroupedPendingUpdatesAsync(token);
    }

    public Task ProcessMaintenancePendingAsync(CancellationToken token = default)
    {
        EnsureStarted();
        return maintenanceOrchestrator!.ProcessPendingAsync(token);
    }

    public async Task<BackupCatalogEntry> CreateBackupNowAsync(CreateBackupRequest req, CancellationToken token = default)
    {
        EnsureStarted();
        try
        {
            var created = await backupService!.CreateBackupAsync(req, null, token).ConfigureAwait(false);
            await notificationCenter.ResolveByKeyAsync("backup-failure", $"Backup '{created.Name}' concluído", token).ConfigureAwait(false);
            await notificationCenter.RecordOrUpdateAsync(
                $"Backup criado: {created.Name}",
                $"Modo {created.Mode} concluído com integridade verificada.",
                NotificationSource.Backups,
                NotificationCategory.Success,
                $"backup-ok:{created.Id}",
                correlationId: created.Id,
                targetModule: "Backups",
                token: token).ConfigureAwait(false);
            RecordActivity($"Backup criado: {created.Name}");
            return created;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await notificationCenter.RecordOrUpdateAsync(
                $"Falha ao criar backup '{req.Name}'",
                ex.Message,
                NotificationSource.Backups,
                NotificationCategory.Error,
                "backup-failure",
                isResolvableAlert: true,
                instanceOrComponentId: req.TargetInstanceId ?? "Backups",
                targetModule: "Backups",
                token: CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<AutomationHistoryEntry> RunAutomationTaskNowAsync(string taskId, CancellationToken token = default)
    {
        EnsureStarted();
        var res = await automationScheduler!.RunTaskNowAsync(taskId).ConfigureAwait(false);
        RecordActivity($"Tarefa '{res.TaskName}': {res.Status}");
        return res;
    }

    public void RequestShutdown(bool stopServers, string? reason = null)
    {
        stopServersOnDispose = stopServers;
        logger.LogWorker("INFO", "Shutdown", $"Encerramento solicitado (PararServidores={stopServers}): {reason ?? "Pedido administrativo"}.");
        ShutdownRequested?.Invoke(stopServers);
    }

    public WorkerStatusDto GetWorkerStatus()
    {
        var now = timeProvider.GetUtcNow();
        var profiles = ResolveProfiles();
        var metrics = observation?.GetLastManagerMetrics();
        var maintDoc = maintenanceOrchestrator?.GetSnapshot();
        var activeMaint = maintDoc?.Queue.FirstOrDefault(q => q.State.IsInProgress());
        var settings = Volatile.Read(ref cachedAutonomousSettings) ?? AutonomousSettingsStore.CreateDefaults();
        string sid = cachedUserSid;
        string account = cachedWindowsAccount;
        if (string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(account))
        {
            (sid, account) = WorkerSingleInstanceGuard.ResolveCurrentWindowsIdentity();
            cachedUserSid = sid;
            cachedWindowsAccount = account;
        }

        int activeCount = lifecycle is null
            ? 0
            : profiles.Count(p => lifecycle.GetSnapshot(p.Instance.Id).State is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.StartRequested);

        var services = new List<WorkerServiceHealthDto>
        {
            new("Lifecycle", lifecycle is not null ? "Healthy" : "Stopped", $"{activeCount}/{profiles.Count} instâncias ativas", now),
            new("Scheduler", automationScheduler?.IsInitialized == true ? "Healthy" : "Initializing", $"{automationScheduler?.GetTasksSnapshot().Count ?? 0} tarefas", now),
            new("MaintenanceOrchestrator", maintenanceOrchestrator is not null ? "Healthy" : "Stopped", activeMaint is not null ? activeMaint.Title : "Inativo", now),
            new("CentralUpdates", centralUpdateCoordinator is not null ? "Healthy" : "Stopped", centralUpdateCoordinator?.GetDashboardSummary().LastCheckedDisplayText ?? "—", now),
            new("AutoRecovery", autoRecovery is not null ? "Healthy" : "Stopped", "Monitorização de quedas ativa", now)
        };

        using var proc = Process.GetCurrentProcess();
        return new WorkerStatusDto(
            IsOnline: disposed == 0,
            Version: AppMetadata.Version,
            ProtocolVersion: IpcProtocol.CurrentVersion,
            ProcessId: proc.Id,
            WindowsSessionId: proc.SessionId,
            SessionRunId: SessionRunId,
            WindowsAccount: account,
            UserSid: sid,
            ProfileDirectory: profileDirectory,
            InstallationRoot: activeInstallationRoot ?? InstallationPathConfig.ReadSelectedRoot(profileDirectory),
            BasePathCanonical: activeBaseCanonical,
            StartedAtUtc: startedAtUtc,
            UptimeSeconds: Math.Max(0, (now - startedAtUtc).TotalSeconds),
            CpuPercent: metrics?.CpuPercent,
            PrivateMemoryMb: Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 1),
            WorkingSetMb: Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
            ManagedServersTotal: profiles.Count,
            ManagedServersActive: activeCount,
            HasActiveNonInterruptibleMaintenance: activeMaint is not null,
            ActiveMaintenanceTitle: activeMaint?.Title,
            LastActivityUtc: lastActivityUtc,
            AutostartEnabled: settings.StartWithWindows,
            AutostartScope: WindowsAutostartManager.LogonScopeDescription,
            Services: services);
    }

    public WorkerDiagnosticsDto GetDiagnostics()
    {
        var status = GetWorkerStatus();
        return new WorkerDiagnosticsDto(
            status,
            LockMetadata?.CommandPipeName ?? IpcProtocol.BuildCommandPipeName(profileDirectory, status.UserSid),
            LockMetadata?.EventPipeName ?? IpcProtocol.BuildEventPipeName(profileDirectory, status.UserSid),
            logger.WorkerLogPath,
            logger.IpcLogPath,
            logger.ReadWorkerTail(80),
            logger.ReadIpcTail(80),
            Volatile.Read(ref activeEventSubscribers),
            Interlocked.Read(ref totalRequestsHandled),
            Interlocked.Read(ref rejectedRequests),
            timeProvider.GetUtcNow());
    }

    public async Task<OperationalSnapshotDto> BuildOperationalSnapshotAsync(CancellationToken token = default)
    {
        var profiles = ResolveProfiles();
        var intentsDoc = await intentStore.LoadAsync(token).ConfigureAwait(false);
        var settings = await autonomousSettingsStore.LoadAsync(token).ConfigureAwait(false);

        var runtimes = profiles.Select(p =>
        {
            var s = lifecycle!.GetSnapshot(p.Instance.Id);
            intentsDoc.Intents.TryGetValue(p.Instance.Id, out var intent);
            return new InstanceRuntimeDto(
                s.InstanceId,
                s.State.ToString(),
                s.StatusLabel,
                s.Message,
                s.RunId?.ToString("N"),
                s.Generation,
                s.ProcessId,
                s.StartedAtUtc,
                s.ConfirmedPort,
                s.ConfirmedSlots,
                s.IsIdentityConfirmed,
                s.HasSlotMismatch,
                (intent?.Intent ?? ServerOperationalIntent.ManuallyStopped).ToString(),
                intent?.Reason ?? "");
        }).ToArray();

        var obsList = profiles.Select(p =>
        {
            var o = observation!.GetObservation(p.Instance.Id);
            var ls = lifecycle!.GetSnapshot(p.Instance.Id);
            return MapObservationDto(o, ls, timeProvider.GetUtcNow());
        }).ToArray();

        string? dashJson = centralUpdateCoordinator is not null
            ? JsonSerializer.Serialize(centralUpdateCoordinator.GetDashboardSummary(), JsonOptions)
            : null;
        string? compJson = centralUpdateCoordinator is not null
            ? JsonSerializer.Serialize(centralUpdateCoordinator.GetSnapshot(), JsonOptions)
            : null;
        string? maintJson = maintenanceOrchestrator is not null
            ? JsonSerializer.Serialize(maintenanceOrchestrator.GetSnapshot(), JsonOptions)
            : null;
        string healthJson = JsonSerializer.Serialize(GetSystemHealth(), JsonOptions);
        string notifSummaryJson = JsonSerializer.Serialize(notificationCenter.Query(new NotificationQueryRequest(PageSize: 10)), JsonOptions);

        IReadOnlyList<string> activities;
        lock (activitySync)
            activities = recentActivities.ToArray();

        return new OperationalSnapshotDto(
            GetWorkerStatus(),
            settings,
            runtimes,
            obsList,
            dashJson,
            compJson,
            maintJson,
            JsonSerializer.Serialize(automationScheduler?.GetTasksSnapshot() ?? [], JsonOptions),
            JsonSerializer.Serialize(autoRecovery?.GetRuntimeStatesSnapshot() ?? [], JsonOptions),
            JsonSerializer.Serialize(await backupService!.ListBackupsAsync(token).ConfigureAwait(false), JsonOptions),
            activities,
            timeProvider.GetUtcNow(),
            healthJson,
            notifSummaryJson);
    }

    public SystemHealthSummaryDto GetSystemHealth()
    {
        var profiles = ResolveProfiles();
        var snapshots = lifecycle is null
            ? []
            : profiles.Select(p => lifecycle.GetSnapshot(p.Instance.Id)).ToArray();
        var recStates = autoRecovery?.GetRuntimeStatesSnapshot() ?? [];
        var maintDoc = maintenanceOrchestrator?.GetSnapshot();
        var notifSummary = notificationCenter.Query(new NotificationQueryRequest(PageSize: 10));
        int pendingUpdates = centralUpdateCoordinator?.GetDashboardSummary().PendingUpdatesCount ?? 0;

        return SystemHealthEvaluator.Evaluate(
            isWorkerModeEnabled: true,
            workerOnline: disposed == 0 && Volatile.Read(ref started) != 0,
            snapshots,
            recStates,
            maintDoc,
            notifSummary,
            pendingUpdates,
            timeProvider.GetUtcNow());
    }

    internal void TrackRequestHandled(bool accepted)
    {
        Interlocked.Increment(ref totalRequestsHandled);
        if (!accepted) Interlocked.Increment(ref rejectedRequests);
    }

    internal void UpdateSubscriberCount(int count) => Volatile.Write(ref activeEventSubscribers, count);
    internal void SetIpcServerAttached(bool attached) => Volatile.Write(ref ipcServerAttached, attached ? 1 : 0);

    internal IReadOnlyList<InstanceLaunchProfile> GetActiveLaunchProfiles() => ResolveProfiles();
    internal Installation? GetActiveInstallation() => ResolveInstallation();
    internal SteamWorkshopService? Workshop => workshopService;
    internal FrameworkManagerService? Frameworks => frameworkService;
    internal PluginManagerService? Plugins => pluginService;
    internal MapRotationStore RotationStore => rotationStore;
    internal InstanceLifecycleManager? Lifecycle => lifecycle;
    internal InstanceObservationService? Observation => observation;
    internal RconService? Rcon => rconService;
    internal AutomationSchedulerService? Scheduler => automationScheduler;
    internal AutoRecoveryCoordinator? AutoRecovery => autoRecovery;
    internal MaintenanceOrchestratorService? Maintenance => maintenanceOrchestrator;
    internal BackupService? Backups => backupService;
    internal CentralUpdateCoordinatorService? CentralUpdates => centralUpdateCoordinator;
    internal SelfUpdateCoordinatorService? SelfUpdates => selfUpdateCoordinator;
    internal OperationalIntentStore IntentStore => intentStore;
    internal AutonomousSettingsStore SettingsStore => autonomousSettingsStore;
    internal NotificationCenterService Notifications => notificationCenter;
    internal UnifiedHistoryService UnifiedHistory => unifiedHistory;
    internal GovernanceManagerService? Governance => governanceManager;

    private async Task OnSchedulerTickAsync(CancellationToken token)
    {
        if (disposed != 0) return;
        try
        {
            if (pluginAutoUpdate is not null)
                await pluginAutoUpdate.OnSchedulerTickAsync(token).ConfigureAwait(false);
            if (centralUpdateCoordinator is not null)
                await centralUpdateCoordinator.OnSchedulerTickAsync(token).ConfigureAwait(false);
            if (selfUpdateCoordinator is not null)
                await selfUpdateCoordinator.OnSchedulerTickAsync(token).ConfigureAwait(false);
            if (maintenanceOrchestrator is not null)
                await maintenanceOrchestrator.ProcessPendingAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogWorker("WARN", "SchedulerTick", ex.Message);
        }
    }

    private Task OnObservationTimerAsync()
    {
        if (disposed != 0 || observation is null) return Task.CompletedTask;
        if (Interlocked.Exchange(ref observationTickBusy, 1) == 1) return Task.CompletedTask;
        try
        {
            string[] ids = ResolveProfiles().Select(p => p.Instance.Id).ToArray();
            observation.SampleActiveInstancesAndManager(ids);
        }
        catch { }
        finally
        {
            Volatile.Write(ref observationTickBusy, 0);
        }
        return Task.CompletedTask;
    }

    private void SubscribeCoreEvents()
    {
        lifecycle!.SnapshotChanged += snap =>
        {
            _ = UpdateIntentFromSnapshotAsync(snap);
            _ = NotifyFromLifecycleAsync(snap);
            siteIntegrationSync?.NotifyInstanceStateChanged();
            EmitEvent(IpcEventKind.InstanceStateChanged, snap.InstanceId, JsonSerializer.Serialize(new InstanceRuntimeDto(
                snap.InstanceId,
                snap.State.ToString(),
                snap.StatusLabel,
                snap.Message,
                snap.RunId?.ToString("N"),
                snap.Generation,
                snap.ProcessId,
                snap.StartedAtUtc,
                snap.ConfirmedPort,
                snap.ConfirmedSlots,
                snap.IsIdentityConfirmed,
                snap.HasSlotMismatch,
                "",
                ""), JsonOptions));
        };

        observation!.ObservationUpdated += obs =>
        {
            var ls = lifecycle.GetSnapshot(obs.InstanceId);
            EmitEvent(IpcEventKind.ObservationUpdated, obs.InstanceId, JsonSerializer.Serialize(MapObservationDto(obs, ls, timeProvider.GetUtcNow()), JsonOptions));
        };

        observation.ManagerMetricsUpdated += _ =>
        {
            if (disposed != 0) return;
            if (Volatile.Read(ref ipcServerAttached) != 0 && Volatile.Read(ref activeEventSubscribers) <= 0)
                return;
            EmitEvent(IpcEventKind.WorkerStatusChanged, null, JsonSerializer.Serialize(GetWorkerStatus(), JsonOptions));
        };

        autoRecovery!.RecoveryEventRecorded += entry => _ = NotifyFromRecoveryAsync(entry);
        rconService!.ConsoleUpdated += id => EmitEvent(IpcEventKind.ConsoleUpdated, id, null);
        maintenanceOrchestrator!.StateChanged += () =>
        {
            _ = NotifyFromMaintenanceAsync();
            EmitEvent(IpcEventKind.MaintenanceUpdated, null, JsonSerializer.Serialize(maintenanceOrchestrator.GetSnapshot(), JsonOptions));
        };
        centralUpdateCoordinator!.StateChanged += () =>
        {
            _ = NotifyFromComponentUpdatesAsync();
            EmitEvent(IpcEventKind.UpdatesChanged, null, JsonSerializer.Serialize(centralUpdateCoordinator.GetDashboardSummary(), JsonOptions));
        };
        selfUpdateCoordinator!.StateChanged += () =>
        {
            _ = NotifyFromSelfUpdateAsync();
            EmitEvent(IpcEventKind.SelfUpdateChanged, null, JsonSerializer.Serialize(selfUpdateCoordinator.GetStatusSnapshot(), JsonOptions));
        };
        automationScheduler!.HistoryChanged += () => EmitEvent(IpcEventKind.AutomationsChanged, null, null);
        notificationCenter.Changed += () =>
        {
            var summary = notificationCenter.Query(new NotificationQueryRequest(PageSize: 10));
            EmitEvent(IpcEventKind.NotificationsChanged, null, JsonSerializer.Serialize(summary, JsonOptions));
            EmitEvent(IpcEventKind.SystemHealthChanged, null, JsonSerializer.Serialize(GetSystemHealth(), JsonOptions));
        };
        governanceManager!.Changed += () =>
        {
            EmitEvent(IpcEventKind.GovernanceSettingsChanged, null, JsonSerializer.Serialize(governanceManager.GetCurrentSettings(), JsonOptions));
        };
    }

    private Task DispatchExternalAlertNonBlockingAsync(NotificationItemDto item)
    {
        if (disposed != 0 || externalAlertChannel is null || governanceManager is null)
            return Task.CompletedTask;

        var settings = governanceManager.GetCurrentSettings().ExternalAlerts;
        if (!DiscordWebhookAlertChannel.ShouldDispatch(item, settings))
            return Task.CompletedTask;

        string? url = governanceManager.TryUnprotectWebhookUrl();
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var res = await externalAlertChannel.SendAsync(item, settings, url, cts.Token).ConfigureAwait(false);
                if (!res.Succeeded && !res.FilteredOut && !res.RateLimited)
                    logger.LogWorker("WARN", "ExternalAlert", res.Summary);
            }
            catch (Exception ex)
            {
                logger.LogWorker("WARN", "ExternalAlert", SensitiveDataSanitizer.SanitizeText(ex.Message));
            }
        });
        return Task.CompletedTask;
    }

    internal async Task<GenericActionResponse> TestExternalAlertChannelAsync(CancellationToken token)
    {
        EnsureStarted();
        if (externalAlertChannel is null || governanceManager is null)
            return new GenericActionResponse(false, "Canal externo não inicializado.");

        var settings = governanceManager.GetCurrentSettings().ExternalAlerts;
        string? url = governanceManager.TryUnprotectWebhookUrl();
        var res = await externalAlertChannel.SendTestAsync(settings, url, token).ConfigureAwait(false);
        return new GenericActionResponse(res.Succeeded, res.Summary);
    }

    private IReadOnlyList<SiteIntegrationInstanceInput> BuildSiteIntegrationInstances()
    {
        var list = new List<SiteIntegrationInstanceInput>(cachedProfiles.Length);
        foreach (var profile in cachedProfiles)
        {
            var ls = lifecycle?.GetSnapshot(profile.Instance.Id);
            var obs = observation?.GetObservation(profile.Instance.Id);
            list.Add(new SiteIntegrationInstanceInput(
                profile.Instance.Id,
                profile.Instance.Name,
                ls?.ConfirmedPort ?? profile.Instance.Port,
                ls?.State ?? InstanceLifecycleState.Stopped,
                obs?.Players.Count,
                obs?.Players.MaxSlots ?? profile.Instance.MaxPlayers,
                obs?.CurrentMap));
        }
        return list;
    }

    public async Task<SiteIntegrationsSnapshotDto> GetSiteIntegrationsAsync(CancellationToken token = default)
    {
        EnsureStarted();
        return await siteIntegrationSync!.GetSnapshotAsync(token).ConfigureAwait(false);
    }

    public async Task<SiteSyncActionResultDto> SaveSiteIntegrationAsync(SaveSiteIntegrationRequest request, CancellationToken token = default)
    {
        EnsureStarted();
        var res = await siteIntegrationSync!.SaveSiteAsync(request, token).ConfigureAwait(false);
        if (res.Succeeded)
            RecordActivity($"Integração de site guardada: {request.Name}");
        return res;
    }

    public async Task<SiteSyncActionResultDto> DeleteSiteIntegrationAsync(string siteId, CancellationToken token = default)
    {
        EnsureStarted();
        var res = await siteIntegrationSync!.DeleteSiteAsync(siteId, token).ConfigureAwait(false);
        if (res.Succeeded)
            RecordActivity("Integração de site removida.");
        return res;
    }

    public async Task<SiteSyncActionResultDto> SetSiteIntegrationPausedAsync(string siteId, bool paused, CancellationToken token = default)
    {
        EnsureStarted();
        var res = await siteIntegrationSync!.SetPausedAsync(siteId, paused, token).ConfigureAwait(false);
        if (res.Succeeded)
            RecordActivity(paused ? "Integração de site pausada." : "Integração de site retomada.");
        return res;
    }

    public async Task<SiteSyncActionResultDto> TestSiteIntegrationAsync(string siteId, CancellationToken token = default)
    {
        EnsureStarted();
        return await siteIntegrationSync!.TestConnectionAsync(siteId, token).ConfigureAwait(false);
    }

    public async Task<SiteSyncActionResultDto> SyncSiteIntegrationNowAsync(string siteId, CancellationToken token = default)
    {
        EnsureStarted();
        return await siteIntegrationSync!.SyncNowAsync(siteId, forceIpRefresh: true, token).ConfigureAwait(false);
    }

    public async Task<SiteSyncActionResultDto> RecoverSiteIntegrationSyncAsync(string siteId, CancellationToken token = default)
    {
        EnsureStarted();
        return await siteIntegrationSync!.RecoverSyncAsync(siteId, token).ConfigureAwait(false);
    }

    public async Task<SiteSyncActionResultDto> SyncSiteInstanceNowAsync(string siteId, string instanceId, CancellationToken token = default)
    {
        EnsureStarted();
        return await siteIntegrationSync!.SyncSingleInstanceAsync(siteId, instanceId, token).ConfigureAwait(false);
    }

    public async Task<SiteSyncActionResultDto> TestSiteInstanceAsync(string siteId, string instanceId, CancellationToken token = default)
    {
        EnsureStarted();
        return await siteIntegrationSync!.TestSingleInstanceAsync(siteId, instanceId, token).ConfigureAwait(false);
    }

    public async Task<SiteSyncActionResultDto> ValidateAndUpdateSiteCredentialAsync(ValidateAndUpdateCredentialRequest request, CancellationToken token = default)
    {
        EnsureStarted();
        var res = await siteIntegrationSync!.ValidateAndUpdateCredentialAsync(request, token).ConfigureAwait(false);
        if (res.Succeeded)
            RecordActivity("Credencial da integração validada e atualizada.");
        return res;
    }

    internal CentralDiagnosticsReportDto GetCentralDiagnostics()
    {
        EnsureStarted();
        var status = GetWorkerStatus();
        string watchdogSummary = "Autónomo desativado";
        try
        {
            var settings = autonomousSettingsStore.LoadAsync().GetAwaiter().GetResult();
            watchdogSummary = settings.RecoverWorkerAfterFailure
                ? $"Recuperação ativa (máx {settings.MaxWorkerRestartAttempts} tentativas / {settings.WorkerFailureWindowMinutes} min)"
                : "Recuperação automática do Worker desativada";
        }
        catch { }

        string updaterPath = Path.Combine(installDirectory, "CS2Servers.Updater.exe");
        return CentralDiagnosticsService.BuildReport(
            profileDirectory: profileDirectory,
            installRoot: ResolveInstallation()?.Root,
            workerStatus: status,
            selfUpdateStatus: selfUpdateCoordinator?.GetStatusSnapshot(),
            componentDoc: centralUpdateCoordinator?.GetSnapshot(),
            maintDoc: maintenanceOrchestrator?.GetSnapshot(),
            notifications: notificationCenter.Query(new NotificationQueryRequest(PageSize: 50)),
            governance: governanceManager!.GetCurrentSettings(),
            recentFailureLogs: logger.ReadWorkerTail(30),
            watchdogStatus: watchdogSummary,
            updaterExecutablePath: updaterPath,
            utcNow: timeProvider.GetUtcNow());
    }

    private async Task NotifyFromLifecycleAsync(InstanceRuntimeSnapshot snap)
    {
        try
        {
            var prev = lastNotifiedLifecycleStates.GetOrAdd(snap.InstanceId, InstanceLifecycleState.Unknown);
            if (prev == snap.State)
                return;
            lastNotifiedLifecycleStates[snap.InstanceId] = snap.State;

            string displayName = ResolveProfiles().FirstOrDefault(p => p.Instance.Id == snap.InstanceId)?.Instance.Name ?? snap.InstanceId;
            if (snap.State == InstanceLifecycleState.Ready)
            {
                await notificationCenter.ResolveByKeyAsync($"server-fail:{snap.InstanceId}", $"{displayName} voltou ao estado operacional", CancellationToken.None).ConfigureAwait(false);
                await notificationCenter.ResolveByKeyAsync($"{LegacyRetakeCleanupService.NotificationKeyPrefix}{snap.InstanceId}", $"{displayName} reiniciado com a configuração original", CancellationToken.None).ConfigureAwait(false);
                await notificationCenter.RecordOrUpdateAsync(
                    $"Servidor '{displayName}' operacional",
                    $"Instância '{snap.InstanceId}' pronta na porta {snap.ConfirmedPort ?? 0} (PID {snap.ProcessId}).",
                    NotificationSource.Cs2Server,
                    NotificationCategory.Success,
                    $"server-ready:{snap.InstanceId}",
                    instanceOrComponentId: snap.InstanceId,
                    correlationId: snap.RunId?.ToString("N")[..Math.Min(12, snap.RunId.Value.ToString("N").Length)],
                    targetModule: "Servers").ConfigureAwait(false);
            }
            else if (snap.State == InstanceLifecycleState.Stopped && prev is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Stopping)
            {
                await notificationCenter.ResolveByKeyAsync($"{LegacyRetakeCleanupService.NotificationKeyPrefix}{snap.InstanceId}", $"{displayName} parado; configuração original pronta para o próximo arranque", CancellationToken.None).ConfigureAwait(false);
                await notificationCenter.RecordOrUpdateAsync(
                    $"Servidor '{displayName}' parado",
                    snap.Message,
                    NotificationSource.Cs2Server,
                    NotificationCategory.Info,
                    $"server-stop:{snap.InstanceId}",
                    instanceOrComponentId: snap.InstanceId,
                    targetModule: "Servers").ConfigureAwait(false);
            }
            else if (snap.State is InstanceLifecycleState.Failed or InstanceLifecycleState.ExternalConflict)
            {
                if (governanceManager?.GetInstancePolicy(snap.InstanceId).NotifyOnFailure == false)
                    return;
                bool conflict = snap.State == InstanceLifecycleState.ExternalConflict;
                await notificationCenter.RecordOrUpdateAsync(
                    conflict ? $"Conflito de processo externo em '{displayName}'" : $"Falha no servidor '{displayName}'",
                    snap.Message,
                    conflict ? NotificationSource.Security : NotificationSource.Cs2Server,
                    conflict ? NotificationCategory.Critical : NotificationCategory.Error,
                    $"server-fail:{snap.InstanceId}",
                    isResolvableAlert: true,
                    instanceOrComponentId: snap.InstanceId,
                    correlationId: snap.RunId?.ToString("N")[..Math.Min(12, snap.RunId.Value.ToString("N").Length)],
                    targetModule: "Servers").ConfigureAwait(false);
            }
        }
        catch { }
    }

    private async Task NotifyFromRecoveryAsync(AutomationHistoryEntry entry)
    {
        try
        {
            string targetId = string.IsNullOrWhiteSpace(entry.TargetLabel) ? "AutoRecovery" : entry.TargetLabel;
            if (entry.Status == AutomationExecutionStatus.Succeeded)
            {
                await notificationCenter.ResolveByKeyAsync($"recovery-cb:{targetId}", entry.Message, CancellationToken.None).ConfigureAwait(false);
                await notificationCenter.ResolveByKeyAsync($"recovery-fail:{targetId}", entry.Message, CancellationToken.None).ConfigureAwait(false);
                await notificationCenter.RecordOrUpdateAsync(
                    $"Recuperação automática concluída ({targetId})",
                    entry.Message,
                    NotificationSource.AutoRecovery,
                    NotificationCategory.Success,
                    $"recovery-ok:{targetId}",
                    instanceOrComponentId: targetId,
                    correlationId: entry.Id,
                    targetModule: "Automations").ConfigureAwait(false);
            }
            else if (entry.Status == AutomationExecutionStatus.Failed)
            {
                if (governanceManager?.GetInstancePolicy(targetId).NotifyOnFailure == false)
                    return;
                bool cbOpen = autoRecovery?.GetPolicy(targetId).IsCircuitBroken == true;
                await notificationCenter.RecordOrUpdateAsync(
                    cbOpen ? $"Circuit breaker ativo em '{targetId}'" : $"Falha na recuperação automática ({targetId})",
                    entry.Message,
                    NotificationSource.AutoRecovery,
                    cbOpen ? NotificationCategory.Critical : NotificationCategory.Error,
                    cbOpen ? $"recovery-cb:{targetId}" : $"recovery-fail:{targetId}",
                    isResolvableAlert: true,
                    instanceOrComponentId: targetId,
                    correlationId: entry.Id,
                    targetModule: "Automations").ConfigureAwait(false);
            }
        }
        catch { }
    }

    private async Task NotifyFromMaintenanceAsync()
    {
        try
        {
            if (maintenanceOrchestrator is null) return;
            var doc = maintenanceOrchestrator.GetSnapshot();

            List<string> newlyBlocked = [];
            List<string> unblocked = [];
            List<MaintenanceOperationRecord> newTerminals = [];

            lock (notifyStateSync)
            {
                var currentBlocked = doc.BlockedBasesRequiringRecovery.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (string b in currentBlocked)
                {
                    if (activeBlockedBaseKeys.Add(b))
                        newlyBlocked.Add(b);
                }
                foreach (string prev in activeBlockedBaseKeys.ToArray())
                {
                    if (!currentBlocked.Contains(prev))
                    {
                        activeBlockedBaseKeys.Remove(prev);
                        unblocked.Add(prev);
                    }
                }

                foreach (var h in doc.History.TakeLast(15))
                {
                    string key = $"{h.Id}:{h.State}";
                    if (notifiedMaintenanceTerminalKeys.Add(key))
                        newTerminals.Add(h);
                }
            }

            foreach (string b in unblocked)
                await notificationCenter.ResolveByKeyAsync($"maint-blocked:{b}", "Bloqueio de recuperação limpo.", CancellationToken.None).ConfigureAwait(false);

            foreach (string b in newlyBlocked)
            {
                string reason = doc.BlockedBasesRequiringRecovery.TryGetValue(b, out string? r) ? r : "Base bloqueada após falha crítica.";
                await notificationCenter.RecordOrUpdateAsync(
                    "Base CS2 bloqueada a aguardar recuperação",
                    reason,
                    NotificationSource.Maintenance,
                    NotificationCategory.Critical,
                    $"maint-blocked:{b}",
                    isResolvableAlert: true,
                    instanceOrComponentId: b,
                    targetModule: "Automations").ConfigureAwait(false);
            }

            foreach (var op in newTerminals)
            {
                var (src, cat, resolvable) = op.Kind switch
                {
                    MaintenanceOperationKind.Cs2BaseUpdate => (NotificationSource.Cs2Base, MapMaintCategory(op.State), op.State is MaintenanceOperationState.Failed or MaintenanceOperationState.RecoveryRequired),
                    MaintenanceOperationKind.SteamCmdUpdate => (NotificationSource.SteamCmd, MapMaintCategory(op.State), op.State is MaintenanceOperationState.Failed or MaintenanceOperationState.RecoveryRequired),
                    MaintenanceOperationKind.FrameworkInstall or MaintenanceOperationKind.FrameworkUpdate => (NotificationSource.Frameworks, MapMaintCategory(op.State), false),
                    MaintenanceOperationKind.PluginInstall or MaintenanceOperationKind.PluginUpdate or MaintenanceOperationKind.PluginRemove => (NotificationSource.Plugins, MapMaintCategory(op.State), false),
                    MaintenanceOperationKind.WorkshopUpdate => (NotificationSource.Workshop, MapMaintCategory(op.State), false),
                    _ => (NotificationSource.Maintenance, MapMaintCategory(op.State), op.State is MaintenanceOperationState.RecoveryRequired or MaintenanceOperationState.Failed)
                };

                await notificationCenter.RecordOrUpdateAsync(
                    $"{op.Title} — {op.State.ToDisplayLabel()}",
                    op.FailureReason ?? op.ResultSummary ?? op.Progress.PhaseLabel,
                    src,
                    cat,
                    $"maint-op:{op.Id}",
                    isResolvableAlert: resolvable,
                    instanceOrComponentId: op.AffectedInstanceIds.FirstOrDefault() ?? op.Kind.ToString(),
                    correlationId: op.Id,
                    targetModule: "Automations").ConfigureAwait(false);
            }
        }
        catch { }
    }

    private static NotificationCategory MapMaintCategory(MaintenanceOperationState state) => state switch
    {
        MaintenanceOperationState.Completed => NotificationCategory.Success,
        MaintenanceOperationState.RolledBack or MaintenanceOperationState.Quarantined or MaintenanceOperationState.Deferred => NotificationCategory.Warning,
        MaintenanceOperationState.Failed => NotificationCategory.Error,
        MaintenanceOperationState.RecoveryRequired => NotificationCategory.Critical,
        _ => NotificationCategory.Info
    };

    private async Task NotifyFromComponentUpdatesAsync()
    {
        try
        {
            if (centralUpdateCoordinator is null) return;
            var snap = centralUpdateCoordinator.GetSnapshot();
            foreach (var c in snap.Components)
            {
                string key = $"{c.State}:{c.LatestAvailableVersion}:{c.LastResultSummary}";
                string dictKey = c.ComponentKind.ToString();
                if (lastNotifiedComponentKeys.TryGetValue(dictKey, out string? prev) && prev == key)
                    continue;
                lastNotifiedComponentKeys[dictKey] = key;

                var src = c.ComponentKind switch
                {
                    ManagedComponentKind.Cs2Base => NotificationSource.Cs2Base,
                    ManagedComponentKind.SteamCmd => NotificationSource.SteamCmd,
                    ManagedComponentKind.MetamodSource or ManagedComponentKind.CounterStrikeSharp or ManagedComponentKind.Cs2Fixes => NotificationSource.Frameworks,
                    ManagedComponentKind.Plugins => NotificationSource.Plugins,
                    ManagedComponentKind.Workshop => NotificationSource.Workshop,
                    _ => NotificationSource.Maintenance
                };

                if (c.State == ComponentUpdateState.UpToDate)
                {
                    await notificationCenter.ResolveByKeyAsync($"comp-upd-fail:{dictKey}", "Atualizado", CancellationToken.None).ConfigureAwait(false);
                    await notificationCenter.ResolveByKeyAsync($"comp-upd-avail:{dictKey}", "Atualizado", CancellationToken.None).ConfigureAwait(false);
                }
                else if (c.State == ComponentUpdateState.UpdateAvailable)
                {
                    await notificationCenter.RecordOrUpdateAsync(
                        $"Atualização disponível: {c.ComponentKind.ToDisplayName()}",
                        $"Nova versão {c.LatestAvailableVersion ?? "disponível"} (instalada: {c.InstalledVersion ?? "Desconhecido"}).",
                        src,
                        NotificationCategory.Warning,
                        $"comp-upd-avail:{dictKey}",
                        isResolvableAlert: true,
                        instanceOrComponentId: c.ComponentKind.ToDisplayName(),
                        targetModule: "Automations").ConfigureAwait(false);
                }
                else if (c.State == ComponentUpdateState.Failed)
                {
                    await notificationCenter.RecordOrUpdateAsync(
                        $"Falha ao verificar/atualizar {c.ComponentKind.ToDisplayName()}",
                        c.LastResultSummary ?? "Erro na verificação de atualizações.",
                        src,
                        NotificationCategory.Error,
                        $"comp-upd-fail:{dictKey}",
                        isResolvableAlert: true,
                        instanceOrComponentId: c.ComponentKind.ToDisplayName(),
                        targetModule: "Automations").ConfigureAwait(false);
                }
            }
        }
        catch { }
    }

    private async Task NotifyFromSelfUpdateAsync()
    {
        try
        {
            if (selfUpdateCoordinator is null) return;
            var st = selfUpdateCoordinator.GetStatusSnapshot();
            string key = $"{st.OperationState}:{st.AvailableVersion}:{st.SignatureStatus}:{st.LastError}";
            if (lastSelfUpdateNotifyKey == key)
                return;
            lastSelfUpdateNotifyKey = key;

            if (st.OperationState is SelfUpdateOperationState.Completed or SelfUpdateOperationState.Idle)
                await notificationCenter.ResolveByKeyAsync("self-update-failure", st.PhaseMessage, CancellationToken.None).ConfigureAwait(false);

            if (st.SignatureStatus is SignatureStatus.InvalidSignature or SignatureStatus.UntrustedKey or SignatureStatus.MissingSignature)
            {
                await notificationCenter.RecordOrUpdateAsync(
                    "Falha de segurança na verificação do atualizador do gestor",
                    st.LastError ?? st.PhaseMessage,
                    NotificationSource.Security,
                    NotificationCategory.Critical,
                    $"self-upd-sec:{st.SignatureStatus}",
                    isResolvableAlert: true,
                    instanceOrComponentId: st.AvailableVersion ?? "Updater",
                    targetModule: "Settings").ConfigureAwait(false);
                return;
            }

            switch (st.OperationState)
            {
                case SelfUpdateOperationState.Available:
                    await notificationCenter.RecordOrUpdateAsync(
                        $"Nova versão do gestor disponível: v{st.AvailableVersion}",
                        st.PhaseMessage,
                        NotificationSource.Updater,
                        NotificationCategory.Info,
                        $"self-upd-avail:{st.AvailableVersion}",
                        instanceOrComponentId: st.AvailableVersion,
                        targetModule: "Settings").ConfigureAwait(false);
                    break;
                case SelfUpdateOperationState.Completed:
                    await notificationCenter.RecordOrUpdateAsync(
                        $"Gestor atualizado para v{st.InstalledVersion}",
                        st.PhaseMessage,
                        NotificationSource.Updater,
                        NotificationCategory.Success,
                        $"self-upd-ok:{st.InstalledVersion}",
                        instanceOrComponentId: st.InstalledVersion,
                        targetModule: "Settings").ConfigureAwait(false);
                    break;
                case SelfUpdateOperationState.RolledBack:
                case SelfUpdateOperationState.Quarantined:
                case SelfUpdateOperationState.Failed:
                case SelfUpdateOperationState.RecoveryRequired:
                    bool crit = st.OperationState == SelfUpdateOperationState.RecoveryRequired;
                    await notificationCenter.RecordOrUpdateAsync(
                        $"Atualizador do gestor — {st.OperationState}",
                        st.LastError ?? st.PhaseMessage,
                        NotificationSource.Updater,
                        crit ? NotificationCategory.Critical : NotificationCategory.Error,
                        "self-update-failure",
                        isResolvableAlert: true,
                        instanceOrComponentId: st.AvailableVersion ?? st.InstalledVersion,
                        targetModule: "Settings").ConfigureAwait(false);
                    break;
            }
        }
        catch { }
    }

    private async Task UpdateIntentFromSnapshotAsync(InstanceRuntimeSnapshot snap)
    {
        try
        {
            if (snap.State == InstanceLifecycleState.Failed)
            {
                var policy = autoRecovery?.GetPolicy(snap.InstanceId);
                var intent = policy?.IsCircuitBroken == true ? ServerOperationalIntent.RecoveryBlocked : ServerOperationalIntent.Failed;
                await intentStore.SetIntentAsync(snap.InstanceId, intent, snap.Message, snap.ProcessId, snap.RunId, authorizedForRestoreOverride: intent == ServerOperationalIntent.Failed).ConfigureAwait(false);
            }
            else if (snap.State == InstanceLifecycleState.Ready && snap.ProcessId is int pid)
            {
                await intentStore.SetIntentAsync(snap.InstanceId, ServerOperationalIntent.ShouldRun, "Servidor operacional", pid, snap.RunId, authorizedForRestoreOverride: true).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private void RecordActivity(string text)
    {
        lastActivityUtc = timeProvider.GetUtcNow();
        logger.LogWorker("INFO", "Activity", text);
        lock (activitySync)
        {
            recentActivities.Add($"[{lastActivityUtc.Value.LocalDateTime:HH:mm:ss}] {text}");
            if (recentActivities.Count > 50)
                recentActivities.RemoveAt(0);
        }
    }

    private void EmitEvent(IpcEventKind kind, string? targetId, string? payloadJson)
    {
        if (disposed != 0) return;
        EventEmitted?.Invoke(new IpcEventEnvelope(
            IpcProtocol.CurrentVersion,
            kind,
            targetId,
            payloadJson,
            timeProvider.GetUtcNow()));
    }

    private static InstanceObservationDto MapObservationDto(
        InstanceObservationSnapshot o,
        InstanceRuntimeSnapshot ls,
        DateTimeOffset sampledAtUtc) => new(
        o.InstanceId,
        ls.State.ToString(),
        ls.ProcessId,
        o.Uptime?.TotalSeconds,
        o.CpuPercent,
        o.WorkingSetMb,
        o.MemoryMb,
        o.CpuConfidence.ToString(),
        o.MemoryConfidence.ToString(),
        !string.Equals(o.RconStatusText, "Sem verificação", StringComparison.OrdinalIgnoreCase) &&
            !o.RconStatusText.Contains("falha", StringComparison.OrdinalIgnoreCase),
        o.CurrentMap,
        o.Players.Count,
        o.Players.MaxSlots,
        sampledAtUtc);

    private Installation? ResolveInstallation()
    {
        activeInstallationRoot = InstallationPathConfig.ReadSelectedRoot(profileDirectory);
        return Installation.TryCreate(activeInstallationRoot, out _);
    }

    private IReadOnlyList<InstanceLaunchProfile> ResolveProfiles() => cachedProfiles;

    private void EnsureStarted()
    {
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        if (Volatile.Read(ref started) == 0)
            throw new InvalidOperationException("WorkerRuntimeEngine ainda não foi iniciado.");
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeAsync(stopServersOnDispose).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync(bool stopManagedServers)
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        logger.LogWorker("INFO", "Shutdown", $"A encerrar WorkerRuntimeEngine (stopManagedServers={stopManagedServers})...");

        if (observationTimer is not null)
        {
            await observationTimer.DisposeAsync().ConfigureAwait(false);
            observationTimer = null;
        }

        if (automationScheduler is not null)
        {
            automationScheduler.PeriodicTickAsync -= OnSchedulerTickAsync;
            await automationScheduler.DisposeAsync().ConfigureAwait(false);
        }
        if (centralUpdateCoordinator is not null) await centralUpdateCoordinator.DisposeAsync().ConfigureAwait(false);
        if (selfUpdateCoordinator is not null) await selfUpdateCoordinator.DisposeAsync().ConfigureAwait(false);
        if (siteIntegrationSync is not null) await siteIntegrationSync.DisposeAsync().ConfigureAwait(false);
        externalAlertChannel?.Dispose();
        if (pluginAutoUpdate is not null) await pluginAutoUpdate.DisposeAsync().ConfigureAwait(false);
        if (maintenanceOrchestrator is not null) await maintenanceOrchestrator.DisposeAsync().ConfigureAwait(false);
        autoRecovery?.Dispose();
        rconService?.Dispose();
        if (observation is not null) await observation.DisposeAsync().ConfigureAwait(false);

        if (lifecycle is not null)
        {
            var choice = stopManagedServers ? ManagerCloseChoice.StopServers : ManagerCloseChoice.KeepServersRunning;
            await lifecycle.HandleManagerCloseAsync(choice, id =>
            {
                autoRecovery?.MarkIntentionalStop(id);
                _ = intentStore.SetIntentAsync(id, ServerOperationalIntent.ManuallyStopped, "Paragem no encerramento do Worker");
            }).ConfigureAwait(false);
            await lifecycle.DisposeAsync().ConfigureAwait(false);
        }

        sharedHttp?.Dispose();
        singleInstanceGuard?.Dispose();
        logger.LogWorker("INFO", "Shutdown", "WorkerRuntimeEngine encerrado de forma controlada.");
    }
}
