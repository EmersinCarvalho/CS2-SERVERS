using System.Text.Json;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Updates;

public sealed class WorkshopAutoUpdateService
{
    private readonly string profileDirectory;
    private readonly Func<Installation?> resolveInstallation;
    private readonly Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles;
    private readonly InstanceLifecycleManager lifecycle;
    private readonly ComponentUpdateStore store;
    private readonly SteamWorkshopService workshopService;
    private readonly MapRotationStore rotationStore;
    private readonly MaintenanceOrchestratorService? orchestrator;
    private readonly RconService? rconService;
    private readonly Func<InstanceLaunchProfile, CancellationToken, Task<string?>>? customActiveMapProbe;
    private readonly TimeProvider timeProvider;

    public WorkshopAutoUpdateService(
        string profileDirectory,
        Func<Installation?> resolveInstallation,
        Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles,
        InstanceLifecycleManager lifecycle,
        ComponentUpdateStore store,
        SteamWorkshopService workshopService,
        MapRotationStore rotationStore,
        MaintenanceOrchestratorService? orchestrator = null,
        RconService? rconService = null,
        Func<InstanceLaunchProfile, CancellationToken, Task<string?>>? customActiveMapProbe = null,
        TimeProvider? timeProvider = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        this.resolveInstallation = resolveInstallation;
        this.resolveProfiles = resolveProfiles;
        this.lifecycle = lifecycle;
        this.store = store;
        this.workshopService = workshopService;
        this.rotationStore = rotationStore;
        this.orchestrator = orchestrator;
        this.rconService = rconService;
        this.customActiveMapProbe = customActiveMapProbe;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ComponentUpdateRecord> CheckWorkshopAsync(
        Installation installation,
        CancellationToken token = default)
    {
        var now = timeProvider.GetUtcNow();
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var existing = FindOrCreate(doc, baseKey, basePhysical, now);

        var library = await workshopService.LoadLibraryAsync(installation.Root, token).ConfigureAwait(false);
        var rotations = await rotationStore.GetAllRotationsAsync(token).ConfigureAwait(false);
        var trackedIds = CollectTrackedWorkshopIds(installation, library, rotations);

        var interval = TimeSpan.FromMinutes(ComponentUpdateStore.NormalizeInterval(ManagedComponentKind.Workshop, existing.CheckIntervalMinutes));
        if (trackedIds.Count == 0)
        {
            var emptyRec = existing with
            {
                BasePhysicalPath = basePhysical,
                InstalledVersion = "0 itens",
                LatestAvailableVersion = "0 itens",
                CompatibilityState = ComponentCompatibilityState.Compatible,
                CompatibilityDetail = "Nenhum mapa ou coleção Workshop configurado nesta base.",
                State = ComponentUpdateState.UpToDate,
                UpdatePending = false,
                LastCheckUtc = now,
                NextCheckUtc = now + interval,
                LastResultSummary = "Sem itens Workshop para verificar.",
                FailureCount = 0,
                BackoffUntilUtc = null
            };
            await SaveRecordAsync(doc, emptyRec, null, null, now, token).ConfigureAwait(false);
            return emptyRec;
        }

        WorkshopBatchQueryResult batch;
        try
        {
            batch = await workshopService.FetchPublishedFileQueryAsync(trackedIds.ToArray(), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            int fails = existing.FailureCount + 1;
            var backoff = Cs2AndSteamCmdUpdateService.ComputeBackoff(fails);
            var errRec = existing with
            {
                State = ComponentUpdateState.Failed,
                UpdatePending = false,
                LastCheckUtc = now,
                FailureCount = fails,
                BackoffUntilUtc = now + backoff,
                NextCheckUtc = now + backoff,
                LastResultSummary = $"Falha ao consultar Steam Workshop API: {ex.Message}"
            };
            await SaveRecordAsync(
                doc,
                errRec,
                null,
                new ComponentUpdateHistoryEntry(
                    Guid.NewGuid().ToString("N")[..12],
                    ManagedComponentKind.Workshop,
                    baseKey,
                    "Verificação",
                    ComponentUpdateState.Failed,
                    existing.InstalledVersion,
                    existing.LatestAvailableVersion,
                    now,
                    false,
                    errRec.LastResultSummary),
                now,
                token).ConfigureAwait(false);
            return errRec;
        }

        var meta = CloneMeta(existing.ExtraMetadata);
        var pendingIds = new List<string>();
        var unavailableIds = new List<string>(batch.UnavailableIds);
        var updatedLibraryBatch = new List<WorkshopItemMetadata>();

        // Also query collection children for tracked collections
        var collectionNewChildren = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in trackedIds)
        {
            bool isKnownCollection = (batch.Found.TryGetValue(id, out var rem) && rem.IsCollection) ||
                                     (library.TryGetValue(id, out var loc) && loc.IsCollection) ||
                                     rotations.Values.Any(r => string.Equals(r.WorkshopCollectionId, id, StringComparison.Ordinal));
            if (!isKnownCollection) continue;

            var children = await workshopService.FetchCollectionChildrenAsync(id, token).ConfigureAwait(false);
            if (batch.Found.TryGetValue(id, out var remCol))
            {
                updatedLibraryBatch.Add(remCol with { IsCollection = true, ChildrenIds = children });
            }

            foreach (string childId in children)
            {
                if (!MapCatalogService.IsWorkshopItemInstalled(installation, childId) && !pendingIds.Contains(childId, StringComparer.Ordinal))
                {
                    collectionNewChildren.Add(childId);
                }
            }
        }

        if (collectionNewChildren.Count > 0)
        {
            var childBatch = await workshopService.FetchPublishedFileQueryAsync(collectionNewChildren.ToArray(), token).ConfigureAwait(false);
            foreach (var kv in childBatch.Found)
            {
                if (kv.Value.AppId == 0 || kv.Value.AppId == 730)
                    pendingIds.Add(kv.Key);
            }
            foreach (string u in childBatch.UnavailableIds)
            {
                if (!unavailableIds.Contains(u, StringComparer.Ordinal))
                    unavailableIds.Add(u);
            }
        }

        foreach (string id in trackedIds)
        {
            if (unavailableIds.Contains(id))
                continue;
            if (!batch.Found.TryGetValue(id, out var remote))
                continue;
            if (remote.IsCollection)
                continue;
            if (remote.AppId != 0 && remote.AppId != 730)
                continue;

            bool installedOnDisk = MapCatalogService.IsWorkshopItemInstalled(installation, id);
            long? localTs = ResolveLocalUpdatedUnix(meta, library, id);
            long remoteTs = remote.UpdatedAtUtc?.ToUnixTimeSeconds() ?? 0;

            bool needsUpdate = !installedOnDisk || (remoteTs > 0 && (!localTs.HasValue || remoteTs > localTs.Value));
            if (needsUpdate)
            {
                if (!pendingIds.Contains(id, StringComparer.Ordinal))
                    pendingIds.Add(id);
            }
            else if (remoteTs > 0)
            {
                meta[$"installedTs:{id}"] = remoteTs.ToString();
            }

            if (installedOnDisk && !needsUpdate)
            {
                updatedLibraryBatch.Add(remote);
            }
        }

        if (updatedLibraryBatch.Count > 0)
        {
            await workshopService.SaveLibraryItemsAsync(installation.Root, updatedLibraryBatch, token).ConfigureAwait(false);
        }

        if (pendingIds.Count > 0)
            meta["pendingWorkshopIds"] = string.Join(',', pendingIds);
        else
            meta.Remove("pendingWorkshopIds");

        if (unavailableIds.Count > 0)
            meta["unavailableWorkshopIds"] = string.Join(',', unavailableIds);
        else
            meta.Remove("unavailableWorkshopIds");

        int installedCount = trackedIds.Count(id => MapCatalogService.IsWorkshopItemInstalled(installation, id));
        bool hasUnavailable = unavailableIds.Count > 0;
        var compatState = hasUnavailable ? ComponentCompatibilityState.Warning : ComponentCompatibilityState.Compatible;
        string compatDetail = hasUnavailable
            ? $"Item(ns) Workshop removido(s) ou indisponível(eis) ({string.Join(", ", unavailableIds)}); ficheiros locais e rotações preservados."
            : $"{trackedIds.Count} item(ns) Workshop verificados na Steam Web API.";

        var nextState = pendingIds.Count > 0
            ? ComponentUpdateState.UpdateAvailable
            : ComponentUpdateState.UpToDate;

        string summary = pendingIds.Count > 0
            ? $"{pendingIds.Count} atualização(ões) Workshop pendente(s) ({string.Join(", ", pendingIds)})."
            : $"{installedCount}/{trackedIds.Count} item(ns) Workshop atualizados.";
        if (hasUnavailable)
            summary += $" Aviso: indisponível(eis) {string.Join(", ", unavailableIds)}.";

        var updatedRec = existing with
        {
            BasePhysicalPath = basePhysical,
            InstalledVersion = $"{installedCount}/{trackedIds.Count} itens",
            LatestAvailableVersion = pendingIds.Count > 0 ? $"+{pendingIds.Count} pendente(s)" : $"{trackedIds.Count} itens",
            CompatibilityState = compatState,
            CompatibilityDetail = compatDetail,
            State = nextState,
            UpdatePending = pendingIds.Count > 0,
            LastCheckUtc = now,
            NextCheckUtc = now + interval,
            LastResultSummary = summary,
            FailureCount = 0,
            BackoffUntilUtc = null,
            ExtraMetadata = meta
        };

        await SaveRecordAsync(
            doc,
            updatedRec,
            hasUnavailable ? compatDetail : null,
            new ComponentUpdateHistoryEntry(
                Guid.NewGuid().ToString("N")[..12],
                ManagedComponentKind.Workshop,
                baseKey,
                "Verificação",
                nextState,
                updatedRec.InstalledVersion,
                updatedRec.LatestAvailableVersion,
                now,
                true,
                summary),
            now,
            token).ConfigureAwait(false);

        return updatedRec;
    }

    public async Task<IReadOnlySet<string>> GetActiveWorkshopIdsInUseAsync(
        Installation installation,
        CancellationToken token = default)
    {
        var map = await GetActiveWorkshopMapUsageByInstanceAsync(installation, token).ConfigureAwait(false);
        return map.Values.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);
    }

    private async Task<Dictionary<string, HashSet<string>>> GetActiveWorkshopMapUsageByInstanceAsync(
        Installation installation,
        CancellationToken token = default)
    {
        var perInstance = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var prof in resolveProfiles())
        {
            var snap = lifecycle.GetSnapshot(prof.Instance.Id);
            if (snap.State is not (InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.StartRequested))
                continue;

            var active = new HashSet<string>(StringComparer.Ordinal);
            if (MapCatalogService.TryExtractWorkshopId(prof.Instance.Map, out string cfgId))
                active.Add(cfgId);

            if (customActiveMapProbe is not null)
            {
                try
                {
                    string? probeMap = await customActiveMapProbe(prof, token).ConfigureAwait(false);
                    if (MapCatalogService.TryExtractWorkshopId(probeMap, out string liveId))
                        active.Add(liveId);
                }
                catch { }
            }
            else if (rconService is not null && snap.State == InstanceLifecycleState.Ready)
            {
                try
                {
                    var lines = await rconService.SendCommandAsync(prof.Instance.Id, prof.Instance.Port, "status", token).ConfigureAwait(false);
                    string? parsed = MapCatalogService.TryParseConfirmedMapFromStatus(lines);
                    if (MapCatalogService.TryExtractWorkshopId(parsed, out string rconId))
                        active.Add(rconId);
                }
                catch { }
            }

            if (active.Count > 0)
                perInstance[prof.Instance.Id] = active;
        }
        return perInstance;
    }

    public async Task<MaintenanceHandlerResult> ApplyWorkshopUpdatesAsync(
        Installation installation,
        MaintenanceOperationOrigin origin,
        IReadOnlyList<string>? targetIds = null,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        if (orchestrator is not null)
        {
            var affected = resolveProfiles().Select(p => p.Instance.Id).ToArray();
            return await orchestrator.ExecuteCoordinatedActionAsync(
                new MaintenanceOperationRequest(
                    MaintenanceOperationKind.WorkshopUpdate,
                    origin,
                    "Atualização coordenada Steam Workshop",
                    installation.BaseDirectory,
                    affected,
                    ForceAuthorization: origin == MaintenanceOperationOrigin.Manual),
                async (_, ctx, ct) =>
                {
                    var res = await ExecuteWorkshopUpdatesCoreAsync(installation, ctx, targetIds, allowCoordinatedConflictStop: true, progress, ct).ConfigureAwait(false);
                    return (res, res);
                },
                token).ConfigureAwait(false);
        }

        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        await using var standaloneCtx = new MaintenanceExecutionContext(
            Guid.NewGuid().ToString("N")[..12],
            baseKey,
            basePhysical,
            [],
            [],
            new HashSet<string>(StringComparer.Ordinal),
            (_, _, _, _, _) => Task.CompletedTask,
            _ => Task.FromResult<IDisposable?>(null),
            () => ValueTask.CompletedTask);

        return await ExecuteWorkshopUpdatesCoreAsync(installation, standaloneCtx, targetIds, allowCoordinatedConflictStop: false, progress, token).ConfigureAwait(false);
    }

    public async Task<MaintenanceHandlerResult> ExecuteWorkshopUpdatesCoreAsync(
        Installation installation,
        MaintenanceExecutionContext ctx,
        IReadOnlyList<string>? targetIds = null,
        bool allowCoordinatedConflictStop = false,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        var now = timeProvider.GetUtcNow();
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var record = FindOrCreate(doc, baseKey, basePhysical, now);

        var idsToUpdate = (targetIds is { Count: > 0 }
                ? targetIds
                : ParseCsv(record.ExtraMetadata, "pendingWorkshopIds"))
            .Where(SteamWorkshopService.IsValidWorkshopId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (idsToUpdate.Length == 0)
        {
            return new MaintenanceHandlerResult(true, "Nenhuma atualização Steam Workshop pendente.");
        }

        // Snapshot existing rotations before updates so we can assert/preserve collections & rotations.
        var rotationsBefore = await rotationStore.GetAllRotationsAsync(token).ConfigureAwait(false);
        var unavailableIds = ParseCsv(record.ExtraMetadata, "unavailableWorkshopIds").ToHashSet(StringComparer.Ordinal);
        var inUseByInstance = await GetActiveWorkshopMapUsageByInstanceAsync(installation, token).ConfigureAwait(false);
        var stoppedConflicting = new List<InstanceLaunchProfile>();

        if (allowCoordinatedConflictStop && inUseByInstance.Count > 0)
        {
            var updateSet = new HashSet<string>(idsToUpdate, StringComparer.Ordinal);
            foreach (var prof in resolveProfiles())
            {
                if (!inUseByInstance.TryGetValue(prof.Instance.Id, out var activeWids)) continue;
                if (!activeWids.Any(updateSet.Contains)) continue;

                await ctx.ReportStateAsync(MaintenanceOperationState.StoppingServers, $"A parar '{prof.Instance.Name}' com mapa Workshop em atualização", null, null, token).ConfigureAwait(false);
                ctx.AuthorizeInstanceStart(prof.Instance.Id);
                await lifecycle.StopAsync(prof.Instance.Id, token).ConfigureAwait(false);
                stoppedConflicting.Add(prof);
            }

            // Recompute active usage after stopping conflicting instances
            inUseByInstance = await GetActiveWorkshopMapUsageByInstanceAsync(installation, token).ConfigureAwait(false);
        }

        var inUseIds = inUseByInstance.Values.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);
        await ctx.ReportStateAsync(MaintenanceOperationState.Applying, "A atualizar itens Steam Workshop", null, $"{idsToUpdate.Length} item(ns)", token).ConfigureAwait(false);

        WorkshopBatchQueryResult? remoteDetails = null;
        try
        {
            remoteDetails = await workshopService.FetchPublishedFileQueryAsync(idsToUpdate, token).ConfigureAwait(false);
        }
        catch { }

        var meta = CloneMeta(record.ExtraMetadata);
        var updatedItems = new List<WorkshopItemMetadata>();
        var remainingPending = new List<string>();
        var deferredActive = new List<string>();
        var failedIds = new List<string>();
        int appliedCount = 0;

        foreach (string id in idsToUpdate)
        {
            token.ThrowIfCancellationRequested();

            if (unavailableIds.Contains(id) || remoteDetails?.UnavailableIds.Contains(id) == true)
            {
                // Keep local VPK untouched; do not fail whole batch or delete missing Workshop item.
                unavailableIds.Add(id);
                continue;
            }

            if (inUseIds.Contains(id))
            {
                deferredActive.Add(id);
                remainingPending.Add(id);
                continue;
            }

            var dl = await workshopService.DownloadOrUpdateAsync(
                installation,
                id,
                new Progress<WorkshopOperationProgress>(p => progress?.Report(p.Message)),
                token).ConfigureAwait(false);

            if (dl.State == WorkshopOperationState.Completed)
            {
                appliedCount++;
                if (remoteDetails is not null && remoteDetails.Found.TryGetValue(id, out var rem))
                {
                    updatedItems.Add(rem);
                    if (rem.UpdatedAtUtc is { } uts)
                        meta[$"installedTs:{id}"] = uts.ToUnixTimeSeconds().ToString();
                }
            }
            else if (dl.State == WorkshopOperationState.Cancelled)
            {
                remainingPending.Add(id);
                throw new OperationCanceledException($"Transferência do mapa Workshop {id} cancelada.");
            }
            else
            {
                failedIds.Add(id);
                remainingPending.Add(id);
            }
        }

        if (stoppedConflicting.Count > 0)
        {
            await ctx.ReportStateAsync(MaintenanceOperationState.RestartingServers, "A reiniciar instâncias após atualização Workshop", null, null, CancellationToken.None).ConfigureAwait(false);
            foreach (var prof in stoppedConflicting)
            {
                try { await lifecycle.StartAsync(prof, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }

        if (updatedItems.Count > 0)
            await workshopService.SaveLibraryItemsAsync(installation.Root, updatedItems, CancellationToken.None).ConfigureAwait(false);

        if (remainingPending.Count > 0)
            meta["pendingWorkshopIds"] = string.Join(',', remainingPending);
        else
            meta.Remove("pendingWorkshopIds");

        if (unavailableIds.Count > 0)
            meta["unavailableWorkshopIds"] = string.Join(',', unavailableIds);

        bool succeeded = failedIds.Count == 0 && deferredActive.Count == 0;
        var finalState = failedIds.Count > 0
            ? ComponentUpdateState.Failed
            : remainingPending.Count > 0
                ? ComponentUpdateState.WaitingForMaintenance
                : ComponentUpdateState.UpToDate;

        string summary = failedIds.Count > 0
            ? $"{appliedCount} atualizado(s); falha em: {string.Join(", ", failedIds)}."
            : deferredActive.Count > 0
                ? $"{appliedCount} atualizado(s); adiado por mapa em uso ativo: {string.Join(", ", deferredActive)}."
                : $"{appliedCount} item(ns) Steam Workshop atualizado(s); rotações preservadas ({rotationsBefore.Count}).";

        int nextFailCount = failedIds.Count > 0 ? record.FailureCount + 1 : 0;
        var updatedRec = record with
        {
            State = finalState,
            UpdatePending = remainingPending.Count > 0,
            LastUpdateUtc = now,
            LastCheckUtc = now,
            NextCheckUtc = failedIds.Count > 0
                ? now + Cs2AndSteamCmdUpdateService.ComputeBackoff(nextFailCount)
                : now + TimeSpan.FromMinutes(ComponentUpdateStore.NormalizeInterval(ManagedComponentKind.Workshop, record.CheckIntervalMinutes)),
            BackoffUntilUtc = failedIds.Count > 0 ? now + Cs2AndSteamCmdUpdateService.ComputeBackoff(nextFailCount) : null,
            FailureCount = nextFailCount,
            LastResultSummary = summary,
            ExtraMetadata = meta
        };

        await SaveRecordAsync(
            doc,
            updatedRec,
            null,
            new ComponentUpdateHistoryEntry(
                Guid.NewGuid().ToString("N")[..12],
                ManagedComponentKind.Workshop,
                baseKey,
                "Atualização",
                finalState,
                record.InstalledVersion,
                updatedRec.InstalledVersion,
                now,
                succeeded,
                summary),
            now,
            CancellationToken.None).ConfigureAwait(false);

        return new MaintenanceHandlerResult(succeeded, summary);
    }

    private static List<string> CollectTrackedWorkshopIds(
        Installation installation,
        Dictionary<string, WorkshopItemMetadata> library,
        IReadOnlyDictionary<string, InstanceMapRotation> rotations)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in library.Keys)
        {
            if (SteamWorkshopService.IsValidWorkshopId(key))
                ids.Add(key);
        }

        foreach (string dir in new[]
        {
            MapCatalogService.GetWorkshopContentDirectory(installation.BaseDirectory),
            MapCatalogService.GetCs2RuntimeWorkshopContentDirectory(installation.BaseDirectory)
        })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                string folderName = Path.GetFileName(sub);
                if (SteamWorkshopService.IsValidWorkshopId(folderName))
                    ids.Add(folderName);
            }
        }

        foreach (var rot in rotations.Values)
        {
            if (SteamWorkshopService.IsValidWorkshopId(rot.WorkshopCollectionId))
                ids.Add(rot.WorkshopCollectionId!);
            if (MapCatalogService.TryExtractWorkshopId(rot.InitialMap, out string initId))
                ids.Add(initId);
            foreach (string m in rot.Maps)
            {
                if (MapCatalogService.TryExtractWorkshopId(m, out string mid))
                    ids.Add(mid);
            }
        }

        return ids.ToList();
    }

    private static long? ResolveLocalUpdatedUnix(
        Dictionary<string, string> meta,
        Dictionary<string, WorkshopItemMetadata> library,
        string workshopId)
    {
        if (meta.TryGetValue($"installedTs:{workshopId}", out string? rawTs) && long.TryParse(rawTs, out long parsed))
            return parsed;
        if (library.TryGetValue(workshopId, out var lib) && lib.UpdatedAtUtc is { } u)
            return u.ToUnixTimeSeconds();
        return null;
    }

    private static IReadOnlyList<string> ParseCsv(IReadOnlyDictionary<string, string>? meta, string key)
    {
        if (meta is null || !meta.TryGetValue(key, out string? raw) || string.IsNullOrWhiteSpace(raw))
            return [];
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static ComponentUpdateRecord FindOrCreate(
        ComponentUpdateStoreDocument doc,
        string baseKey,
        string basePhysical,
        DateTimeOffset now) =>
        doc.Components.FirstOrDefault(c =>
            string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) &&
            c.ComponentKind == ManagedComponentKind.Workshop)
        ?? ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Workshop, baseKey, basePhysical, now);

    private static Dictionary<string, string> CloneMeta(IReadOnlyDictionary<string, string>? existing) =>
        existing is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(existing, StringComparer.OrdinalIgnoreCase);

    private async Task SaveRecordAsync(
        ComponentUpdateStoreDocument doc,
        ComponentUpdateRecord record,
        string? alertMessage,
        ComponentUpdateHistoryEntry? entry,
        DateTimeOffset now,
        CancellationToken token)
    {
        var bs = new Dictionary<string, BaseUpdateSettings>(doc.BaseSettings, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(alertMessage))
        {
            bs[record.BaseCanonicalKey] = (bs.TryGetValue(record.BaseCanonicalKey, out var cur) ? cur : new BaseUpdateSettings(record.BaseCanonicalKey)) with
            {
                HasPriorityAlert = true,
                PriorityAlertMessage = alertMessage,
                PriorityAlertUtc = now
            };
        }

        var comps = doc.Components
            .Where(c => !string.Equals(c.BaseCanonicalKey, record.BaseCanonicalKey, StringComparison.OrdinalIgnoreCase) || c.ComponentKind != record.ComponentKind)
            .Append(record)
            .ToArray();
        var hist = entry is null ? doc.RecentHistory : doc.RecentHistory.Append(entry).ToArray();
        await store.SaveAsync(profileDirectory, doc with
        {
            BaseSettings = bs,
            Components = comps,
            RecentHistory = hist
        }, token).ConfigureAwait(false);
    }
}
