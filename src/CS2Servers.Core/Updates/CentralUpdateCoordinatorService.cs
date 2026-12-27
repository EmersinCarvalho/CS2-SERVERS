using CS2Servers.Core.Backups;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Updates;

public sealed class CentralUpdateCoordinatorService : IAsyncDisposable
{
    private readonly string profileDirectory;
    private readonly Func<Installation?> resolveInstallation;
    private readonly Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles;
    private readonly InstanceLifecycleManager lifecycle;
    private readonly MaintenanceOrchestratorService orchestrator;
    private readonly ComponentUpdateStore store;
    private readonly FrameworkManagerService frameworkManager;
    private readonly SteamWorkshopService workshopService;
    private readonly PluginManagerService? pluginManager;
    private readonly PluginAutoUpdateService? pluginAutoUpdate;
    private readonly Cs2AndSteamCmdUpdateService cs2Service;
    private readonly FrameworkAutoUpdateService frameworkAutoService;
    private readonly WorkshopAutoUpdateService workshopAutoService;
    private readonly TimeProvider timeProvider;
    private readonly Func<bool>? isAutomationPaused;
    private readonly Func<CS2Servers.Contracts.AutonomousOperationProfile>? getOperationProfile;

    private readonly SemaphoreSlim tickGate = new(1, 1);
    private readonly SemaphoreSlim opGate = new(1, 1);
    private readonly SemaphoreSlim syncGate = new(1, 1);
    private readonly CancellationTokenSource lifetimeCts = new();
    private ComponentUpdateStoreDocument currentDoc = ComponentUpdateStore.CreateEmpty();
    private long lastDiskSyncTicks;
    private bool initialized;
    private bool disposed;

    public event Action? StateChanged;

    public CentralUpdateCoordinatorService(
        string profileDirectory,
        Func<Installation?> resolveInstallation,
        Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles,
        InstanceLifecycleManager lifecycle,
        MaintenanceOrchestratorService orchestrator,
        FrameworkManagerService frameworkManager,
        SteamWorkshopService workshopService,
        PluginManagerService? pluginManager = null,
        PluginAutoUpdateService? pluginAutoUpdate = null,
        BackupService? backupService = null,
        RconService? rconService = null,
        MapRotationStore? rotationStore = null,
        QueryValveBuildDelegate? queryRemoteBuild = null,
        ComponentUpdateStore? store = null,
        TimeProvider? timeProvider = null,
        Func<bool>? isAutomationPaused = null,
        Func<CS2Servers.Contracts.AutonomousOperationProfile>? getOperationProfile = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        this.resolveInstallation = resolveInstallation;
        this.resolveProfiles = resolveProfiles;
        this.lifecycle = lifecycle;
        this.orchestrator = orchestrator;
        this.frameworkManager = frameworkManager;
        this.workshopService = workshopService;
        this.pluginManager = pluginManager;
        this.pluginAutoUpdate = pluginAutoUpdate;
        this.store = store ?? new ComponentUpdateStore();
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.isAutomationPaused = isAutomationPaused;
        this.getOperationProfile = getOperationProfile;

        var rotStore = rotationStore ?? new MapRotationStore(this.profileDirectory);
        cs2Service = new Cs2AndSteamCmdUpdateService(
            this.profileDirectory,
            this.resolveInstallation,
            this.resolveProfiles,
            this.lifecycle,
            this.store,
            this.frameworkManager,
            this.orchestrator,
            backupService,
            rconService,
            queryRemoteBuild,
            null,
            this.timeProvider);

        frameworkAutoService = new FrameworkAutoUpdateService(
            this.profileDirectory,
            this.resolveInstallation,
            this.resolveProfiles,
            this.lifecycle,
            this.store,
            this.frameworkManager,
            this.orchestrator,
            backupService,
            rconService,
            null,
            this.timeProvider);

        workshopAutoService = new WorkshopAutoUpdateService(
            this.profileDirectory,
            this.resolveInstallation,
            this.resolveProfiles,
            this.lifecycle,
            this.store,
            this.workshopService,
            rotStore,
            this.orchestrator,
            rconService,
            null,
            this.timeProvider);
    }

    public ComponentUpdateStoreDocument GetSnapshot() => currentDoc;

    public async Task InitializeAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        RegisterOrchestratorHandlers();
        currentDoc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);

        if (resolveInstallation() is { } inst)
        {
            await EnsureBaseRecordsExistAsync(inst, token).ConfigureAwait(false);
            await SyncFromPersistedVerificationCoreAsync(inst, notifyIfChanged: false, token).ConfigureAwait(false);
        }

        initialized = true;
        NotifyStateChanged();
    }

    public bool HasNewerPersistedVerificationFiles()
    {
        var inst = resolveInstallation();
        if (inst is null) return false;
        long currentTicks = ComputeVerificationFilesMaxTicks(inst.Root);
        return currentTicks > Interlocked.Read(ref lastDiskSyncTicks);
    }

    public async Task<DashboardUpdateSummary> SyncFromPersistedVerificationAsync(CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var inst = resolveInstallation();
        if (inst is not null)
        {
            await SyncFromPersistedVerificationCoreAsync(inst, notifyIfChanged: true, token).ConfigureAwait(false);
        }
        return GetDashboardSummary();
    }

    private async Task SyncFromPersistedVerificationCoreAsync(
        Installation installation,
        bool notifyIfChanged,
        CancellationToken token)
    {
        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
            var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
            var comps = doc.Components.ToList();
            bool changed = false;

            // Ensure baseline records exist for active base without rewriting needlessly
            var baseSettings = new Dictionary<string, BaseUpdateSettings>(doc.BaseSettings, StringComparer.OrdinalIgnoreCase);
            if (!baseSettings.ContainsKey(baseKey))
            {
                baseSettings[baseKey] = new BaseUpdateSettings(baseKey, AutomaticUpdatesEnabled: false);
                changed = true;
            }

            foreach (var kind in Enum.GetValues<ManagedComponentKind>())
            {
                if (!comps.Any(c => string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) && c.ComponentKind == kind))
                {
                    comps.Add(ComponentUpdateRecord.CreateInitial(kind, baseKey, basePhysical, null));
                    changed = true;
                }
            }

            int IndexOf(ManagedComponentKind k) =>
                comps.FindIndex(c => string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) && c.ComponentKind == k);

            void ApplyRecord(ManagedComponentKind k, ComponentUpdateRecord next)
            {
                int idx = IndexOf(k);
                if (idx >= 0 && comps[idx] != next)
                {
                    comps[idx] = next;
                    changed = true;
                }
            }

            // 1. Reconcile Frameworks from canonical persisted verification state (extensions-verification-state.json)
            var fwStatuses = await frameworkManager.InspectAsync(installation, null, token).ConfigureAwait(false);
            foreach (var fw in fwStatuses)
            {
                var compKind = fw.Kind.ToComponentKind();
                int idx = IndexOf(compKind);
                if (idx < 0) continue;
                var existing = NormalizeLegacyFailureState(comps[idx]);
                if (IsTransientState(existing.State))
                    continue;

                ComponentUpdateRecord reconciled;
                if (!fw.IsInstalled)
                {
                    var nextState = fw.CheckOutcome == ExtensionCheckOutcome.Failed
                        ? ComponentUpdateState.Failed
                        : existing.CompatibilityState == ComponentCompatibilityState.DependencyMissing
                            ? ComponentUpdateState.Incompatible
                            : ComponentUpdateState.Unknown;

                    reconciled = existing with
                    {
                        BasePhysicalPath = basePhysical,
                        InstalledVersion = null,
                        LatestAvailableVersion = fw.AvailableVersion ?? existing.LatestAvailableVersion,
                        State = nextState,
                        UpdatePending = false,
                        LastCheckUtc = fw.LastCheckedAtUtc ?? (fw.CheckOutcome == ExtensionCheckOutcome.NotChecked ? null : existing.LastCheckUtc),
                        LastResultSummary = fw.CheckOutcome == ExtensionCheckOutcome.Failed
                            ? (fw.CheckErrorMessage ?? "Falha ao verificar atualizações.")
                            : existing.LastResultSummary
                    };
                }
                else
                {
                    reconciled = fw.CheckOutcome switch
                    {
                        ExtensionCheckOutcome.UpToDate => existing with
                        {
                            BasePhysicalPath = basePhysical,
                            InstalledVersion = fw.InstalledVersion,
                            LatestAvailableVersion = fw.AvailableVersion ?? fw.InstalledVersion,
                            CompatibilityState = existing.CompatibilityState == ComponentCompatibilityState.Incompatible
                                ? ComponentCompatibilityState.Compatible
                                : existing.CompatibilityState,
                            State = ComponentUpdateState.UpToDate,
                            UpdatePending = false,
                            LastCheckUtc = fw.LastCheckedAtUtc ?? existing.LastCheckUtc,
                            FailureCount = 0,
                            BackoffUntilUtc = null,
                            LastResultSummary = $"{compKind.ToDisplayName()} atualizado ({fw.InstalledVersion ?? "desconhecida"})."
                        },
                        ExtensionCheckOutcome.UpdateAvailable => existing with
                        {
                            BasePhysicalPath = basePhysical,
                            InstalledVersion = fw.InstalledVersion,
                            LatestAvailableVersion = fw.AvailableVersion,
                            State = ComponentUpdateState.UpdateAvailable,
                            UpdatePending = true,
                            LastCheckUtc = fw.LastCheckedAtUtc ?? existing.LastCheckUtc,
                            FailureCount = 0,
                            BackoffUntilUtc = null,
                            LastResultSummary = $"Nova versão disponível: {fw.InstalledVersion ?? "?"} -> {fw.AvailableVersion}."
                        },
                        ExtensionCheckOutcome.Failed => existing with
                        {
                            BasePhysicalPath = basePhysical,
                            InstalledVersion = fw.InstalledVersion,
                            State = ComponentUpdateState.Failed,
                            UpdatePending = false,
                            LastCheckUtc = fw.LastCheckedAtUtc ?? existing.LastCheckUtc,
                            LastResultSummary = fw.CheckErrorMessage ?? existing.LastResultSummary
                        },
                        _ => existing with
                        {
                            BasePhysicalPath = basePhysical,
                            InstalledVersion = fw.InstalledVersion,
                            State = ComponentUpdateState.Unknown,
                            UpdatePending = false,
                            LastCheckUtc = null,
                            LastResultSummary = "Ainda não verificado."
                        }
                    };
                }

                ApplyRecord(compKind, reconciled);
            }

            // 2. Reconcile Plugins from canonical persisted metadata (plugins-metadata.json), ignoring ServerLoadState
            int plIdx = IndexOf(ManagedComponentKind.Plugins);
            if (plIdx >= 0 && !IsTransientState(comps[plIdx].State))
            {
                var plRec = await BuildPluginsSummaryRecordAsync(installation, comps[plIdx], fwStatuses, token).ConfigureAwait(false);
                ApplyRecord(ManagedComponentKind.Plugins, plRec);
            }

            // 3. Reconcile Base CS2 & SteamCMD local integrity facts + legacy failure normalization
            var inspect = await installation.InspectAsync(token).ConfigureAwait(false);
            int cs2Idx = IndexOf(ManagedComponentKind.Cs2Base);
            if (cs2Idx >= 0 && !IsTransientState(comps[cs2Idx].State))
            {
                var cs2Rec = NormalizeLegacyFailureState(comps[cs2Idx]);
                if (cs2Rec.State == ComponentUpdateState.UpToDate &&
                    (!(inspect.Cs2ExecutablePresent && inspect.ManifestValid) ||
                     (!string.IsNullOrWhiteSpace(inspect.BuildId) &&
                      !string.IsNullOrWhiteSpace(cs2Rec.InstalledVersion) &&
                      !string.Equals(inspect.BuildId, cs2Rec.InstalledVersion, StringComparison.OrdinalIgnoreCase))))
                {
                    cs2Rec = cs2Rec with
                    {
                        InstalledVersion = inspect.Cs2ExecutablePresent && inspect.ManifestValid ? inspect.BuildId : null,
                        State = ComponentUpdateState.Unknown,
                        UpdatePending = false,
                        LastCheckUtc = null,
                        LastResultSummary = "Base CS2 alterada; requer nova verificação."
                    };
                }
                ApplyRecord(ManagedComponentKind.Cs2Base, cs2Rec);
            }

            int steamIdx = IndexOf(ManagedComponentKind.SteamCmd);
            if (steamIdx >= 0 && !IsTransientState(comps[steamIdx].State))
            {
                var steamRec = NormalizeLegacyFailureState(comps[steamIdx]);
                string steamExe = Path.Combine(installation.SteamDirectory, "steamcmd.exe");
                bool steamHealthy = File.Exists(steamExe) && new FileInfo(steamExe).Length > 0;
                if (steamHealthy && steamRec.UpdatePending && string.IsNullOrWhiteSpace(steamRec.InstalledVersion))
                {
                    string ver = File.GetLastWriteTimeUtc(steamExe).ToString("yyyyMMdd-HHmm");
                    steamRec = steamRec with
                    {
                        InstalledVersion = ver,
                        LatestAvailableVersion = ver,
                        State = ComponentUpdateState.UpToDate,
                        UpdatePending = false,
                        LastResultSummary = "SteamCMD presente e íntegro."
                    };
                }
                else if (!steamHealthy && steamRec.State == ComponentUpdateState.UpToDate)
                {
                    steamRec = steamRec with
                    {
                        InstalledVersion = null,
                        State = ComponentUpdateState.UpdateAvailable,
                        UpdatePending = true,
                        LastResultSummary = "SteamCMD ausente ou corrompido."
                    };
                }
                ApplyRecord(ManagedComponentKind.SteamCmd, steamRec);
            }

            // 4. Reconcile Workshop legacy failures / empty pending ghost
            int wsIdx = IndexOf(ManagedComponentKind.Workshop);
            if (wsIdx >= 0 && !IsTransientState(comps[wsIdx].State))
            {
                var wsRec = NormalizeLegacyFailureState(comps[wsIdx]);
                bool hasPendingMeta = wsRec.ExtraMetadata?.TryGetValue("pendingWorkshopIds", out var pendingIdsRaw) == true &&
                                      !string.IsNullOrWhiteSpace(pendingIdsRaw);
                if (!hasPendingMeta && wsRec.UpdatePending && string.Equals(wsRec.LatestAvailableVersion, "0 itens", StringComparison.OrdinalIgnoreCase))
                {
                    wsRec = wsRec with
                    {
                        State = ComponentUpdateState.UpToDate,
                        UpdatePending = false,
                        LastResultSummary = "Sem itens Workshop para verificar."
                    };
                }
                ApplyRecord(ManagedComponentKind.Workshop, wsRec);
            }

            if (changed)
            {
                var nextDoc = doc with { BaseSettings = baseSettings, Components = comps.ToArray() };
                await store.SaveAsync(profileDirectory, nextDoc, token).ConfigureAwait(false);
                currentDoc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
            }
            else
            {
                currentDoc = doc;
            }

            Interlocked.Exchange(ref lastDiskSyncTicks, ComputeVerificationFilesMaxTicks(installation.Root));

            if (changed && notifyIfChanged)
                NotifyStateChanged();
        }
        finally
        {
            syncGate.Release();
        }
    }

    private static long ComputeVerificationFilesMaxTicks(string installationRoot)
    {
        long max = 0;
        foreach (string name in new[] { FrameworkManagerService.VerificationStateFileName, "plugins-metadata.json" })
        {
            string path = Path.Combine(installationRoot, name);
            try
            {
                if (File.Exists(path))
                {
                    long ticks = File.GetLastWriteTimeUtc(path).Ticks;
                    if (ticks > max) max = ticks;
                }
            }
            catch { }
        }
        return max;
    }

    private static bool IsTransientState(ComponentUpdateState state) =>
        state is ComponentUpdateState.Checking
            or ComponentUpdateState.Downloading
            or ComponentUpdateState.WaitingForMaintenance
            or ComponentUpdateState.Updating
            or ComponentUpdateState.Validating;

    private static ComponentUpdateRecord NormalizeLegacyFailureState(ComponentUpdateRecord record) =>
        record.State == ComponentUpdateState.Unknown && record.FailureCount > 0
            ? record with { State = ComponentUpdateState.Failed, UpdatePending = false }
            : record;

    private void RegisterOrchestratorHandlers()
    {
        orchestrator.RegisterHandler(MaintenanceOperationKind.SteamCmdUpdate, async (op, ctx, ct) =>
        {
            var inst = resolveInstallation();
            if (inst is null) return new MaintenanceHandlerResult(false, "Instalação CS2 não configurada.");
            var res = await cs2Service.ExecuteSteamCmdUpdateCoreAsync(inst, ctx, null, ct).ConfigureAwait(false);
            await ReloadSnapshotAsync(CancellationToken.None).ConfigureAwait(false);
            return res;
        });

        orchestrator.RegisterHandler(MaintenanceOperationKind.Cs2BaseUpdate, async (op, ctx, ct) =>
        {
            var inst = resolveInstallation();
            if (inst is null) return new MaintenanceHandlerResult(false, "Instalação CS2 não configurada.");
            var res = await cs2Service.ExecuteCs2BaseUpdateCoreAsync(inst, ctx, null, ct).ConfigureAwait(false);
            await ReloadSnapshotAsync(CancellationToken.None).ConfigureAwait(false);
            return res;
        });

        orchestrator.RegisterPostRestartValidator(MaintenanceOperationKind.Cs2BaseUpdate, async (op, ctx, prior, ct) =>
        {
            var inst = resolveInstallation();
            if (inst is null) return prior;
            var val = await cs2Service.ValidatePostCs2BaseUpdateAsync(inst, ct).ConfigureAwait(false);
            await ReloadSnapshotAsync(CancellationToken.None).ConfigureAwait(false);
            return val.Compatible
                ? prior with { Summary = $"{prior.Summary} {val.Summary}" }
                : new MaintenanceHandlerResult(false, val.Summary, BackupReference: prior.BackupReference, RequiresRecovery: val.RequiresRecovery);
        });

        orchestrator.RegisterHandler(MaintenanceOperationKind.FrameworkUpdate, async (op, ctx, ct) =>
        {
            var inst = resolveInstallation();
            if (inst is null) return new MaintenanceHandlerResult(false, "Instalação CS2 não configurada.");
            var fwKind = ParseFrameworkKind(op.PayloadJson);
            if (!fwKind.HasValue)
                return new MaintenanceHandlerResult(false, $"Framework inválido para atualização: '{op.PayloadJson}'.");

            var res = await frameworkAutoService.ExecuteFrameworkUpdateCoreAsync(inst, fwKind.Value, ctx, deferRestartToBatch: true, null, ct).ConfigureAwait(false);
            await ReloadSnapshotAsync(CancellationToken.None).ConfigureAwait(false);
            return res;
        });

        orchestrator.RegisterPostRestartValidator(MaintenanceOperationKind.FrameworkUpdate, async (op, ctx, prior, ct) =>
        {
            var inst = resolveInstallation();
            if (inst is null) return prior;
            var fwKind = ParseFrameworkKind(op.PayloadJson);
            if (!fwKind.HasValue) return prior;
            var res = await frameworkAutoService.ValidatePostBatchRestartAsync(inst, fwKind.Value, ctx.PreviouslyActiveInstanceIds, prior.BackupReference, ct).ConfigureAwait(false);
            await ReloadSnapshotAsync(CancellationToken.None).ConfigureAwait(false);
            return res;
        });

        orchestrator.RegisterHandler(MaintenanceOperationKind.WorkshopUpdate, async (op, ctx, ct) =>
        {
            var inst = resolveInstallation();
            if (inst is null) return new MaintenanceHandlerResult(false, "Instalação CS2 não configurada.");
            var res = await workshopAutoService.ExecuteWorkshopUpdatesCoreAsync(inst, ctx, null, allowCoordinatedConflictStop: true, null, ct).ConfigureAwait(false);
            await ReloadSnapshotAsync(CancellationToken.None).ConfigureAwait(false);
            return res;
        });

        if (pluginAutoUpdate is not null)
        {
            orchestrator.RegisterHandler(MaintenanceOperationKind.PluginUpdate, async (op, ctx, ct) =>
            {
                var inst = resolveInstallation();
                if (inst is null) return new MaintenanceHandlerResult(false, "Instalação CS2 não configurada.");
                var snap = pluginAutoUpdate.GetSnapshot();
                var itemIds = snap.Queue
                    .Where(q => q.State is PluginUpdateQueueState.Available or PluginUpdateQueueState.AwaitingMaintenance or PluginUpdateQueueState.Failed)
                    .Select(q => q.Id)
                    .ToArray();
                if (itemIds.Length == 0)
                    return new MaintenanceHandlerResult(true, "Nenhuma atualização de plugins pendente.");

                var entries = await pluginAutoUpdate.ApplyBatchAsync(itemIds, op.Origin == MaintenanceOperationOrigin.Manual, ct).ConfigureAwait(false);
                await SyncPluginsSummaryRecordAsync(inst, CancellationToken.None).ConfigureAwait(false);
                bool anyFail = entries.Any(e => e.RollbackTriggered || !string.IsNullOrEmpty(e.FailureReason));
                string msg = $"{entries.Count} plugin(s) processado(s) no lote.";
                return new MaintenanceHandlerResult(!anyFail, msg);
            });
        }
    }

    public async Task OnSchedulerTickAsync(CancellationToken token = default)
    {
        if (disposed || !initialized) return;
        if (isAutomationPaused?.Invoke() == true) return;
        var activeProfile = getOperationProfile?.Invoke() ?? CS2Servers.Contracts.AutonomousOperationProfile.Custom;
        if (activeProfile == CS2Servers.Contracts.AutonomousOperationProfile.Manual) return;

        var installation = resolveInstallation();
        if (installation is null) return;

        var (safeBase, safety) = BasePathSafetyValidator.ValidateForAutomaticWrite(installation.Root);
        if (!safeBase)
        {
            var (bKey, _) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
            var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
            var bsMap = new Dictionary<string, BaseUpdateSettings>(doc.BaseSettings, StringComparer.OrdinalIgnoreCase);
            var curBs = bsMap.TryGetValue(bKey, out var existingBs) ? existingBs : new BaseUpdateSettings(bKey);
            if (!curBs.HasPriorityAlert || curBs.PriorityAlertMessage != safety.Message)
            {
                bsMap[bKey] = curBs with { HasPriorityAlert = true, PriorityAlertMessage = safety.Message, PriorityAlertUtc = timeProvider.GetUtcNow() };
                await store.SaveAsync(profileDirectory, doc with { BaseSettings = bsMap }, token).ConfigureAwait(false);
                await ReloadSnapshotAsync(token).ConfigureAwait(false);
            }
            return;
        }

        if (!await tickGate.WaitAsync(0, token).ConfigureAwait(false))
            return;

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetimeCts.Token);
            var ct = linked.Token;
            var now = timeProvider.GetUtcNow();
            await EnsureBaseRecordsExistAsync(installation, ct).ConfigureAwait(false);
            var (baseKey, _) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
            var baseRecords = currentDoc.Components
                .Where(c => string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            var dueKinds = baseRecords
                .Where(r => (r.NextCheckUtc is null || now >= r.NextCheckUtc.Value) &&
                            (r.BackoffUntilUtc is null || now >= r.BackoffUntilUtc.Value))
                .Select(r => r.ComponentKind)
                .ToArray();

            bool checkAnyFramework = dueKinds.Any(k => k is ManagedComponentKind.MetamodSource or ManagedComponentKind.CounterStrikeSharp or ManagedComponentKind.Cs2Fixes);
            foreach (var kind in dueKinds)
            {
                if (kind is ManagedComponentKind.MetamodSource or ManagedComponentKind.CounterStrikeSharp or ManagedComponentKind.Cs2Fixes)
                    continue;
                await CheckComponentCoreAsync(installation, kind, isScheduled: true, ct).ConfigureAwait(false);
            }
            if (checkAnyFramework)
            {
                await frameworkAutoService.CheckAllFrameworksAsync(installation, ct).ConfigureAwait(false);
                await ReloadSnapshotAsync(ct).ConfigureAwait(false);
            }

            // Enqueue eligible Automatic component updates for Semiautomático (confirm-pending) or Automático (auto-apply).
            bool allowEnqueue = activeProfile == CS2Servers.Contracts.AutonomousOperationProfile.Assisted ||
                (currentDoc.BaseSettings.TryGetValue(baseKey, out var bs) && bs.AutomaticUpdatesEnabled);
            if (allowEnqueue)
            {
                var updated = currentDoc.Components
                    .Where(c => string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                foreach (var rec in updated)
                {
                    if (!rec.UpdatePending ||
                        rec.State is ComponentUpdateState.Incompatible or ComponentUpdateState.Restored or ComponentUpdateState.Failed)
                    {
                        continue;
                    }

                    if (activeProfile != CS2Servers.Contracts.AutonomousOperationProfile.Assisted &&
                        (rec.Policy != ComponentUpdatePolicy.Automatic || !rec.AutomaticEnabled))
                    {
                        continue;
                    }

                    await EnqueueSingleComponentRequestAsync(installation, rec.ComponentKind, MaintenanceOperationOrigin.Automatic, forceAuth: false, ct).ConfigureAwait(false);
                }

                await orchestrator.ProcessPendingAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || lifetimeCts.IsCancellationRequested) { }
        finally
        {
            tickGate.Release();
        }
    }

    public async Task<ComponentUpdateStoreDocument> CheckAllNowAsync(CancellationToken token = default)
    {
        var installation = resolveInstallation()
            ?? throw new InvalidOperationException("Caminho da base CS2 não configurado.");

        await opGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureBaseRecordsExistAsync(installation, token).ConfigureAwait(false);
            await cs2Service.CheckSteamCmdAsync(installation, token).ConfigureAwait(false);
            await cs2Service.CheckCs2BaseAsync(installation, token).ConfigureAwait(false);
            await frameworkAutoService.CheckAllFrameworksAsync(installation, token).ConfigureAwait(false);
            await CheckPluginsComponentAsync(installation, isScheduled: false, token).ConfigureAwait(false);
            await workshopAutoService.CheckWorkshopAsync(installation, token).ConfigureAwait(false);
            await ReloadSnapshotAsync(token).ConfigureAwait(false);
            return currentDoc;
        }
        finally
        {
            opGate.Release();
        }
    }

    public async Task<ComponentUpdateRecord> CheckComponentNowAsync(ManagedComponentKind kind, CancellationToken token = default)
    {
        var installation = resolveInstallation()
            ?? throw new InvalidOperationException("Caminho da base CS2 não configurado.");

        await opGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureBaseRecordsExistAsync(installation, token).ConfigureAwait(false);
            var res = await CheckComponentCoreAsync(installation, kind, isScheduled: false, token).ConfigureAwait(false);
            await ReloadSnapshotAsync(token).ConfigureAwait(false);
            return res;
        }
        finally
        {
            opGate.Release();
        }
    }

    public async Task EnqueueUpdateNowAsync(ManagedComponentKind kind, CancellationToken token = default)
    {
        var installation = resolveInstallation()
            ?? throw new InvalidOperationException("Caminho da base CS2 não configurado.");

        await EnsureBaseRecordsExistAsync(installation, token).ConfigureAwait(false);
        await EnqueueSingleComponentRequestAsync(installation, kind, MaintenanceOperationOrigin.Manual, forceAuth: true, token).ConfigureAwait(false);
        await orchestrator.ProcessPendingAsync(token).ConfigureAwait(false);
        await ReloadSnapshotAsync(token).ConfigureAwait(false);
    }

    public async Task<int> EnqueueGroupedPendingUpdatesAsync(CancellationToken token = default)
    {
        var installation = resolveInstallation()
            ?? throw new InvalidOperationException("Caminho da base CS2 não configurado.");

        await EnsureBaseRecordsExistAsync(installation, token).ConfigureAwait(false);
        var (baseKey, _) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        var pending = currentDoc.Components
            .Where(c => string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) &&
                        c.UpdatePending &&
                        c.Policy != ComponentUpdatePolicy.Pinned &&
                        c.State != ComponentUpdateState.Incompatible)
            .ToArray();

        int enqueued = 0;
        foreach (var rec in pending)
        {
            await EnqueueSingleComponentRequestAsync(installation, rec.ComponentKind, MaintenanceOperationOrigin.Manual, forceAuth: true, token).ConfigureAwait(false);
            enqueued++;
        }

        if (enqueued > 0)
            await orchestrator.ProcessPendingAsync(token).ConfigureAwait(false);

        await ReloadSnapshotAsync(token).ConfigureAwait(false);
        return enqueued;
    }

    public async Task<ComponentUpdateRecord> UpdateComponentPolicyAsync(
        ManagedComponentKind kind,
        ComponentUpdatePolicy policy,
        bool automaticEnabled,
        int intervalMinutes,
        string? pinnedVersion,
        CancellationToken token = default)
    {
        if (!kind.SupportsOptionalPolicy(policy))
            throw new ArgumentException($"A fixação de versão (Pinned) não é suportada pela fonte oficial para '{kind.ToDisplayName()}'.");

        var installation = resolveInstallation()
            ?? throw new InvalidOperationException("Caminho da base CS2 não configurado.");

        await EnsureBaseRecordsExistAsync(installation, token).ConfigureAwait(false);
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var existing = doc.Components.FirstOrDefault(c =>
            string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) &&
            c.ComponentKind == kind)
            ?? ComponentUpdateRecord.CreateInitial(kind, baseKey, basePhysical, timeProvider.GetUtcNow());

        int normInterval = ComponentUpdateStore.NormalizeInterval(kind, intervalMinutes);
        bool effectiveAuto = policy == ComponentUpdatePolicy.Automatic && automaticEnabled;
        var updated = existing with
        {
            Policy = policy,
            AutomaticEnabled = effectiveAuto,
            PinnedVersion = policy == ComponentUpdatePolicy.Pinned ? pinnedVersion?.Trim() : null,
            CheckIntervalMinutes = normInterval,
            RequiresUserAuthorization = !effectiveAuto,
            NextCheckUtc = existing.LastCheckUtc is { } lc ? lc.AddMinutes(normInterval) : existing.NextCheckUtc
        };

        var comps = doc.Components
            .Where(c => !string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) || c.ComponentKind != kind)
            .Append(updated)
            .ToArray();

        var newDoc = doc with { Components = comps };
        await store.SaveAsync(profileDirectory, newDoc, token).ConfigureAwait(false);
        currentDoc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        NotifyStateChanged();
        return updated;
    }

    public async Task SetBaseAutomaticUpdatesAsync(string baseDirectory, bool enabled, CancellationToken token = default)
    {
        if (!BasePathNormalizer.TryNormalize(baseDirectory, out var norm, out _) || norm is null)
            throw new InvalidDataException("Caminho da base CS2 inválido.");

        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var existing = doc.BaseSettings.TryGetValue(norm.CanonicalKey, out var bs)
            ? bs
            : new BaseUpdateSettings(norm.CanonicalKey);

        var updatedMap = new Dictionary<string, BaseUpdateSettings>(doc.BaseSettings, StringComparer.OrdinalIgnoreCase)
        {
            [norm.CanonicalKey] = existing with { AutomaticUpdatesEnabled = enabled }
        };

        await store.SaveAsync(profileDirectory, doc with { BaseSettings = updatedMap }, token).ConfigureAwait(false);
        await ReloadSnapshotAsync(token).ConfigureAwait(false);
    }

    public async Task ClearBasePriorityAlertAsync(string baseDirectory, CancellationToken token = default)
    {
        if (!BasePathNormalizer.TryNormalize(baseDirectory, out var norm, out _) || norm is null)
            return;

        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        if (!doc.BaseSettings.TryGetValue(norm.CanonicalKey, out var bs))
            return;

        var updatedMap = new Dictionary<string, BaseUpdateSettings>(doc.BaseSettings, StringComparer.OrdinalIgnoreCase)
        {
            [norm.CanonicalKey] = bs with { HasPriorityAlert = false, PriorityAlertMessage = null, PriorityAlertUtc = null }
        };
        await store.SaveAsync(profileDirectory, doc with { BaseSettings = updatedMap }, token).ConfigureAwait(false);
        await ReloadSnapshotAsync(token).ConfigureAwait(false);
    }

    public DashboardUpdateSummary GetDashboardSummary()
    {
        var installation = resolveInstallation();
        string? activeKey = null;
        if (installation is not null)
            activeKey = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation).BaseKey;

        var comps = activeKey is not null
            ? currentDoc.Components.Where(c => string.Equals(c.BaseCanonicalKey, activeKey, StringComparison.OrdinalIgnoreCase)).ToArray()
            : currentDoc.Components.ToArray();

        ComponentUpdateRecord? Get(ManagedComponentKind k) => comps.FirstOrDefault(c => c.ComponentKind == k);

        var cs2Rec = NormalizeIfLegacyFailure(Get(ManagedComponentKind.Cs2Base));
        var mmRec = NormalizeIfLegacyFailure(Get(ManagedComponentKind.MetamodSource));
        var cssRec = NormalizeIfLegacyFailure(Get(ManagedComponentKind.CounterStrikeSharp));
        var fxRec = NormalizeIfLegacyFailure(Get(ManagedComponentKind.Cs2Fixes));
        var pluginsRec = NormalizeIfLegacyFailure(Get(ManagedComponentKind.Plugins));
        var wsRec = NormalizeIfLegacyFailure(Get(ManagedComponentKind.Workshop));

        static ComponentUpdateRecord? NormalizeIfLegacyFailure(ComponentUpdateRecord? r) =>
            r is null ? null : NormalizeLegacyFailureState(r);

        static string FormatSingle(ComponentUpdateRecord? r)
        {
            if (r is null || (r.LastCheckUtc is null && r.State == ComponentUpdateState.Unknown))
                return "Não verificado";
            return r.State switch
            {
                ComponentUpdateState.UpToDate => string.IsNullOrWhiteSpace(r.InstalledVersion) ? "Atualizado" : $"Atualizado ({r.InstalledVersion})",
                ComponentUpdateState.UpdateAvailable => string.IsNullOrWhiteSpace(r.LatestAvailableVersion) ? "Atualização disponível" : $"Disponível: {r.LatestAvailableVersion}",
                ComponentUpdateState.Incompatible => "Incompatível",
                ComponentUpdateState.Failed => "Falha na verificação",
                ComponentUpdateState.Unknown => "Não verificado",
                _ => r.State.ToDisplayLabel()
            };
        }

        // Summarize frameworks using installed frameworks so optional uninstalled CS2Fixes never poisons Frameworks to '?'.
        var fwRecords = new[] { mmRec, cssRec, fxRec }.Where(r => r is not null).Cast<ComponentUpdateRecord>().ToArray();
        var installedFwRecords = fwRecords.Where(r => !string.IsNullOrWhiteSpace(r.InstalledVersion)).ToArray();
        var verifiedFwState = GetVerifiedFrameworksState(fwRecords);
        string fwText = verifiedFwState switch
        {
            ComponentUpdateState.Failed => "Falha na verificação",
            ComponentUpdateState.Incompatible => "Incompatibilidade detetada",
            ComponentUpdateState.UpdateAvailable => $"{installedFwRecords.Count(r => r.State == ComponentUpdateState.UpdateAvailable)} atualização(ões) disponível(eis)",
            ComponentUpdateState.UpToDate => installedFwRecords.Length > 0 ? $"{installedFwRecords.Length} atualizado(s)" : "Nenhum instalado",
            ComponentUpdateState.Unknown => installedFwRecords.Any(r => r.LastCheckUtc.HasValue) ? "Verificação parcial" : "Não verificado",
            _ => verifiedFwState.ToDisplayLabel()
        };

        var normalizedComps = comps.Select(NormalizeLegacyFailureState).ToArray();
        int pendingCount = normalizedComps.Count(c => c.UpdatePending && c.State == ComponentUpdateState.UpdateAvailable);
        var maintSnap = orchestrator.GetSnapshot();
        var activeMaint = maintSnap.Queue.FirstOrDefault(q => q.State.IsInProgress());
        bool isMaintActive = activeMaint is not null;
        string? activeMaintText = activeMaint is not null
            ? $"Manutenção em curso: {activeMaint.Title} ({activeMaint.State.ToDisplayLabel()})"
            : null;

        BaseUpdateSettings? bs = null;
        if (activeKey is not null)
            currentDoc.BaseSettings.TryGetValue(activeKey, out bs);
        bool hasAlert = bs?.HasPriorityAlert == true || maintSnap.BlockedBasesRequiringRecovery.Count > 0;
        string? alertText = bs?.PriorityAlertMessage ?? maintSnap.BlockedBasesRequiringRecovery.Values.FirstOrDefault();

        var lastCheck = normalizedComps.Where(c => c.LastCheckUtc.HasValue).Max(c => c.LastCheckUtc);
        string lastCheckStr = lastCheck.HasValue
            ? $"Última verificação: {lastCheck.Value.LocalDateTime:HH:mm:ss}"
            : "Ainda não verificado";

        return new DashboardUpdateSummary(
            FormatSingle(cs2Rec),
            cs2Rec?.State ?? ComponentUpdateState.Unknown,
            fwText,
            verifiedFwState,
            FormatSingle(pluginsRec),
            pluginsRec?.State ?? ComponentUpdateState.Unknown,
            FormatSingle(wsRec),
            wsRec?.State ?? ComponentUpdateState.Unknown,
            pendingCount,
            isMaintActive,
            activeMaintText,
            hasAlert,
            alertText,
            lastCheck,
            lastCheckStr,
            CountPendingItems(normalizedComps),
            verifiedFwState,
            wsRec?.CompatibilityState == ComponentCompatibilityState.Warning);
    }

    private static int? CountPendingItems(IEnumerable<ComponentUpdateRecord> components)
    {
        int count = 0;
        foreach (var component in components.Where(c => c.UpdatePending && c.State == ComponentUpdateState.UpdateAvailable))
        {
            if (component.ComponentKind == ManagedComponentKind.Workshop &&
                component.ExtraMetadata?.TryGetValue("pendingWorkshopIds", out var ids) == true)
            {
                count += ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.Ordinal).Count();
            }
            else if (component.ComponentKind is ManagedComponentKind.Plugins or ManagedComponentKind.Workshop)
            {
                // Older records keep the aggregate count in the available-version label.
                var version = component.LatestAvailableVersion;
                int separator = version?.IndexOf(' ') ?? -1;
                if (separator <= 1 || version![0] != '+' ||
                    !int.TryParse(version.AsSpan(1, separator - 1), out var itemCount) || itemCount <= 0)
                    return null;
                count += itemCount;
            }
            else
            {
                count++;
            }
        }
        return count;
    }

    private static ComponentUpdateState GetVerifiedFrameworksState(IReadOnlyList<ComponentUpdateRecord> records)
    {
        if (records.Count == 0)
            return ComponentUpdateState.Unknown;

        var installed = records.Where(r => !string.IsNullOrWhiteSpace(r.InstalledVersion)).ToArray();

        foreach (var state in new[] { ComponentUpdateState.Failed, ComponentUpdateState.Incompatible,
                     ComponentUpdateState.UpdateAvailable, ComponentUpdateState.Updating,
                     ComponentUpdateState.Downloading, ComponentUpdateState.Validating,
                     ComponentUpdateState.WaitingForMaintenance, ComponentUpdateState.Checking, ComponentUpdateState.Restored })
        {
            if (installed.Any(r => r.State == state))
                return state;
        }

        // Surface real verification failures or missing dependencies even on optional uninstalled frameworks.
        if (records.Any(r => r.State == ComponentUpdateState.Failed))
            return ComponentUpdateState.Failed;
        if (records.Any(r => r.State == ComponentUpdateState.Incompatible))
            return ComponentUpdateState.Incompatible;

        if (installed.Length == 0)
            return records.Any(r => r.LastCheckUtc.HasValue) ? ComponentUpdateState.UpToDate : ComponentUpdateState.Unknown;

        return installed.All(r => r.LastCheckUtc.HasValue && r.State == ComponentUpdateState.UpToDate)
            ? ComponentUpdateState.UpToDate
            : ComponentUpdateState.Unknown;
    }

    public HttpCacheStats GetAggregatedHttpStats()
    {
        var fwStats = frameworkManager.GetHttpStats();
        var wsStats = workshopService.GetHttpStats();
        return new HttpCacheStats(
            fwStats.RequestsSent + wsStats.RequestsSent,
            fwStats.CacheHits304 + wsStats.CacheHits304,
            fwStats.RateLimitHits + wsStats.RateLimitHits);
    }

    private async Task<ComponentUpdateRecord> CheckComponentCoreAsync(
        Installation installation,
        ManagedComponentKind kind,
        bool isScheduled,
        CancellationToken token) => kind switch
    {
        ManagedComponentKind.Cs2Base => await cs2Service.CheckCs2BaseAsync(installation, token).ConfigureAwait(false),
        ManagedComponentKind.SteamCmd => await cs2Service.CheckSteamCmdAsync(installation, token).ConfigureAwait(false),
        ManagedComponentKind.MetamodSource => await frameworkAutoService.CheckFrameworkAsync(installation, FrameworkKind.MetamodSource, null, token).ConfigureAwait(false),
        ManagedComponentKind.CounterStrikeSharp => await frameworkAutoService.CheckFrameworkAsync(installation, FrameworkKind.CounterStrikeSharp, null, token).ConfigureAwait(false),
        ManagedComponentKind.Cs2Fixes => await frameworkAutoService.CheckFrameworkAsync(installation, FrameworkKind.Cs2Fixes, null, token).ConfigureAwait(false),
        ManagedComponentKind.Plugins => await CheckPluginsComponentAsync(installation, isScheduled, token).ConfigureAwait(false),
        ManagedComponentKind.Workshop => await workshopAutoService.CheckWorkshopAsync(installation, token).ConfigureAwait(false),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private async Task<ComponentUpdateRecord> CheckPluginsComponentAsync(
        Installation installation,
        bool isScheduled,
        CancellationToken token)
    {
        if (pluginAutoUpdate is not null)
        {
            await pluginAutoUpdate.CheckAllPluginsAsync(isScheduled, token).ConfigureAwait(false);
        }
        return await SyncPluginsSummaryRecordAsync(installation, token).ConfigureAwait(false);
    }

    private async Task<ComponentUpdateRecord> SyncPluginsSummaryRecordAsync(Installation installation, CancellationToken token)
    {
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var existing = doc.Components.FirstOrDefault(c =>
            string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) &&
            c.ComponentKind == ManagedComponentKind.Plugins)
            ?? ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Plugins, baseKey, basePhysical, timeProvider.GetUtcNow());

        var fw = await frameworkManager.InspectAsync(installation, null, token).ConfigureAwait(false);
        var updated = await BuildPluginsSummaryRecordAsync(installation, existing, fw, token).ConfigureAwait(false);

        var comps = doc.Components
            .Where(c => !string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) || c.ComponentKind != ManagedComponentKind.Plugins)
            .Append(updated)
            .ToArray();
        await store.SaveAsync(profileDirectory, doc with { Components = comps }, token).ConfigureAwait(false);
        return updated;
    }

    private async Task<ComponentUpdateRecord> BuildPluginsSummaryRecordAsync(
        Installation installation,
        ComponentUpdateRecord existing,
        IReadOnlyList<FrameworkStatus> frameworks,
        CancellationToken token)
    {
        var now = timeProvider.GetUtcNow();
        var (_, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);

        IReadOnlyList<InstalledPluginInfo> plugins = [];
        if (pluginManager is not null)
        {
            var scanned = await pluginManager.ScanPluginsAsync(installation, frameworks, null, null, token).ConfigureAwait(false);
            plugins = pluginAutoUpdate is not null ? pluginAutoUpdate.AnnotatePlugins(scanned) : scanned;
        }
        else if (pluginAutoUpdate is not null)
        {
            plugins = await pluginAutoUpdate.GetAnnotatedPluginsAsync(token).ConfigureAwait(false);
        }

        var interval = TimeSpan.FromMinutes(ComponentUpdateStore.NormalizeInterval(ManagedComponentKind.Plugins, existing.CheckIntervalMinutes));

        if (plugins.Count == 0)
        {
            var emptyCheckedAt = existing.LastCheckUtc ?? now;
            return existing with
            {
                BasePhysicalPath = basePhysical,
                InstalledVersion = "0 instalado(s)",
                LatestAvailableVersion = "0 instalado(s)",
                CompatibilityState = ComponentCompatibilityState.Compatible,
                CompatibilityDetail = "Nenhum plugin instalado.",
                State = ComponentUpdateState.UpToDate,
                UpdatePending = false,
                LastCheckUtc = emptyCheckedAt,
                NextCheckUtc = emptyCheckedAt + interval,
                LastResultSummary = "Nenhum plugin instalado.",
                FailureCount = 0,
                BackoffUntilUtc = null
            };
        }

        // Ignore ServerLoadState completely: offline server or lack of RCON never alters component update status.
        int missingDeps = plugins.Count(p => p.HasMissingDependency);
        int failedChecks = plugins.Count(p => p.CheckOutcome == ExtensionCheckOutcome.Failed || p.IsQuarantined || p.IsIncompatible);
        int pendingUpdates = plugins.Count(p => p.HasUpdateAvailable);
        int unverifiedGitHub = plugins.Count(p => !string.IsNullOrWhiteSpace(p.GitHubRepository) && p.CheckOutcome == ExtensionCheckOutcome.NotChecked);
        int globalCount = plugins.Count(p => p.Scope == PluginScopeKind.Global);
        int perInstCount = plugins.Count(p => p.Scope == PluginScopeKind.PerInstance);
        int legacyCount = plugins.Count(p => p.Scope == PluginScopeKind.LegacyShared);
        string scopeBreakdown = (perInstCount > 0 || legacyCount > 0)
            ? $" ({globalCount} global, {perInstCount} por instância, {legacyCount} legado)"
            : "";
        DateTimeOffset? latestPluginCheck = plugins.Where(p => p.LastCheckedUtc.HasValue).Max(p => p.LastCheckedUtc);

        ComponentUpdateState state;
        ComponentCompatibilityState compat;
        string compatDetail;
        string summary;
        bool updatePending;

        if (missingDeps > 0)
        {
            state = ComponentUpdateState.Incompatible;
            compat = ComponentCompatibilityState.DependencyMissing;
            compatDetail = $"{missingDeps} plugin(s) com dependência em falta.";
            summary = compatDetail;
            updatePending = pendingUpdates > 0;
        }
        else if (failedChecks > 0)
        {
            state = ComponentUpdateState.Failed;
            compat = ComponentCompatibilityState.Warning;
            var failedNames = plugins
                .Where(p => p.CheckOutcome == ExtensionCheckOutcome.Failed || p.IsQuarantined || p.IsIncompatible)
                .Select(p => $"{p.Name} ({p.ScopeDisplayLabel})")
                .Take(3);
            compatDetail = $"{failedChecks} plugin(s) com falha: {string.Join(", ", failedNames)}.";
            summary = compatDetail;
            updatePending = pendingUpdates > 0;
        }
        else if (pendingUpdates > 0)
        {
            state = ComponentUpdateState.UpdateAvailable;
            compat = ComponentCompatibilityState.Compatible;
            compatDetail = "Dependências de plugins satisfeitas.";
            summary = $"{plugins.Count} plugin(s){scopeBreakdown}; {pendingUpdates} atualização(ões) disponível(eis).";
            updatePending = true;
        }
        else if (unverifiedGitHub > 0)
        {
            state = ComponentUpdateState.Unknown;
            compat = ComponentCompatibilityState.Unknown;
            compatDetail = $"{unverifiedGitHub} plugin(s) ainda não verificado(s).";
            summary = compatDetail;
            updatePending = false;
        }
        else
        {
            state = ComponentUpdateState.UpToDate;
            compat = ComponentCompatibilityState.Compatible;
            compatDetail = "Dependências de plugins satisfeitas.";
            summary = $"{plugins.Count} plugin(s){scopeBreakdown} verificado(s) e atualizado(s).";
            updatePending = false;
        }

        DateTimeOffset? lastCheck = state == ComponentUpdateState.Unknown && latestPluginCheck is null
            ? null
            : latestPluginCheck ?? existing.LastCheckUtc ?? now;

        return existing with
        {
            BasePhysicalPath = basePhysical,
            InstalledVersion = $"{plugins.Count} instalado(s)",
            LatestAvailableVersion = pendingUpdates > 0 ? $"+{pendingUpdates} pendente(s)" : $"{plugins.Count} instalado(s)",
            CompatibilityState = compat,
            CompatibilityDetail = compatDetail,
            State = state,
            UpdatePending = updatePending,
            LastCheckUtc = lastCheck,
            NextCheckUtc = lastCheck.HasValue ? lastCheck.Value + interval : existing.NextCheckUtc,
            FailureCount = state == ComponentUpdateState.Failed ? Math.Max(1, existing.FailureCount) : 0,
            BackoffUntilUtc = state == ComponentUpdateState.Failed ? existing.BackoffUntilUtc : null,
            LastResultSummary = summary
        };
    }

    private async Task EnqueueSingleComponentRequestAsync(
        Installation installation,
        ManagedComponentKind kind,
        MaintenanceOperationOrigin origin,
        bool forceAuth,
        CancellationToken token)
    {
        var (baseKey, _) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        string[] affected = resolveProfiles().Select(p => p.Instance.Id).ToArray();
        string? payload = kind.TryToFrameworkKind()?.ToString();

        await orchestrator.EnqueueAsync(
            new MaintenanceOperationRequest(
                kind.ToMaintenanceOperationKind(),
                origin,
                $"Atualizar {kind.ToDisplayName()}",
                installation.BaseDirectory,
                affected,
                DeduplicationKey: $"upd:{baseKey}:{kind}",
                PayloadJson: payload,
                ForceAuthorization: forceAuth),
            token).ConfigureAwait(false);
    }

    private async Task EnsureBaseRecordsExistAsync(Installation installation, CancellationToken token)
    {
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        bool changed = false;

        var baseSettings = new Dictionary<string, BaseUpdateSettings>(doc.BaseSettings, StringComparer.OrdinalIgnoreCase);
        if (!baseSettings.ContainsKey(baseKey))
        {
            baseSettings[baseKey] = new BaseUpdateSettings(baseKey, AutomaticUpdatesEnabled: false);
            changed = true;
        }

        var list = doc.Components.ToList();
        foreach (var kind in Enum.GetValues<ManagedComponentKind>())
        {
            if (!list.Any(c => string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) && c.ComponentKind == kind))
            {
                list.Add(ComponentUpdateRecord.CreateInitial(kind, baseKey, basePhysical, null));
                changed = true;
            }
        }

        if (changed)
        {
            var nextDoc = doc with { BaseSettings = baseSettings, Components = list.ToArray() };
            await store.SaveAsync(profileDirectory, nextDoc, token).ConfigureAwait(false);
            currentDoc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        }
        else
        {
            currentDoc = doc;
        }
    }

    private async Task ReloadSnapshotAsync(CancellationToken token)
    {
        currentDoc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        NotifyStateChanged();
    }

    private void NotifyStateChanged()
    {
        using (MaintenanceAmbientScope.Suppress())
            StateChanged?.Invoke();
    }

    private static FrameworkKind? ParseFrameworkKind(string? payload) =>
        Enum.TryParse<FrameworkKind>(payload, ignoreCase: true, out var fk) ? fk : null;

    public ValueTask DisposeAsync()
    {
        if (disposed) return ValueTask.CompletedTask;
        disposed = true;
        lifetimeCts.Cancel();
        lifetimeCts.Dispose();
        tickGate.Dispose();
        opGate.Dispose();
        syncGate.Dispose();
        return ValueTask.CompletedTask;
    }
}
