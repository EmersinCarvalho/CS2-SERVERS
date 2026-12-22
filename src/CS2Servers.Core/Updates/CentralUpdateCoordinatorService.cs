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
    private readonly CancellationTokenSource lifetimeCts = new();
    private ComponentUpdateStoreDocument currentDoc = ComponentUpdateStore.CreateEmpty();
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
        }

        initialized = true;
        NotifyStateChanged();
    }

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

        var cs2Rec = Get(ManagedComponentKind.Cs2Base);
        var mmRec = Get(ManagedComponentKind.MetamodSource);
        var cssRec = Get(ManagedComponentKind.CounterStrikeSharp);
        var fxRec = Get(ManagedComponentKind.Cs2Fixes);
        var pluginsRec = Get(ManagedComponentKind.Plugins);
        var wsRec = Get(ManagedComponentKind.Workshop);

        static string FormatSingle(ComponentUpdateRecord? r)
        {
            if (r is null || (r.LastCheckUtc is null && r.State == ComponentUpdateState.Unknown))
                return "Não verificado";
            return r.State switch
            {
                ComponentUpdateState.UpToDate => string.IsNullOrWhiteSpace(r.InstalledVersion) ? "Atualizado" : $"Atualizado ({r.InstalledVersion})",
                ComponentUpdateState.UpdateAvailable => string.IsNullOrWhiteSpace(r.LatestAvailableVersion) ? "Atualização disponível" : $"Disponível: {r.LatestAvailableVersion}",
                ComponentUpdateState.Incompatible => "Incompatível",
                ComponentUpdateState.Unknown => "Não verificado",
                _ => r.State.ToDisplayLabel()
            };
        }

        // Summarize frameworks conservatively: NEVER show Atualizado unless checked!
        var fwRecords = new[] { mmRec, cssRec, fxRec }.Where(r => r is not null).Cast<ComponentUpdateRecord>().ToArray();
        ComponentUpdateState fwState;
        string fwText;
        if (fwRecords.Length == 0 || fwRecords.All(r => r.LastCheckUtc is null && r.State == ComponentUpdateState.Unknown))
        {
            fwState = ComponentUpdateState.Unknown;
            fwText = "Não verificado";
        }
        else if (fwRecords.Any(r => r.State == ComponentUpdateState.Incompatible))
        {
            fwState = ComponentUpdateState.Incompatible;
            fwText = "Incompatibilidade detetada";
        }
        else if (fwRecords.Any(r => r.State == ComponentUpdateState.UpdateAvailable))
        {
            fwState = ComponentUpdateState.UpdateAvailable;
            int cnt = fwRecords.Count(r => r.State == ComponentUpdateState.UpdateAvailable);
            fwText = $"{cnt} atualização(ões) disponível(eis)";
        }
        else if (fwRecords.Any(r => r.LastCheckUtc is null && r.State == ComponentUpdateState.Unknown))
        {
            fwState = ComponentUpdateState.Unknown;
            fwText = "Verificação parcial";
        }
        else
        {
            fwState = ComponentUpdateState.UpToDate;
            int instCount = fwRecords.Count(r => !string.IsNullOrWhiteSpace(r.InstalledVersion));
            fwText = instCount > 0 ? $"{instCount} atualizado(s)" : "Nenhum instalado";
        }

        int pendingCount = comps.Count(c => c.UpdatePending);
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

        var lastCheck = comps.Where(c => c.LastCheckUtc.HasValue).Max(c => c.LastCheckUtc);
        string lastCheckStr = lastCheck.HasValue
            ? $"Última verificação: {lastCheck.Value.LocalDateTime:HH:mm:ss}"
            : "Ainda não verificado";

        return new DashboardUpdateSummary(
            FormatSingle(cs2Rec),
            cs2Rec?.State ?? ComponentUpdateState.Unknown,
            fwText,
            fwState,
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
            CountPendingItems(comps),
            GetVerifiedFrameworksState(fwRecords),
            wsRec?.CompatibilityState == ComponentCompatibilityState.Warning);
    }

    private static int? CountPendingItems(IEnumerable<ComponentUpdateRecord> components)
    {
        int count = 0;
        foreach (var component in components.Where(c => c.UpdatePending))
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
        foreach (var state in new[] { ComponentUpdateState.Failed, ComponentUpdateState.Incompatible,
                     ComponentUpdateState.UpdateAvailable, ComponentUpdateState.Updating,
                     ComponentUpdateState.Downloading, ComponentUpdateState.Validating,
                     ComponentUpdateState.WaitingForMaintenance, ComponentUpdateState.Checking, ComponentUpdateState.Restored })
        {
            if (records.Any(r => r.State == state))
                return state;
        }

        return records.All(r => r.LastCheckUtc.HasValue && r.State == ComponentUpdateState.UpToDate)
            ? ComponentUpdateState.UpToDate : ComponentUpdateState.Unknown;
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
        var now = timeProvider.GetUtcNow();
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var existing = doc.Components.FirstOrDefault(c =>
            string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) &&
            c.ComponentKind == ManagedComponentKind.Plugins)
            ?? ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Plugins, baseKey, basePhysical, now);

        IReadOnlyList<InstalledPluginInfo> plugins = [];
        if (pluginAutoUpdate is not null)
        {
            plugins = await pluginAutoUpdate.GetAnnotatedPluginsAsync(token).ConfigureAwait(false);
        }
        else if (pluginManager is not null)
        {
            var fw = await frameworkManager.InspectAsync(installation, null, token).ConfigureAwait(false);
            plugins = await pluginManager.ScanPluginsAsync(installation, fw, null, null, token).ConfigureAwait(false);
        }

        int pendingUpdates = plugins.Count(p => p.HasUpdateAvailable);
        int compatIssues = plugins.Count(p => p.HasMissingDependency);
        var state = compatIssues > 0
            ? ComponentUpdateState.Incompatible
            : pendingUpdates > 0
                ? ComponentUpdateState.UpdateAvailable
                : ComponentUpdateState.UpToDate;

        string summary = plugins.Count == 0
            ? "Nenhum plugin instalado."
            : pendingUpdates > 0
                ? $"{plugins.Count} plugin(s); {pendingUpdates} atualização(ões) disponível(eis)."
                : $"{plugins.Count} plugin(s) verificado(s).";

        var interval = TimeSpan.FromMinutes(ComponentUpdateStore.NormalizeInterval(ManagedComponentKind.Plugins, existing.CheckIntervalMinutes));
        var updated = existing with
        {
            InstalledVersion = $"{plugins.Count} instalado(s)",
            LatestAvailableVersion = pendingUpdates > 0 ? $"+{pendingUpdates} pendente(s)" : $"{plugins.Count} instalado(s)",
            CompatibilityState = compatIssues > 0 ? ComponentCompatibilityState.DependencyMissing : ComponentCompatibilityState.Compatible,
            CompatibilityDetail = compatIssues > 0 ? $"{compatIssues} plugin(s) com dependência em falta." : "Dependências de plugins satisfeitas.",
            State = state,
            UpdatePending = pendingUpdates > 0,
            LastCheckUtc = now,
            NextCheckUtc = now + interval,
            LastResultSummary = summary
        };

        var comps = doc.Components
            .Where(c => !string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) || c.ComponentKind != ManagedComponentKind.Plugins)
            .Append(updated)
            .ToArray();
        await store.SaveAsync(profileDirectory, doc with { Components = comps }, token).ConfigureAwait(false);
        return updated;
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
        return ValueTask.CompletedTask;
    }
}
