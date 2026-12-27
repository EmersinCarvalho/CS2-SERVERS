using CS2Servers.Core.Backups;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Updates;

public interface IFrameworkUpdateAdapter
{
    FrameworkKind FrameworkKind { get; }
    ManagedComponentKind ComponentKind { get; }
    Task<ComponentUpdateRecord> CheckAsync(
        Installation installation,
        IReadOnlyDictionary<FrameworkKind, FrameworkReleaseInfo>? sharedReleases = null,
        CancellationToken token = default);
    Task<MaintenanceHandlerResult> ApplyAsync(
        Installation installation,
        MaintenanceExecutionContext ctx,
        bool deferRestartToBatch = false,
        IProgress<string>? progress = null,
        CancellationToken token = default);
}

public sealed class FrameworkAutoUpdateService
{
    private readonly string profileDirectory;
    private readonly Func<Installation?> resolveInstallation;
    private readonly Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles;
    private readonly InstanceLifecycleManager lifecycle;
    private readonly ComponentUpdateStore store;
    private readonly FrameworkManagerService frameworkManager;
    private readonly MaintenanceOrchestratorService? orchestrator;
    private readonly BackupService? backupService;
    private readonly RconService? rconService;
    private readonly Func<Installation, InstanceLaunchProfile, CancellationToken, Task<Dictionary<string, (PluginServerLoadState State, string Detail)>>>? customRconQuery;
    private readonly TimeProvider timeProvider;
    private readonly Dictionary<FrameworkKind, IFrameworkUpdateAdapter> adapters;

    public FrameworkAutoUpdateService(
        string profileDirectory,
        Func<Installation?> resolveInstallation,
        Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles,
        InstanceLifecycleManager lifecycle,
        ComponentUpdateStore store,
        FrameworkManagerService frameworkManager,
        MaintenanceOrchestratorService? orchestrator = null,
        BackupService? backupService = null,
        RconService? rconService = null,
        Func<Installation, InstanceLaunchProfile, CancellationToken, Task<Dictionary<string, (PluginServerLoadState State, string Detail)>>>? customRconQuery = null,
        TimeProvider? timeProvider = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        this.resolveInstallation = resolveInstallation;
        this.resolveProfiles = resolveProfiles;
        this.lifecycle = lifecycle;
        this.store = store;
        this.frameworkManager = frameworkManager;
        this.orchestrator = orchestrator;
        this.backupService = backupService;
        this.rconService = rconService;
        this.customRconQuery = customRconQuery;
        this.timeProvider = timeProvider ?? TimeProvider.System;

        adapters = new Dictionary<FrameworkKind, IFrameworkUpdateAdapter>
        {
            [FrameworkKind.MetamodSource] = new StandardFrameworkAdapter(this, FrameworkKind.MetamodSource),
            [FrameworkKind.CounterStrikeSharp] = new StandardFrameworkAdapter(this, FrameworkKind.CounterStrikeSharp),
            [FrameworkKind.Cs2Fixes] = new StandardFrameworkAdapter(this, FrameworkKind.Cs2Fixes)
        };
    }

    public IFrameworkUpdateAdapter GetAdapter(FrameworkKind kind) => adapters[kind];

    public async Task<IReadOnlyList<ComponentUpdateRecord>> CheckAllFrameworksAsync(
        Installation installation,
        CancellationToken token = default)
    {
        IReadOnlyDictionary<FrameworkKind, FrameworkReleaseInfo>? releases = null;
        try
        {
            releases = await frameworkManager.CheckAndPersistReleasesAsync(installation, includePrereleases: false, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            var results = new List<ComponentUpdateRecord>(3);
            foreach (var kind in new[] { FrameworkKind.MetamodSource, FrameworkKind.CounterStrikeSharp, FrameworkKind.Cs2Fixes })
            {
                results.Add(await PersistCheckErrorAsync(installation, kind, ex.Message, token).ConfigureAwait(false));
            }
            return results;
        }

        var storedChecks = await frameworkManager.GetVerificationRecordsAsync(installation.Root, token).ConfigureAwait(false);
        var list = new List<ComponentUpdateRecord>(3);
        foreach (var kind in new[] { FrameworkKind.MetamodSource, FrameworkKind.CounterStrikeSharp, FrameworkKind.Cs2Fixes })
        {
            if (!releases.ContainsKey(kind) &&
                storedChecks.TryGetValue(kind, out var rec) &&
                rec.Outcome == ExtensionCheckOutcome.Failed)
            {
                list.Add(await PersistCheckErrorAsync(installation, kind, rec.ErrorMessage ?? "Falha ao verificar atualizações.", token).ConfigureAwait(false));
                continue;
            }
            list.Add(await CheckFrameworkAsync(installation, kind, releases, token).ConfigureAwait(false));
        }
        return list;
    }

    public Task<ComponentUpdateRecord> CheckFrameworkAsync(
        Installation installation,
        FrameworkKind kind,
        IReadOnlyDictionary<FrameworkKind, FrameworkReleaseInfo>? sharedReleases = null,
        CancellationToken token = default) =>
        adapters[kind].CheckAsync(installation, sharedReleases, token);

    public async Task<MaintenanceHandlerResult> ApplyFrameworkUpdateAsync(
        Installation installation,
        FrameworkKind kind,
        MaintenanceOperationOrigin origin,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        if (orchestrator is not null)
        {
            var affected = resolveProfiles().Select(p => p.Instance.Id).ToArray();
            return await orchestrator.ExecuteCoordinatedActionAsync(
                new MaintenanceOperationRequest(
                    MaintenanceOperationKind.FrameworkUpdate,
                    origin,
                    $"Atualização {kind.ToComponentKind().ToDisplayName()}",
                    installation.BaseDirectory,
                    affected,
                    PayloadJson: kind.ToString(),
                    ForceAuthorization: origin == MaintenanceOperationOrigin.Manual),
                async (_, ctx, ct) =>
                {
                    var res = await ExecuteFrameworkUpdateCoreAsync(installation, kind, ctx, deferRestartToBatch: false, progress, ct).ConfigureAwait(false);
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
            ct => Task.Run<IDisposable?>(() => installation.AcquireMaintenance(), ct),
            () => ValueTask.CompletedTask);

        return await ExecuteFrameworkUpdateCoreAsync(installation, kind, standaloneCtx, deferRestartToBatch: false, progress, token).ConfigureAwait(false);
    }

    public async Task<MaintenanceHandlerResult> ExecuteFrameworkUpdateCoreAsync(
        Installation installation,
        FrameworkKind kind,
        MaintenanceExecutionContext ctx,
        bool deferRestartToBatch,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        var now = timeProvider.GetUtcNow();
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var compKind = kind.ToComponentKind();
        var record = FindOrCreate(doc, compKind, baseKey, basePhysical, now);

        var statuses = await frameworkManager.InspectAsync(installation, null, token).ConfigureAwait(false);
        var targetStatus = statuses.First(s => s.Kind == kind);
        string? installedVersion = targetStatus.InstalledVersion;

        if (!targetStatus.IsInstalled)
        {
            const string notInstalledMsg = "Framework não está instalado nesta base CS2; atualização automática ignorada.";
            return new MaintenanceHandlerResult(false, notInstalledMsg);
        }

        if (record.Policy == ComponentUpdatePolicy.Pinned)
        {
            if (string.IsNullOrWhiteSpace(record.PinnedVersion) ||
                DependencyCompatibilityEvaluator.CompareVersions(installedVersion, record.PinnedVersion) == 0)
            {
                string pinnedMsg = $"Versão fixada em {installedVersion ?? record.PinnedVersion ?? "atual"}; atualização ignorada pela política Pinned.";
                return new MaintenanceHandlerResult(true, pinnedMsg);
            }
        }

        IReadOnlyDictionary<FrameworkKind, FrameworkReleaseInfo> latestMap;
        FrameworkReleaseInfo? release;
        try
        {
            if (record.Policy == ComponentUpdatePolicy.Pinned && !string.IsNullOrWhiteSpace(record.PinnedVersion))
            {
                release = await frameworkManager.FetchSpecificReleaseAsync(kind, record.PinnedVersion, installation, token).ConfigureAwait(false);
                latestMap = new Dictionary<FrameworkKind, FrameworkReleaseInfo>();
            }
            else
            {
                latestMap = await frameworkManager.FetchLatestReleasesAsync(installation, includePrereleases: false, token).ConfigureAwait(false);
                latestMap.TryGetValue(kind, out release);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
        {
            await PersistOperationFailureAsync(doc, record, ex.Message, ComponentUpdateState.Failed, now, token).ConfigureAwait(false);
            return new MaintenanceHandlerResult(false, ex.Message);
        }

        if (release is null)
        {
            const string noReleaseMsg = "Nenhuma release Windows compatível encontrada.";
            await PersistOperationFailureAsync(doc, record, noReleaseMsg, ComponentUpdateState.Failed, now, token).ConfigureAwait(false);
            return new MaintenanceHandlerResult(false, noReleaseMsg);
        }

        // Prevent accidental downgrade unless explicitly pinned to that version.
        if (record.Policy != ComponentUpdatePolicy.Pinned &&
            !DependencyCompatibilityEvaluator.IsNewerVersion(installedVersion, release.Version))
        {
            string upMsg = $"{compKind.ToDisplayName()} já está na versão {installedVersion ?? release.Version}.";
            var upRec = record with
            {
                InstalledVersion = installedVersion,
                LatestAvailableVersion = release.Version,
                State = ComponentUpdateState.UpToDate,
                UpdatePending = false,
                LastCheckUtc = now,
                NextCheckUtc = now + TimeSpan.FromMinutes(ComponentUpdateStore.NormalizeInterval(compKind, record.CheckIntervalMinutes)),
                LastResultSummary = upMsg
            };
            await SaveRecordAsync(doc, upRec, null, token).ConfigureAwait(false);
            return new MaintenanceHandlerResult(true, upMsg);
        }

        // Evaluate dependency & PLAPI compatibility BEFORE touching files.
        latestMap.TryGetValue(FrameworkKind.MetamodSource, out var mmRelease);
        var compat = DependencyCompatibilityEvaluator.EvaluateFramework(kind, installation, statuses, release, mmRelease);
        if (compat.State is ComponentCompatibilityState.Incompatible or ComponentCompatibilityState.DependencyMissing)
        {
            var incompRec = record with
            {
                CompatibilityState = compat.State,
                CompatibilityDetail = compat.Detail,
                State = ComponentUpdateState.Incompatible,
                LatestAvailableVersion = release.Version,
                UpdatePending = false,
                LastCheckUtc = now,
                LastResultSummary = compat.Detail
            };
            await SaveRecordAndAlertAsync(doc, incompRec, compat.Detail, now, token).ConfigureAwait(false);
            return new MaintenanceHandlerResult(false, compat.Detail);
        }

        if (IsVersionQuarantined(record, release.Version))
        {
            string qMsg = $"Versão {release.Version} de {compKind.ToDisplayName()} em quarentena após falha anterior.";
            return new MaintenanceHandlerResult(false, qMsg);
        }

        // Recovery point + SHA-256 verifiable snapshot before applying framework files.
        string? backupRef = null;
        if (backupService is not null)
        {
            try
            {
                await ctx.ReportStateAsync(MaintenanceOperationState.BackingUp, $"A criar ponto de recuperação antes de {compKind.ToDisplayName()}", null, release.Version, token).ConfigureAwait(false);
                var bkp = await backupService.CreateRecoveryPointAsync($"pre-{kind.ToString().ToLowerInvariant()}", BackupComponents.Extensions | BackupComponents.Instances, null, token).ConfigureAwait(false);
                backupRef = bkp?.FilePath;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                string bkpErr = $"Atualização cancelada por falha ao criar ponto de recuperação ({ex.Message}).";
                await PersistOperationFailureAsync(doc, record, bkpErr, ComponentUpdateState.Failed, now, token).ConfigureAwait(false);
                return new MaintenanceHandlerResult(false, bkpErr);
            }
        }

        FrameworkSnapshotInfo snapshot;
        await UpdateStateOnlyAsync(doc, record, ComponentUpdateState.Downloading, $"A transferir {compKind.ToDisplayName()} {release.Version}…", token).ConfigureAwait(false);
        using (await ctx.AcquirePhysicalLockAsync(token).ConfigureAwait(false))
        {
            snapshot = await frameworkManager.CreateVerifiableSnapshotAsync(installation, kind, token).ConfigureAwait(false);
            await ctx.ReportStateAsync(MaintenanceOperationState.Applying, $"A aplicar {compKind.ToDisplayName()} {release.Version}", null, release.AssetName, token).ConfigureAwait(false);
            await frameworkManager.InstallOrUpdateAsync(installation, release, progress, token, acquireMaintenanceLock: false).ConfigureAwait(false);
        }

        if (deferRestartToBatch)
        {
            // Save snapshot reference so batch post-restart validator can inspect RCON & roll back if needed.
            var meta = CloneMeta(record.ExtraMetadata);
            meta["pendingSnapshotDir"] = snapshot.SnapshotDirectory;
            meta["pendingTargetVersion"] = release.Version;
            meta["pendingFromVersion"] = installedVersion ?? "";
            meta["cssRuntimeVariant"] = release.RuntimeVariant.ToString();

            var stagedRec = record with
            {
                InstalledVersion = release.Version,
                LatestAvailableVersion = release.Version,
                State = ComponentUpdateState.Validating,
                CompatibilityState = compat.State,
                CompatibilityDetail = compat.Detail,
                LastResultSummary = $"{compKind.ToDisplayName()} {release.Version} aplicado; a aguardar validação pós-reinício.",
                ExtraMetadata = meta
            };
            await SaveRecordAsync(doc, stagedRec, null, CancellationToken.None).ConfigureAwait(false);
            return new MaintenanceHandlerResult(true, $"{compKind.ToDisplayName()} {release.Version} aplicado (validação pendente do reinício do lote).", BackupReference: backupRef);
        }

        // Single-component coordinated run: restart previously active instances once, then verify RCON load state.
        if (ctx.PreviouslyActiveInstanceIds.Count > 0)
        {
            await ctx.ReportStateAsync(MaintenanceOperationState.RestartingServers, "A reiniciar instâncias para validar framework", null, null, CancellationToken.None).ConfigureAwait(false);
            var profiles = resolveProfiles();
            foreach (string id in ctx.PreviouslyActiveInstanceIds)
            {
                var prof = profiles.FirstOrDefault(p => p.Instance.Id == id);
                if (prof is null) continue;
                try { await lifecycle.StartAsync(prof, CancellationToken.None).ConfigureAwait(false); } catch { }
            }
        }

        await ctx.ReportStateAsync(MaintenanceOperationState.Validating, $"A validar carregamento de {compKind.ToDisplayName()}", null, release.Version, CancellationToken.None).ConfigureAwait(false);
        return await ValidateAndRollbackIfNeededAsync(
            installation,
            kind,
            snapshot,
            installedVersion,
            release.Version,
            ctx.PreviouslyActiveInstanceIds,
            backupRef,
            CancellationToken.None).ConfigureAwait(false);
    }

    public async Task<MaintenanceHandlerResult> ValidatePostBatchRestartAsync(
        Installation installation,
        FrameworkKind kind,
        IReadOnlyList<string> previouslyActiveInstanceIds,
        string? backupRef,
        CancellationToken token = default)
    {
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        var record = FindOrCreate(doc, kind.ToComponentKind(), baseKey, basePhysical, timeProvider.GetUtcNow());

        string? snapDir = record.ExtraMetadata?.TryGetValue("pendingSnapshotDir", out var sd) == true ? sd : null;
        string targetVer = record.ExtraMetadata?.TryGetValue("pendingTargetVersion", out var tv) == true ? tv : (record.InstalledVersion ?? "");
        string? fromVer = record.ExtraMetadata?.TryGetValue("pendingFromVersion", out var fv) == true ? fv : null;

        FrameworkSnapshotInfo snapshot = !string.IsNullOrWhiteSpace(snapDir) && Directory.Exists(snapDir)
            ? new FrameworkSnapshotInfo(
                kind,
                snapDir,
                Path.Combine(installation.BaseDirectory, "game", "csgo"),
                Path.Combine(installation.BaseDirectory, "game", "csgo", "addons"),
                new Dictionary<string, string>(),
                DateTimeOffset.UtcNow)
            : await frameworkManager.CreateVerifiableSnapshotAsync(installation, kind, token).ConfigureAwait(false);

        return await ValidateAndRollbackIfNeededAsync(
            installation,
            kind,
            snapshot,
            fromVer,
            targetVer,
            previouslyActiveInstanceIds,
            backupRef,
            token).ConfigureAwait(false);
    }

    private async Task<MaintenanceHandlerResult> ValidateAndRollbackIfNeededAsync(
        Installation installation,
        FrameworkKind kind,
        FrameworkSnapshotInfo snapshot,
        string? previousVersion,
        string targetVersion,
        IReadOnlyList<string> previouslyActiveInstanceIds,
        string? backupRef,
        CancellationToken token)
    {
        var now = timeProvider.GetUtcNow();
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var compKind = kind.ToComponentKind();
        var record = FindOrCreate(doc, compKind, baseKey, basePhysical, now);

        bool loadConfirmedOrOffline = true;
        string verifyDetail = $"{compKind.ToDisplayName()} {targetVersion} atualizado na base partilhada.";

        var activeProfiles = resolveProfiles()
            .Where(p => previouslyActiveInstanceIds.Contains(p.Instance.Id, StringComparer.Ordinal) ||
                        lifecycle.GetSnapshot(p.Instance.Id).State is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated)
            .ToArray();

        if (activeProfiles.Length > 0 && (customRconQuery is not null || rconService is not null))
        {
            string expectedKey = kind switch
            {
                FrameworkKind.MetamodSource => "metamod:source",
                FrameworkKind.CounterStrikeSharp => "counterstrikesharp",
                FrameworkKind.Cs2Fixes => "cs2fixes",
                _ => ""
            };

            foreach (var prof in activeProfiles)
            {
                await WaitForReadyOrStoppedAsync(prof.Instance.Id, TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                var snapState = lifecycle.GetSnapshot(prof.Instance.Id).State;
                if (snapState != InstanceLifecycleState.Ready)
                {
                    loadConfirmedOrOffline = false;
                    verifyDetail = $"Instância '{prof.Instance.Name}' não atingiu estado Ready após atualização de {compKind.ToDisplayName()} ({snapState}).";
                    break;
                }

                var states = await QueryStatesAsync(installation, prof, token).ConfigureAwait(false);
                if (!states.TryGetValue(expectedKey, out var reported))
                {
                    loadConfirmedOrOffline = false;
                    verifyDetail = $"{compKind.ToDisplayName()} sem confirmação RCON na instância '{prof.Instance.Name}' (não listado).";
                    break;
                }

                // Strictly reject LOADING as LOADED.
                if (reported.State != PluginServerLoadState.ConfirmedLoaded)
                {
                    loadConfirmedOrOffline = false;
                    verifyDetail = reported.State == PluginServerLoadState.Loading
                        ? $"{compKind.ToDisplayName()} permaneceu em LOADING sem confirmação LOADED ({reported.Detail})."
                        : $"{compKind.ToDisplayName()} falhou validação RCON ({reported.State}: {reported.Detail}).";
                    break;
                }

                verifyDetail = $"{compKind.ToDisplayName()} {targetVersion} confirmado LOADED via RCON.";
            }
        }

        if (loadConfirmedOrOffline)
        {
            var meta = CloneMeta(record.ExtraMetadata);
            meta.Remove("pendingSnapshotDir");
            meta.Remove("pendingTargetVersion");
            meta.Remove("pendingFromVersion");

            var okRec = record with
            {
                InstalledVersion = targetVersion,
                LatestAvailableVersion = targetVersion,
                CompatibilityState = ComponentCompatibilityState.Compatible,
                CompatibilityDetail = verifyDetail,
                State = ComponentUpdateState.UpToDate,
                UpdatePending = false,
                LastCheckUtc = now,
                NextCheckUtc = now + TimeSpan.FromMinutes(ComponentUpdateStore.NormalizeInterval(compKind, record.CheckIntervalMinutes)),
                LastUpdateUtc = now,
                LastResultSummary = verifyDetail,
                FailureCount = 0,
                BackoffUntilUtc = null,
                RecoveryState = null,
                ExtraMetadata = meta
            };

            await SaveRecordAsync(
                doc,
                okRec,
                new ComponentUpdateHistoryEntry(
                    Guid.NewGuid().ToString("N")[..12],
                    compKind,
                    baseKey,
                    "Atualização",
                    ComponentUpdateState.UpToDate,
                    previousVersion,
                    targetVersion,
                    now,
                    true,
                    verifyDetail,
                    RollbackTriggered: false,
                    BackupReference: backupRef),
                token).ConfigureAwait(false);

            return new MaintenanceHandlerResult(true, verifyDetail, BackupReference: backupRef);
        }

        // Validation failed -> stop affected instances, execute deterministic SHA-256 rollback, quarantine version & alert WITHOUT restart loop.
        foreach (var prof in activeProfiles)
        {
            try { await lifecycle.StopAsync(prof.Instance.Id, CancellationToken.None).ConfigureAwait(false); } catch { }
        }

        var (rollbackOk, rollbackSummary) = await frameworkManager.RestoreVerifiableSnapshotAsync(installation, snapshot, CancellationToken.None).ConfigureAwait(false);

        if (rollbackOk && previouslyActiveInstanceIds.Count > 0)
        {
            var all = resolveProfiles();
            foreach (string id in previouslyActiveInstanceIds)
            {
                var p = all.FirstOrDefault(x => x.Instance.Id == id);
                if (p is null) continue;
                try
                {
                    await lifecycle.StartAsync(p, CancellationToken.None).ConfigureAwait(false);
                    await WaitForReadyOrStoppedAsync(p.Instance.Id, TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
        }

        var rMeta = CloneMeta(record.ExtraMetadata);
        rMeta.Remove("pendingSnapshotDir");
        rMeta.Remove("pendingTargetVersion");
        rMeta.Remove("pendingFromVersion");
        AddQuarantineVersion(rMeta, targetVersion);

        int failures = record.FailureCount + 1;
        var nextState = rollbackOk ? ComponentUpdateState.Restored : ComponentUpdateState.Failed;
        string summary = rollbackOk
            ? $"{verifyDetail} Rollback concluído: {rollbackSummary}"
            : $"{verifyDetail} Rollback falhou: {rollbackSummary}";

        var rolledRec = record with
        {
            InstalledVersion = rollbackOk ? previousVersion : targetVersion,
            LatestAvailableVersion = targetVersion,
            CompatibilityState = ComponentCompatibilityState.Incompatible,
            CompatibilityDetail = summary,
            State = nextState,
            UpdatePending = false,
            LastUpdateUtc = now,
            LastCheckUtc = now,
            FailureCount = failures,
            BackoffUntilUtc = now + Cs2AndSteamCmdUpdateService.ComputeBackoff(failures),
            NextCheckUtc = now + Cs2AndSteamCmdUpdateService.ComputeBackoff(failures),
            LastResultSummary = summary,
            RecoveryState = rollbackOk ? $"Revertido para {previousVersion ?? "anterior"}; {targetVersion} em quarentena." : "Falha crítica de rollback; recuperação manual necessária.",
            ExtraMetadata = rMeta
        };

        await SaveRecordAndAlertAsync(doc, rolledRec, summary, now, CancellationToken.None, new ComponentUpdateHistoryEntry(
            Guid.NewGuid().ToString("N")[..12],
            compKind,
            baseKey,
            "Rollback",
            nextState,
            targetVersion,
            previousVersion,
            now,
            false,
            summary,
            RollbackTriggered: true,
            BackupReference: backupRef)).ConfigureAwait(false);

        return new MaintenanceHandlerResult(
            false,
            summary,
            ShouldQuarantine: true,
            RollbackSucceeded: rollbackOk,
            RollbackDetail: rollbackSummary,
            BackupReference: backupRef,
            RequiresRecovery: !rollbackOk);
    }

    private async Task WaitForReadyOrStoppedAsync(string instanceId, TimeSpan timeout, CancellationToken token)
    {
        var start = DateTimeOffset.UtcNow;
        while (DateTimeOffset.UtcNow - start < timeout && !token.IsCancellationRequested)
        {
            var st = lifecycle.GetSnapshot(instanceId).State;
            if (st is InstanceLifecycleState.Ready or InstanceLifecycleState.Stopped or InstanceLifecycleState.Failed or InstanceLifecycleState.ExternalConflict)
                return;
            await Task.Delay(TimeSpan.FromMilliseconds(50), timeProvider, token).ConfigureAwait(false);
        }
    }

    private async Task<Dictionary<string, (PluginServerLoadState State, string Detail)>> QueryStatesAsync(
        Installation installation,
        InstanceLaunchProfile prof,
        CancellationToken token)
    {
        if (customRconQuery is not null)
            return await customRconQuery(installation, prof, token).ConfigureAwait(false);

        if (rconService is null)
            return new Dictionary<string, (PluginServerLoadState, string)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var metaVer = await rconService.SendCommandAsync(prof.Instance.Id, prof.Instance.Port, "meta version", token).ConfigureAwait(false);
            var metaList = await rconService.SendCommandAsync(prof.Instance.Id, prof.Instance.Port, "meta list", token).ConfigureAwait(false);
            var cssList = await rconService.SendCommandAsync(prof.Instance.Id, prof.Instance.Port, "css_plugins list", token).ConfigureAwait(false);
            return PluginManagerService.ParseServerLoadStates(metaVer, metaList, cssList);
        }
        catch
        {
            return new Dictionary<string, (PluginServerLoadState, string)>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task<ComponentUpdateRecord> PersistCheckErrorAsync(
        Installation installation,
        FrameworkKind kind,
        string errorMessage,
        CancellationToken token)
    {
        var now = timeProvider.GetUtcNow();
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var existing = FindOrCreate(doc, kind.ToComponentKind(), baseKey, basePhysical, now);
        return await PersistOperationFailureAsync(doc, existing, errorMessage, ComponentUpdateState.Failed, now, token, action: "Verificação").ConfigureAwait(false);
    }

    private async Task<ComponentUpdateRecord> PersistOperationFailureAsync(
        ComponentUpdateStoreDocument doc,
        ComponentUpdateRecord existing,
        string errorMessage,
        ComponentUpdateState failureState,
        DateTimeOffset now,
        CancellationToken token,
        string action = "Atualização")
    {
        int failures = existing.FailureCount + 1;
        var backoff = Cs2AndSteamCmdUpdateService.ComputeBackoff(failures);
        var updated = existing with
        {
            State = failureState,
            UpdatePending = false,
            LastCheckUtc = now,
            BackoffUntilUtc = now + backoff,
            NextCheckUtc = now + backoff,
            FailureCount = failures,
            LastResultSummary = errorMessage
        };
        await SaveRecordAsync(
            doc,
            updated,
            new ComponentUpdateHistoryEntry(
                Guid.NewGuid().ToString("N")[..12],
                existing.ComponentKind,
                existing.BaseCanonicalKey,
                action,
                failureState,
                existing.InstalledVersion,
                existing.LatestAvailableVersion,
                now,
                false,
                errorMessage),
            token).ConfigureAwait(false);
        return updated;
    }

    private async Task UpdateStateOnlyAsync(
        ComponentUpdateStoreDocument doc,
        ComponentUpdateRecord existing,
        ComponentUpdateState state,
        string summary,
        CancellationToken token)
    {
        var updated = existing with { State = state, LastResultSummary = summary };
        await SaveRecordAsync(doc, updated, null, token).ConfigureAwait(false);
    }

    private async Task SaveRecordAsync(
        ComponentUpdateStoreDocument doc,
        ComponentUpdateRecord record,
        ComponentUpdateHistoryEntry? entry,
        CancellationToken token)
    {
        var comps = doc.Components
            .Where(c => !string.Equals(c.BaseCanonicalKey, record.BaseCanonicalKey, StringComparison.OrdinalIgnoreCase) || c.ComponentKind != record.ComponentKind)
            .Append(record)
            .ToArray();
        var hist = entry is null ? doc.RecentHistory : doc.RecentHistory.Append(entry).ToArray();
        await store.SaveAsync(profileDirectory, doc with { Components = comps, RecentHistory = hist }, token).ConfigureAwait(false);
    }

    private async Task SaveRecordAndAlertAsync(
        ComponentUpdateStoreDocument doc,
        ComponentUpdateRecord record,
        string alertMessage,
        DateTimeOffset now,
        CancellationToken token,
        ComponentUpdateHistoryEntry? entry = null)
    {
        var bs = new Dictionary<string, BaseUpdateSettings>(doc.BaseSettings, StringComparer.OrdinalIgnoreCase)
        {
            [record.BaseCanonicalKey] = (doc.BaseSettings.TryGetValue(record.BaseCanonicalKey, out var cur) ? cur : new BaseUpdateSettings(record.BaseCanonicalKey)) with
            {
                HasPriorityAlert = true,
                PriorityAlertMessage = alertMessage,
                PriorityAlertUtc = now
            }
        };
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

    private static ComponentUpdateRecord FindOrCreate(
        ComponentUpdateStoreDocument doc,
        ManagedComponentKind kind,
        string baseKey,
        string basePhysical,
        DateTimeOffset now) =>
        doc.Components.FirstOrDefault(c =>
            string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) &&
            c.ComponentKind == kind)
        ?? ComponentUpdateRecord.CreateInitial(kind, baseKey, basePhysical, now);

    private static Dictionary<string, string> CloneMeta(IReadOnlyDictionary<string, string>? existing) =>
        existing is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(existing, StringComparer.OrdinalIgnoreCase);

    private static bool IsVersionQuarantined(ComponentUpdateRecord record, string version)
    {
        if (record.ExtraMetadata is null || !record.ExtraMetadata.TryGetValue("quarantinedVersions", out var raw) || string.IsNullOrWhiteSpace(raw))
            return false;
        return raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(version, StringComparer.OrdinalIgnoreCase);
    }

    private static void AddQuarantineVersion(Dictionary<string, string> meta, string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return;
        var list = meta.TryGetValue("quarantinedVersions", out var raw)
            ? raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : [];
        if (!list.Contains(version, StringComparer.OrdinalIgnoreCase))
            list.Add(version);
        meta["quarantinedVersions"] = string.Join(';', list);
    }

    private sealed class StandardFrameworkAdapter(FrameworkAutoUpdateService owner, FrameworkKind kind) : IFrameworkUpdateAdapter
    {
        public FrameworkKind FrameworkKind => kind;
        public ManagedComponentKind ComponentKind => kind.ToComponentKind();

        public async Task<ComponentUpdateRecord> CheckAsync(
            Installation installation,
            IReadOnlyDictionary<FrameworkKind, FrameworkReleaseInfo>? sharedReleases = null,
            CancellationToken token = default)
        {
            var now = owner.timeProvider.GetUtcNow();
            var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(installation);
            var doc = await owner.store.LoadAsync(owner.profileDirectory, token).ConfigureAwait(false);
            var existing = FindOrCreate(doc, ComponentKind, baseKey, basePhysical, now);

            IReadOnlyDictionary<FrameworkKind, FrameworkReleaseInfo> releases;
            try
            {
                releases = sharedReleases ?? await owner.frameworkManager.FetchLatestReleasesAsync(installation, includePrereleases: false, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                return await owner.PersistOperationFailureAsync(doc, existing, ex.Message, ComponentUpdateState.Failed, now, token, action: "Verificação").ConfigureAwait(false);
            }

            var statuses = await owner.frameworkManager.InspectAsync(installation, releases, token).ConfigureAwait(false);
            var target = statuses.First(s => s.Kind == kind);
            releases.TryGetValue(kind, out var candidate);
            releases.TryGetValue(FrameworkKind.MetamodSource, out var mmRelease);

            var compat = DependencyCompatibilityEvaluator.EvaluateFramework(kind, installation, statuses, candidate, mmRelease);
            var interval = TimeSpan.FromMinutes(ComponentUpdateStore.NormalizeInterval(ComponentKind, existing.CheckIntervalMinutes));

            string? latestVersion = candidate?.Version;
            bool installed = target.IsInstalled;
            bool isNewer = installed && candidate is not null &&
                           DependencyCompatibilityEvaluator.IsNewerVersion(target.InstalledVersion, candidate.Version);

            if (existing.Policy == ComponentUpdatePolicy.Pinned && !string.IsNullOrWhiteSpace(existing.PinnedVersion))
            {
                isNewer = installed &&
                          DependencyCompatibilityEvaluator.CompareVersions(target.InstalledVersion, existing.PinnedVersion) != 0;
                latestVersion = existing.PinnedVersion;
            }

            ComponentUpdateState nextState;
            if (!installed)
            {
                nextState = compat.State == ComponentCompatibilityState.DependencyMissing
                    ? ComponentUpdateState.Incompatible
                    : ComponentUpdateState.Unknown;
            }
            else if (compat.State is ComponentCompatibilityState.Incompatible or ComponentCompatibilityState.DependencyMissing)
            {
                nextState = ComponentUpdateState.Incompatible;
            }
            else if (existing.Policy == ComponentUpdatePolicy.Pinned && !isNewer)
            {
                nextState = ComponentUpdateState.UpToDate;
            }
            else
            {
                nextState = isNewer ? ComponentUpdateState.UpdateAvailable : ComponentUpdateState.UpToDate;
            }

            string summary = !installed
                ? $"{ComponentKind.ToDisplayName()} não instalado nesta base ({compat.Detail})."
                : nextState == ComponentUpdateState.Incompatible
                    ? compat.Detail
                    : isNewer
                        ? $"Nova versão compatível disponível: {target.InstalledVersion ?? "?"} -> {latestVersion}."
                        : $"{ComponentKind.ToDisplayName()} atualizado ({target.InstalledVersion ?? "desconhecida"}).";

            var meta = CloneMeta(existing.ExtraMetadata);
            if (kind == FrameworkKind.CounterStrikeSharp)
                meta["cssRuntimeVariant"] = (candidate?.RuntimeVariant ?? owner.frameworkManager.DetectCssRuntimeVariant(installation)).ToString();
            if (candidate?.PluginApiVersion is int pApi)
                meta["pluginApiVersion"] = pApi.ToString();

            var updated = existing with
            {
                BasePhysicalPath = basePhysical,
                InstalledVersion = installed ? target.InstalledVersion : null,
                LatestAvailableVersion = latestVersion,
                CompatibilityState = compat.State,
                CompatibilityDetail = compat.Detail,
                State = nextState,
                UpdatePending = isNewer && nextState == ComponentUpdateState.UpdateAvailable,
                LastCheckUtc = now,
                NextCheckUtc = now + interval,
                LastResultSummary = summary,
                FailureCount = 0,
                BackoffUntilUtc = null,
                ExtraMetadata = meta
            };

            await owner.SaveRecordAsync(
                doc,
                updated,
                new ComponentUpdateHistoryEntry(
                    Guid.NewGuid().ToString("N")[..12],
                    ComponentKind,
                    baseKey,
                    "Verificação",
                    nextState,
                    target.InstalledVersion,
                    latestVersion,
                    now,
                    true,
                    summary),
                token).ConfigureAwait(false);

            return updated;
        }

        public Task<MaintenanceHandlerResult> ApplyAsync(
            Installation installation,
            MaintenanceExecutionContext ctx,
            bool deferRestartToBatch = false,
            IProgress<string>? progress = null,
            CancellationToken token = default) =>
            owner.ExecuteFrameworkUpdateCoreAsync(installation, kind, ctx, deferRestartToBatch, progress, token);
    }
}
