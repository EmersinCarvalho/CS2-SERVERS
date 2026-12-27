using System.Text.RegularExpressions;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Updates;

public delegate Task<Cs2RemoteBuildCheckResult> QueryValveBuildDelegate(Installation installation, CancellationToken token);

public sealed record Cs2RemoteBuildCheckResult(
    bool Succeeded,
    string? RemoteBuildId,
    string Message);

public sealed record Cs2PostUpdateValidationResult(
    bool Compatible,
    bool GameInfoRepaired,
    ComponentCompatibilityState CompatibilityState,
    string Summary,
    bool RequiresRecovery);

public sealed partial class Cs2AndSteamCmdUpdateService
{
    [GeneratedRegex(@"""public""\s*\{[^{}]*""buildid""\s*""([1-9][0-9]*)""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex PublicBuildIdRegex();

    private readonly string profileDirectory;
    private readonly Func<Installation?> resolveInstallation;
    private readonly Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles;
    private readonly InstanceLifecycleManager lifecycle;
    private readonly ComponentUpdateStore store;
    private readonly FrameworkManagerService frameworkService;
    private readonly MaintenanceOrchestratorService? orchestrator;
    private readonly BackupService? backupService;
    private readonly RconService? rconService;
    private readonly QueryValveBuildDelegate queryRemoteBuild;
    private readonly Func<Installation, InstanceLaunchProfile, CancellationToken, Task<Dictionary<string, (PluginServerLoadState State, string Detail)>>>? customRconExtensionQuery;
    private readonly TimeProvider timeProvider;

    public Cs2AndSteamCmdUpdateService(
        string profileDirectory,
        Func<Installation?> resolveInstallation,
        Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles,
        InstanceLifecycleManager lifecycle,
        ComponentUpdateStore store,
        FrameworkManagerService frameworkService,
        MaintenanceOrchestratorService? orchestrator = null,
        BackupService? backupService = null,
        RconService? rconService = null,
        QueryValveBuildDelegate? queryRemoteBuild = null,
        Func<Installation, InstanceLaunchProfile, CancellationToken, Task<Dictionary<string, (PluginServerLoadState State, string Detail)>>>? customRconExtensionQuery = null,
        TimeProvider? timeProvider = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        this.resolveInstallation = resolveInstallation;
        this.resolveProfiles = resolveProfiles;
        this.lifecycle = lifecycle;
        this.store = store;
        this.frameworkService = frameworkService;
        this.orchestrator = orchestrator;
        this.backupService = backupService;
        this.rconService = rconService;
        this.queryRemoteBuild = queryRemoteBuild ?? DefaultQueryValveBuildAsync;
        this.customRconExtensionQuery = customRconExtensionQuery;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static bool CanPinComponent(ManagedComponentKind kind) => kind.SupportsPinning();

    public async Task<ComponentUpdateRecord> CheckCs2BaseAsync(
        Installation installation,
        CancellationToken token = default)
    {
        var now = timeProvider.GetUtcNow();
        var (baseKey, basePhysical) = ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var existing = FindOrCreate(doc, ManagedComponentKind.Cs2Base, baseKey, basePhysical, now);

        var inspect = await installation.InspectAsync(token).ConfigureAwait(false);
        string? localVersion = inspect.IsBaseVerified ? inspect.BuildId : inspect.BuildId is not null ? $"{inspect.BuildId} (não validada)" : null;

        if (!inspect.SteamCmdPresent)
        {
            return await PersistCheckFailureAsync(
                doc,
                existing with { InstalledVersion = localVersion },
                "SteamCMD ausente; não foi possível consultar a build oficial da Valve.",
                ComponentCompatibilityState.DependencyMissing,
                now,
                token).ConfigureAwait(false);
        }

        Cs2RemoteBuildCheckResult remote;
        try
        {
            remote = await queryRemoteBuild(installation, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            return await PersistCheckFailureAsync(
                doc,
                existing with { InstalledVersion = localVersion },
                $"Falha ao consultar build Valve via SteamCMD ({ex.Message}).",
                ComponentCompatibilityState.Unknown,
                now,
                token).ConfigureAwait(false);
        }

        if (!remote.Succeeded || string.IsNullOrWhiteSpace(remote.RemoteBuildId))
        {
            return await PersistCheckFailureAsync(
                doc,
                existing with { InstalledVersion = localVersion },
                string.IsNullOrWhiteSpace(remote.Message)
                    ? "BuildId remoto do AppID 730 indisponível."
                    : remote.Message,
                ComponentCompatibilityState.Unknown,
                now,
                token).ConfigureAwait(false);
        }

        string remoteBuild = remote.RemoteBuildId.Trim();
        bool matchesVerifiedLocal = inspect.IsBaseVerified && string.Equals(remoteBuild, inspect.BuildId, StringComparison.Ordinal);
        bool updateAvailable = !matchesVerifiedLocal;

        var interval = TimeSpan.FromMinutes(ComponentUpdateStore.NormalizeInterval(ManagedComponentKind.Cs2Base, existing.CheckIntervalMinutes));
        var nextState = updateAvailable ? ComponentUpdateState.UpdateAvailable : ComponentUpdateState.UpToDate;
        string summary = updateAvailable
            ? (inspect.IsBaseVerified
                ? $"Nova build Valve disponível: local {inspect.BuildId} -> remoto {remoteBuild}."
                : $"Base CS2 incompleta ou desatualizada (remoto {remoteBuild}).")
            : $"Base CS2 atualizada na build oficial {remoteBuild}.";

        var meta = CloneMeta(existing.ExtraMetadata);
        meta["steamAppId"] = "730";
        meta["manifestValid"] = inspect.ManifestValid ? "true" : "false";
        meta["executablePresent"] = inspect.Cs2ExecutablePresent ? "true" : "false";
        meta["freeBytes"] = inspect.AvailableFreeBytes.ToString();

        var updated = existing with
        {
            BasePhysicalPath = basePhysical,
            InstalledVersion = localVersion,
            LatestAvailableVersion = remoteBuild,
            CompatibilityState = ComponentCompatibilityState.Compatible,
            CompatibilityDetail = "Build consultada na fonte oficial da Valve sem alterar ficheiros locais.",
            State = nextState,
            UpdatePending = updateAvailable,
            LastCheckUtc = now,
            NextCheckUtc = now + interval,
            LastResultSummary = summary,
            FailureCount = 0,
            BackoffUntilUtc = null,
            ExtraMetadata = meta
        };

        await SaveRecordAndHistoryAsync(
            doc,
            updated,
            new ComponentUpdateHistoryEntry(
                Guid.NewGuid().ToString("N")[..12],
                ManagedComponentKind.Cs2Base,
                baseKey,
                "Verificação",
                nextState,
                inspect.BuildId,
                remoteBuild,
                now,
                true,
                summary),
            token).ConfigureAwait(false);

        return updated;
    }

    public async Task<ComponentUpdateRecord> CheckSteamCmdAsync(
        Installation installation,
        CancellationToken token = default)
    {
        var now = timeProvider.GetUtcNow();
        var (baseKey, basePhysical) = ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var existing = FindOrCreate(doc, ManagedComponentKind.SteamCmd, baseKey, basePhysical, now);

        string steamExe = Path.Combine(installation.SteamDirectory, "steamcmd.exe");
        bool exists = File.Exists(steamExe);
        long size = exists ? new FileInfo(steamExe).Length : 0;
        bool healthy = exists && size > 0;
        bool busy = installation.IsMaintenanceLocked() ||
                    (orchestrator?.IsBaseLockedForIncompatible(installation.BaseDirectory, MaintenanceOperationKind.SteamCmdUpdate) ?? false);

        string? installedVersion = healthy
            ? File.GetLastWriteTimeUtc(steamExe).ToString("yyyyMMdd-HHmm")
            : null;

        var nextState = busy
            ? ComponentUpdateState.WaitingForMaintenance
            : healthy
                ? ComponentUpdateState.UpToDate
                : ComponentUpdateState.UpdateAvailable;

        string summary = busy
            ? "SteamCMD em utilização por outra operação de manutenção."
            : healthy
                ? $"SteamCMD presente e íntegro ({size / 1024} KiB)."
                : "SteamCMD ausente ou corrompido; requer preparação pela fonte oficial da Valve.";

        var interval = TimeSpan.FromMinutes(ComponentUpdateStore.NormalizeInterval(ManagedComponentKind.SteamCmd, existing.CheckIntervalMinutes));
        var meta = CloneMeta(existing.ExtraMetadata);
        meta["steamCmdPath"] = steamExe;
        meta["sizeBytes"] = size.ToString();
        meta["busy"] = busy ? "true" : "false";

        var updated = existing with
        {
            BasePhysicalPath = basePhysical,
            InstalledVersion = installedVersion,
            LatestAvailableVersion = healthy ? installedVersion : "Oficial Valve",
            CompatibilityState = healthy ? ComponentCompatibilityState.Compatible : ComponentCompatibilityState.Warning,
            CompatibilityDetail = busy ? "Bloqueado enquanto outra manutenção usa o SteamCMD." : "Fonte oficial Valve SteamCDN.",
            State = nextState,
            UpdatePending = !healthy,
            LastCheckUtc = now,
            NextCheckUtc = now + interval,
            LastResultSummary = summary,
            FailureCount = 0,
            BackoffUntilUtc = null,
            ExtraMetadata = meta
        };

        await SaveRecordAndHistoryAsync(
            doc,
            updated,
            new ComponentUpdateHistoryEntry(
                Guid.NewGuid().ToString("N")[..12],
                ManagedComponentKind.SteamCmd,
                baseKey,
                "Verificação",
                nextState,
                installedVersion,
                updated.LatestAvailableVersion,
                now,
                true,
                summary),
            token).ConfigureAwait(false);

        return updated;
    }

    public async Task<MaintenanceHandlerResult> ApplySteamCmdUpdateAsync(
        Installation installation,
        MaintenanceOperationOrigin origin,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        if (orchestrator is not null)
        {
            var affected = GetAffectedProfileIds();
            return await orchestrator.ExecuteCoordinatedActionAsync(
                new MaintenanceOperationRequest(
                    MaintenanceOperationKind.SteamCmdUpdate,
                    origin,
                    "Atualização oficial SteamCMD",
                    installation.BaseDirectory,
                    affected,
                    ForceAuthorization: origin == MaintenanceOperationOrigin.Manual),
                async (_, ctx, ct) =>
                {
                    var res = await ExecuteSteamCmdUpdateCoreAsync(installation, ctx, progress, ct).ConfigureAwait(false);
                    return (res, res);
                },
                token).ConfigureAwait(false);
        }

        await using var ctx = CreateStandaloneContext(installation);
        return await ExecuteSteamCmdUpdateCoreAsync(installation, ctx, progress, token).ConfigureAwait(false);
    }

    public async Task<MaintenanceHandlerResult> ExecuteSteamCmdUpdateCoreAsync(
        Installation installation,
        MaintenanceExecutionContext ctx,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        var now = timeProvider.GetUtcNow();
        var (baseKey, basePhysical) = ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var existing = FindOrCreate(doc, ManagedComponentKind.SteamCmd, baseKey, basePhysical, now);

        if (installation.IsMaintenanceLocked())
        {
            const string busyMsg = "SteamCMD bloqueado porque outra operação já detém o lock de manutenção.";
            await UpdateTransientStateAsync(doc, existing, ComponentUpdateState.WaitingForMaintenance, busyMsg, token).ConfigureAwait(false);
            return new MaintenanceHandlerResult(false, busyMsg);
        }

        await UpdateTransientStateAsync(doc, existing, ComponentUpdateState.Updating, "A verificar e atualizar SteamCMD pela fonte oficial…", token).ConfigureAwait(false);

        try
        {
            await ctx.ReportStateAsync(MaintenanceOperationState.Applying, "A atualizar SteamCMD", null, "Auto-atualização oficial Valve", token).ConfigureAwait(false);
            using var physical = await ctx.AcquirePhysicalLockAsync(token).ConfigureAwait(false);
            var installRes = await installation.SelfUpdateSteamCmdAsync(progress, token, acquireMaintenanceLock: false).ConfigureAwait(false);
            if (!string.Equals(installRes.Status, "Concluída", StringComparison.Ordinal))
            {
                var failed = await PersistOperationFailureAsync(
                    doc, existing, installRes.Message, now, token).ConfigureAwait(false);
                return new MaintenanceHandlerResult(false, failed.LastResultSummary ?? installRes.Message);
            }

            string steamExe = Path.Combine(installation.SteamDirectory, "steamcmd.exe");
            string ver = File.Exists(steamExe) ? File.GetLastWriteTimeUtc(steamExe).ToString("yyyyMMdd-HHmm") : "Oficial Valve";
            var completed = existing with
            {
                InstalledVersion = ver,
                LatestAvailableVersion = ver,
                CompatibilityState = ComponentCompatibilityState.Compatible,
                CompatibilityDetail = "SteamCMD verificado e íntegro.",
                State = ComponentUpdateState.UpToDate,
                UpdatePending = false,
                LastCheckUtc = now,
                NextCheckUtc = now + TimeSpan.FromMinutes(ComponentUpdateStore.NormalizeInterval(ManagedComponentKind.SteamCmd, existing.CheckIntervalMinutes)),
                LastUpdateUtc = now,
                LastResultSummary = installRes.Message,
                FailureCount = 0,
                BackoffUntilUtc = null,
                RecoveryState = null
            };
            await SaveRecordAndHistoryAsync(
                doc,
                completed,
                new ComponentUpdateHistoryEntry(
                    Guid.NewGuid().ToString("N")[..12],
                    ManagedComponentKind.SteamCmd,
                    baseKey,
                    "Atualização",
                    ComponentUpdateState.UpToDate,
                    existing.InstalledVersion,
                    ver,
                    now,
                    true,
                    installRes.Message),
                token).ConfigureAwait(false);

            return new MaintenanceHandlerResult(true, installRes.Message);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await UpdateTransientStateAsync(doc, existing, ComponentUpdateState.Unknown, "Atualização do SteamCMD cancelada.", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            var failed = await PersistOperationFailureAsync(doc, existing, ex.Message, now, CancellationToken.None).ConfigureAwait(false);
            return new MaintenanceHandlerResult(false, failed.LastResultSummary ?? ex.Message);
        }
    }

    public async Task<MaintenanceHandlerResult> ApplyCs2BaseUpdateAsync(
        Installation installation,
        MaintenanceOperationOrigin origin,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        if (orchestrator is not null)
        {
            var affected = GetAffectedProfileIds();
            return await orchestrator.ExecuteCoordinatedActionAsync(
                new MaintenanceOperationRequest(
                    MaintenanceOperationKind.Cs2BaseUpdate,
                    origin,
                    "Atualização coordenada da Base CS2",
                    installation.BaseDirectory,
                    affected,
                    ForceAuthorization: origin == MaintenanceOperationOrigin.Manual),
                async (_, ctx, ct) =>
                {
                    var applyRes = await ExecuteCs2BaseUpdateCoreAsync(installation, ctx, progress, ct).ConfigureAwait(false);
                    if (!applyRes.Succeeded)
                        return (applyRes, applyRes);

                    // Restart previously active instances once, then validate inside active logical lease.
                    if (ctx.PreviouslyActiveInstanceIds.Count > 0)
                    {
                        await ctx.ReportStateAsync(MaintenanceOperationState.RestartingServers, "A reiniciar instâncias após atualização da Base CS2", null, null, CancellationToken.None).ConfigureAwait(false);
                        var allProfiles = resolveProfiles();
                        foreach (string id in ctx.PreviouslyActiveInstanceIds)
                        {
                            var prof = allProfiles.FirstOrDefault(p => p.Instance.Id == id);
                            if (prof is null) continue;
                            try { await lifecycle.StartAsync(prof, CancellationToken.None).ConfigureAwait(false); } catch { }
                        }
                    }

                    await ctx.ReportStateAsync(MaintenanceOperationState.Validating, "A validar compatibilidade pós-atualização da Base CS2", null, null, CancellationToken.None).ConfigureAwait(false);
                    var validation = await ValidatePostCs2BaseUpdateAsync(installation, CancellationToken.None).ConfigureAwait(false);
                    var finalOutcome = validation.Compatible
                        ? applyRes with { Summary = $"{applyRes.Summary} {validation.Summary}" }
                        : new MaintenanceHandlerResult(
                            false,
                            validation.Summary,
                            BackupReference: applyRes.BackupReference,
                            RequiresRecovery: validation.RequiresRecovery);
                    return (finalOutcome, finalOutcome);
                },
                token).ConfigureAwait(false);
        }

        await using var ctx = CreateStandaloneContext(installation);
        var res = await ExecuteCs2BaseUpdateCoreAsync(installation, ctx, progress, token).ConfigureAwait(false);
        if (!res.Succeeded) return res;
        var val = await ValidatePostCs2BaseUpdateAsync(installation, token).ConfigureAwait(false);
        return val.Compatible
            ? res with { Summary = $"{res.Summary} {val.Summary}" }
            : new MaintenanceHandlerResult(false, val.Summary, BackupReference: res.BackupReference, RequiresRecovery: val.RequiresRecovery);
    }

    public async Task<MaintenanceHandlerResult> ExecuteCs2BaseUpdateCoreAsync(
        Installation installation,
        MaintenanceExecutionContext ctx,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        var now = timeProvider.GetUtcNow();
        var (baseKey, basePhysical) = ResolveBaseIdentity(installation);
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var existing = FindOrCreate(doc, ManagedComponentKind.Cs2Base, baseKey, basePhysical, now);

        var preInspect = await installation.InspectAsync(token).ConfigureAwait(false);
        long requiredBytes = preInspect.IsBaseVerified ? Installation.UpdateRequiredBytes : Installation.FreshInstallRequiredBytes;
        long availableBytes = installation.FreeSpaceProvider(installation.Root);
        if (availableBytes < Math.Max(requiredBytes, MaintenanceOrchestratorService.MinimumFreeBytesRequired))
        {
            long reqGiB = (long)Math.Ceiling(requiredBytes / (1024.0 * 1024 * 1024));
            string spaceErr = $"Espaço insuficiente para atualizar a Base CS2 (necessário {reqGiB} GiB livres).";
            await PersistOperationFailureAsync(doc, existing, spaceErr, now, token).ConfigureAwait(false);
            return new MaintenanceHandlerResult(false, spaceErr);
        }

        // 1. Recovery point covering configs, extensions, rotations & automations (never cloning ~67 GiB base)
        string? backupRef = null;
        if (backupService is not null)
        {
            try
            {
                await ctx.ReportStateAsync(MaintenanceOperationState.BackingUp, "A criar ponto de recuperação pré-atualização CS2", null, "Perfis, CFGs, plugins, rotações e automatizações", token).ConfigureAwait(false);
                var recoveryPoint = await backupService.CreateRecoveryPointAsync("pre-cs2-update", BackupComponents.DefaultFull, null, token).ConfigureAwait(false);
                backupRef = recoveryPoint?.FilePath;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                string bkpErr = $"Atualização da Base CS2 cancelada antes de alterar ficheiros: falha ao criar ponto de recuperação ({ex.Message}).";
                await PersistOperationFailureAsync(doc, existing, bkpErr, now, token).ConfigureAwait(false);
                return new MaintenanceHandlerResult(false, bkpErr);
            }
        }

        bool metamodPresentBefore = Directory.Exists(Path.Combine(installation.BaseDirectory, "game", "csgo", "addons", "metamod"));

        try
        {
            await UpdateTransientStateAsync(doc, existing, ComponentUpdateState.Downloading, "A executar SteamCMD +app_update 730 validate…", token).ConfigureAwait(false);
            await ctx.ReportStateAsync(MaintenanceOperationState.Applying, "A atualizar Base CS2 via SteamCMD", null, null, token).ConfigureAwait(false);

            InstallResult installResult;
            using (await ctx.AcquirePhysicalLockAsync(token).ConfigureAwait(false))
            {
                installResult = await installation.InstallAsync(progress, token, acquireMaintenanceLock: false).ConfigureAwait(false);
            }

            if (!string.Equals(installResult.Status, "Concluída", StringComparison.Ordinal))
            {
                string failMsg = $"Atualização da Base CS2 não concluída: {installResult.Message}";
                await PersistOperationFailureAsync(doc, existing, failMsg, now, CancellationToken.None).ConfigureAwait(false);
                return new MaintenanceHandlerResult(false, failMsg, BackupReference: backupRef);
            }

            var postInspect = await installation.InspectAsync(CancellationToken.None).ConfigureAwait(false);
            if (!postInspect.IsBaseVerified)
            {
                const string invalidMsg = "Atualização terminou, mas a verificação de integridade (manifesto/executável) da Base CS2 falhou.";
                await PersistOperationFailureAsync(doc, existing, invalidMsg, now, CancellationToken.None).ConfigureAwait(false);
                return new MaintenanceHandlerResult(false, invalidMsg, BackupReference: backupRef, RequiresRecovery: true);
            }

            bool repairedGameInfo = false;
            if (metamodPresentBefore)
            {
                string gameInfoPath = Path.Combine(installation.BaseDirectory, "game", "csgo", "gameinfo.gi");
                if (File.Exists(gameInfoPath) && !FrameworkManagerService.IsGameInfoConfigured(gameInfoPath))
                {
                    FrameworkManagerService.EnsureGameInfoConfigured(gameInfoPath);
                    repairedGameInfo = FrameworkManagerService.IsGameInfoConfigured(gameInfoPath);
                }
            }

            string build = postInspect.BuildId ?? "?";
            string repairNote = repairedGameInfo ? " Entrada Metamod em gameinfo.gi reparada." : "";
            string okSummary = $"Base CS2 atualizada ({preInspect.BuildId ?? "?"} -> {build}).{repairNote}";

            var meta = CloneMeta(existing.ExtraMetadata);
            meta["gameInfoRepaired"] = repairedGameInfo ? "true" : "false";
            if (!string.IsNullOrWhiteSpace(backupRef))
                meta["lastRecoveryPoint"] = backupRef;

            var updated = existing with
            {
                InstalledVersion = build,
                LatestAvailableVersion = build,
                CompatibilityState = ComponentCompatibilityState.Compatible,
                CompatibilityDetail = repairedGameInfo ? "Base verificada e gameinfo.gi reparado para Metamod." : "Base CS2 validada pelo SteamCMD.",
                State = ComponentUpdateState.UpToDate,
                UpdatePending = false,
                LastCheckUtc = now,
                NextCheckUtc = now + TimeSpan.FromMinutes(ComponentUpdateStore.NormalizeInterval(ManagedComponentKind.Cs2Base, existing.CheckIntervalMinutes)),
                LastUpdateUtc = now,
                LastResultSummary = okSummary,
                FailureCount = 0,
                BackoffUntilUtc = null,
                RecoveryState = null,
                ExtraMetadata = meta
            };

            await SaveRecordAndHistoryAsync(
                doc,
                updated,
                new ComponentUpdateHistoryEntry(
                    Guid.NewGuid().ToString("N")[..12],
                    ManagedComponentKind.Cs2Base,
                    baseKey,
                    "Atualização",
                    ComponentUpdateState.UpToDate,
                    preInspect.BuildId,
                    build,
                    now,
                    true,
                    okSummary,
                    RollbackTriggered: false,
                    BackupReference: backupRef),
                CancellationToken.None).ConfigureAwait(false);

            return new MaintenanceHandlerResult(true, okSummary, BackupReference: backupRef);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await UpdateTransientStateAsync(doc, existing, ComponentUpdateState.Unknown, "Atualização da Base CS2 cancelada pelo utilizador.", CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            await PersistOperationFailureAsync(doc, existing, ex.Message, now, CancellationToken.None).ConfigureAwait(false);
            return new MaintenanceHandlerResult(false, ex.Message, BackupReference: backupRef);
        }
    }

    public async Task<Cs2PostUpdateValidationResult> ValidatePostCs2BaseUpdateAsync(
        Installation installation,
        CancellationToken token = default)
    {
        var now = timeProvider.GetUtcNow();
        var (baseKey, basePhysical) = ResolveBaseIdentity(installation);
        string csgoDir = Path.Combine(installation.BaseDirectory, "game", "csgo");
        string addonsDir = Path.Combine(csgoDir, "addons");
        bool mmOnDisk = Directory.Exists(Path.Combine(addonsDir, "metamod"));
        bool repaired = false;

        if (mmOnDisk)
        {
            string gameInfo = Path.Combine(csgoDir, "gameinfo.gi");
            if (File.Exists(gameInfo) && !FrameworkManagerService.IsGameInfoConfigured(gameInfo))
            {
                FrameworkManagerService.EnsureGameInfoConfigured(gameInfo);
                repaired = FrameworkManagerService.IsGameInfoConfigured(gameInfo);
            }
        }

        // Check active instances running against this installation via RCON if frameworks are present
        var running = resolveProfiles()
            .Where(p => lifecycle.GetSnapshot(p.Instance.Id).State is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.StartRequested)
            .ToArray();

        if (mmOnDisk && running.Length > 0 && (customRconExtensionQuery is not null || rconService is not null))
        {
            foreach (var prof in running)
            {
                var states = await QueryExtensionStatesAsync(installation, prof, token).ConfigureAwait(false);
                if (states.Count == 0)
                    continue;

                var mmBroken = states.TryGetValue("metamod:source", out var mmState) && mmState.State == PluginServerLoadState.FailedToLoad;
                var cssBroken = states.TryGetValue("counterstrikesharp", out var cssState) && cssState.State == PluginServerLoadState.FailedToLoad;
                var cssLoading = states.TryGetValue("counterstrikesharp", out var cssLoad) && cssLoad.State == PluginServerLoadState.Loading;

                if (mmBroken || cssBroken || cssLoading)
                {
                    string reason = mmBroken
                        ? $"Incompatibilidade detetada após atualização CS2: Metamod:Source falhou ao carregar ({mmState.Detail})."
                        : cssBroken
                            ? $"Incompatibilidade detetada após atualização CS2: CounterStrikeSharp falhou ao carregar ({cssState.Detail})."
                            : "CounterStrikeSharp ainda em carregamento (LOADING) sem confirmação LOADED após atualização da Base CS2.";

                    await MarkPostUpdateIncompatibilityAsync(baseKey, basePhysical, reason, mmBroken ? ManagedComponentKind.MetamodSource : ManagedComponentKind.CounterStrikeSharp, now, token).ConfigureAwait(false);
                    return new Cs2PostUpdateValidationResult(
                        Compatible: false,
                        GameInfoRepaired: repaired,
                        CompatibilityState: ComponentCompatibilityState.Incompatible,
                        Summary: reason,
                        RequiresRecovery: true);
                }
            }
        }

        return new Cs2PostUpdateValidationResult(
            Compatible: true,
            GameInfoRepaired: repaired,
            CompatibilityState: ComponentCompatibilityState.Compatible,
            Summary: mmOnDisk ? "Compatibilidade de frameworks validada após atualização da Base CS2." : "Base CS2 validada.",
            RequiresRecovery: false);
    }

    private async Task<Dictionary<string, (PluginServerLoadState State, string Detail)>> QueryExtensionStatesAsync(
        Installation installation,
        InstanceLaunchProfile prof,
        CancellationToken token)
    {
        if (customRconExtensionQuery is not null)
            return await customRconExtensionQuery(installation, prof, token).ConfigureAwait(false);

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

    private async Task MarkPostUpdateIncompatibilityAsync(
        string baseKey,
        string basePhysical,
        string reason,
        ManagedComponentKind affectedFramework,
        DateTimeOffset now,
        CancellationToken token)
    {
        var doc = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
        var cs2 = FindOrCreate(doc, ManagedComponentKind.Cs2Base, baseKey, basePhysical, now) with
        {
            State = ComponentUpdateState.Incompatible,
            CompatibilityState = ComponentCompatibilityState.Incompatible,
            CompatibilityDetail = reason,
            LastResultSummary = reason,
            RecoveryState = "Alerta prioritário: aguarda atualização compatível dos frameworks.",
            LastCheckUtc = now
        };
        var fw = FindOrCreate(doc, affectedFramework, baseKey, basePhysical, now) with
        {
            State = ComponentUpdateState.Incompatible,
            CompatibilityState = ComponentCompatibilityState.Incompatible,
            CompatibilityDetail = reason,
            LastResultSummary = reason,
            RecoveryState = "Requer versão compatível com a build atual do CS2.",
            LastCheckUtc = now
        };

        var baseSettings = new Dictionary<string, BaseUpdateSettings>(doc.BaseSettings, StringComparer.OrdinalIgnoreCase)
        {
            [baseKey] = (doc.BaseSettings.TryGetValue(baseKey, out var bs) ? bs : new BaseUpdateSettings(baseKey)) with
            {
                HasPriorityAlert = true,
                PriorityAlertMessage = reason,
                PriorityAlertUtc = now
            }
        };

        var comps = doc.Components
            .Where(c => !string.Equals(c.BaseCanonicalKey, baseKey, StringComparison.OrdinalIgnoreCase) ||
                        (c.ComponentKind != ManagedComponentKind.Cs2Base && c.ComponentKind != affectedFramework))
            .Concat([cs2, fw])
            .ToArray();

        var hist = doc.RecentHistory.Append(new ComponentUpdateHistoryEntry(
            Guid.NewGuid().ToString("N")[..12],
            ManagedComponentKind.Cs2Base,
            baseKey,
            "Validação pós-atualização",
            ComponentUpdateState.Incompatible,
            cs2.InstalledVersion,
            cs2.LatestAvailableVersion,
            now,
            false,
            reason)).ToArray();

        await store.SaveAsync(profileDirectory, doc with
        {
            BaseSettings = baseSettings,
            Components = comps,
            RecentHistory = hist
        }, token).ConfigureAwait(false);
    }

    private async Task<ComponentUpdateRecord> PersistCheckFailureAsync(
        ComponentUpdateStoreDocument doc,
        ComponentUpdateRecord existing,
        string errorMessage,
        ComponentCompatibilityState compat,
        DateTimeOffset now,
        CancellationToken token)
    {
        int failures = existing.FailureCount + 1;
        var backoff = ComputeBackoff(failures);
        var updated = existing with
        {
            CompatibilityState = compat,
            CompatibilityDetail = errorMessage,
            State = ComponentUpdateState.Failed,
            UpdatePending = false,
            LastCheckUtc = now,
            BackoffUntilUtc = now + backoff,
            NextCheckUtc = now + backoff,
            LastResultSummary = errorMessage,
            FailureCount = failures
        };

        await SaveRecordAndHistoryAsync(
            doc,
            updated,
            new ComponentUpdateHistoryEntry(
                Guid.NewGuid().ToString("N")[..12],
                existing.ComponentKind,
                existing.BaseCanonicalKey,
                "Verificação",
                ComponentUpdateState.Failed,
                existing.InstalledVersion,
                existing.LatestAvailableVersion,
                now,
                false,
                errorMessage),
            token).ConfigureAwait(false);

        return updated;
    }

    private async Task<ComponentUpdateRecord> PersistOperationFailureAsync(
        ComponentUpdateStoreDocument doc,
        ComponentUpdateRecord existing,
        string errorMessage,
        DateTimeOffset now,
        CancellationToken token)
    {
        int failures = existing.FailureCount + 1;
        var backoff = ComputeBackoff(failures);
        var updated = existing with
        {
            State = ComponentUpdateState.Failed,
            LastUpdateUtc = now,
            FailureCount = failures,
            BackoffUntilUtc = now + backoff,
            NextCheckUtc = now + backoff,
            LastResultSummary = errorMessage
        };

        await SaveRecordAndHistoryAsync(
            doc,
            updated,
            new ComponentUpdateHistoryEntry(
                Guid.NewGuid().ToString("N")[..12],
                existing.ComponentKind,
                existing.BaseCanonicalKey,
                "Atualização",
                ComponentUpdateState.Failed,
                existing.InstalledVersion,
                existing.LatestAvailableVersion,
                now,
                false,
                errorMessage),
            token).ConfigureAwait(false);

        return updated;
    }

    private async Task UpdateTransientStateAsync(
        ComponentUpdateStoreDocument doc,
        ComponentUpdateRecord existing,
        ComponentUpdateState state,
        string summary,
        CancellationToken token)
    {
        var updated = existing with
        {
            State = state,
            LastResultSummary = summary
        };
        var comps = doc.Components
            .Where(c => !string.Equals(c.BaseCanonicalKey, existing.BaseCanonicalKey, StringComparison.OrdinalIgnoreCase) || c.ComponentKind != existing.ComponentKind)
            .Append(updated)
            .ToArray();
        await store.SaveAsync(profileDirectory, doc with { Components = comps }, token).ConfigureAwait(false);
    }

    private async Task SaveRecordAndHistoryAsync(
        ComponentUpdateStoreDocument doc,
        ComponentUpdateRecord record,
        ComponentUpdateHistoryEntry entry,
        CancellationToken token)
    {
        var comps = doc.Components
            .Where(c => !string.Equals(c.BaseCanonicalKey, record.BaseCanonicalKey, StringComparison.OrdinalIgnoreCase) || c.ComponentKind != record.ComponentKind)
            .Append(record)
            .ToArray();
        var hist = doc.RecentHistory.Append(entry).ToArray();
        await store.SaveAsync(profileDirectory, doc with
        {
            Components = comps,
            RecentHistory = hist
        }, token).ConfigureAwait(false);
    }

    private MaintenanceExecutionContext CreateStandaloneContext(Installation installation)
    {
        var (baseKey, basePhysical) = ResolveBaseIdentity(installation);
        return new MaintenanceExecutionContext(
            Guid.NewGuid().ToString("N")[..12],
            baseKey,
            basePhysical,
            [],
            [],
            new HashSet<string>(StringComparer.Ordinal),
            (_, _, _, _, _) => Task.CompletedTask,
            ct => Task.Run<IDisposable?>(() => installation.AcquireMaintenance(), ct),
            () => ValueTask.CompletedTask);
    }

    private string[] GetAffectedProfileIds() =>
        resolveProfiles()
            .Select(p => p.Instance.Id)
            .ToArray();

    public static (string BaseKey, string BasePhysical) ResolveBaseIdentity(Installation installation)
    {
        if (BasePathNormalizer.TryNormalize(installation.BaseDirectory, out var norm, out _) && norm is not null)
            return (norm.CanonicalKey, norm.PhysicalPath);
        return (Path.GetFullPath(installation.BaseDirectory).ToLowerInvariant(), Path.GetFullPath(installation.BaseDirectory));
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

    internal static TimeSpan ComputeBackoff(int failureCount) => failureCount switch
    {
        <= 1 => TimeSpan.FromMinutes(5),
        2 => TimeSpan.FromMinutes(15),
        3 => TimeSpan.FromMinutes(30),
        4 => TimeSpan.FromMinutes(60),
        5 => TimeSpan.FromMinutes(180),
        _ => TimeSpan.FromMinutes(360)
    };

    public static async Task<Cs2RemoteBuildCheckResult> DefaultQueryValveBuildAsync(
        Installation installation,
        CancellationToken token)
    {
        string steamCmdExe = Path.Combine(installation.SteamDirectory, "steamcmd.exe");
        if (!File.Exists(steamCmdExe) || new FileInfo(steamCmdExe).Length == 0)
            return new Cs2RemoteBuildCheckResult(false, null, "SteamCMD ausente; não foi possível consultar atualizações.");

        var lines = new List<string>();
        int code = await installation.Runner.RunAsync(
            steamCmdExe,
            installation.SteamDirectory,
            ["+@ShutdownOnFailedCommand", "1", "+@NoPromptForPassword", "1", "+login", "anonymous", "+app_info_update", "1", "+app_info_print", "730", "+quit"],
            lines.Add,
            token).ConfigureAwait(false);

        string joined = string.Join(Environment.NewLine, lines);
        var match = PublicBuildIdRegex().Match(joined);
        if (code != 0 || !match.Success)
            return new Cs2RemoteBuildCheckResult(false, null, $"Consulta SteamCMD terminou com código {code}; BuildId remoto não confirmado.");

        return new Cs2RemoteBuildCheckResult(true, match.Groups[1].Value, $"BuildId oficial Valve obtido: {match.Groups[1].Value}.");
    }
}
