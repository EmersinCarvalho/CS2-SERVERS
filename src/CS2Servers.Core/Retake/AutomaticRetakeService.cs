using System.Collections.Concurrent;
using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Integrations;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Retake;

/// <summary>
/// Central 24/7 Automatic Retake orchestrator hosted inside CS2Servers.Worker.
/// Polls Dotrak reservations independently from the 60s sync heartbeat, enforces the strict
/// two-captains-confirmed trigger, isolates plugins per instance via +css_basepath overlays,
/// and never interrupts active/paused/overtime matches or manually stopped servers.
/// </summary>
public sealed class AutomaticRetakeService : IAsyncDisposable
{
    public const int MaxRecoveryWindowMinutes = 15;
    private static readonly int[] ApiBackoffSeconds = [10, 20, 40, 80, 160];

    private readonly string profileDirectory;
    private readonly AutomaticRetakeStore store;
    private readonly SiteIntegrationStore siteStore;
    private readonly IDotrakReservationProvider reservationProvider;
    private readonly bool ownsProvider;
    private readonly InstanceLifecycleManager lifecycle;
    private readonly AutoRecoveryCoordinator autoRecovery;
    private readonly RetakeTransitionManager transitionManager;
    private readonly Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles;
    private readonly Func<Installation?> resolveInstallation;
    private readonly Func<string, ServerOperationalIntent>? resolveIntent;
    private readonly Func<string, bool>? isMaintenanceBlocked;
    private readonly Func<string, int?>? resolveConnectedPlayers;
    private readonly Func<bool> isWorkerOnline;
    private readonly TimeProvider timeProvider;

    private readonly SemaphoreSlim docGate = new(1, 1);
    private readonly ConcurrentDictionary<string, InstanceRuntimeLaunchOverlay?> activeOverlays = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AutomaticRetakeInstanceConfigDto> configs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PersistedRetakeInstanceState> states = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> nextPollBySite = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> apiFailureCountBySite = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RetakeTransitionHistoryEntryDto> history = [];
    private readonly object historySync = new();
    private readonly CancellationTokenSource lifetimeCts = new();
    private ITimer? loopTimer;
    private int pollBusy;
    private int initialized;
    private int disposed;
    private bool lastApiEndpointSupported = true;
    private string? lastApiStatusSummary;

    public event Action? StateChanged;

    public AutomaticRetakeService(
        string profileDirectory,
        InstanceLifecycleManager lifecycle,
        AutoRecoveryCoordinator autoRecovery,
        RconService rcon,
        Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles,
        Func<Installation?> resolveInstallation,
        IDotrakReservationProvider? reservationProvider = null,
        Func<string, ServerOperationalIntent>? resolveIntent = null,
        Func<string, bool>? isMaintenanceBlocked = null,
        Func<string, int?>? resolveConnectedPlayers = null,
        Func<bool>? isWorkerOnline = null,
        Action? notifySiteSync = null,
        TimeProvider? timeProvider = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        store = new AutomaticRetakeStore(this.profileDirectory);
        siteStore = new SiteIntegrationStore(this.profileDirectory);
        this.lifecycle = lifecycle;
        this.autoRecovery = autoRecovery;
        this.resolveProfiles = resolveProfiles;
        this.resolveInstallation = resolveInstallation;
        this.resolveIntent = resolveIntent;
        this.isMaintenanceBlocked = isMaintenanceBlocked;
        this.resolveConnectedPlayers = resolveConnectedPlayers;
        this.isWorkerOnline = isWorkerOnline ?? (() => true);
        this.timeProvider = timeProvider ?? TimeProvider.System;

        if (reservationProvider is null)
        {
            this.reservationProvider = new HttpDotrakReservationProvider(timeProvider: this.timeProvider);
            ownsProvider = true;
        }
        else
        {
            this.reservationProvider = reservationProvider;
            ownsProvider = false;
        }

        transitionManager = new RetakeTransitionManager(
            lifecycle,
            autoRecovery,
            rcon,
            id => this.resolveProfiles().FirstOrDefault(p => string.Equals(p.Instance.Id, id, StringComparison.OrdinalIgnoreCase)),
            this.resolveInstallation,
            (id, overlay) => activeOverlays[id] = overlay,
            notifySiteSync,
            this.timeProvider);
    }

    public InstanceRuntimeLaunchOverlay? GetActiveLaunchOverlay(string instanceId) =>
        activeOverlays.TryGetValue(instanceId, out var overlay) ? overlay : null;

    public async Task InitializeAsync(bool startBackgroundLoop = true, CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref initialized, 1) != 0)
            return;

        var doc = await store.LoadAsync(token).ConfigureAwait(false);
        configs.Clear();
        states.Clear();
        foreach (var rawCfg in doc.Configs)
        {
            var norm = AutomaticRetakeSettingsNormalizer.Normalize(rawCfg);
            if (!string.IsNullOrWhiteSpace(norm.InstanceId))
                configs[norm.InstanceId] = norm;
        }
        foreach (var st in doc.States)
        {
            if (!string.IsNullOrWhiteSpace(st.InstanceId))
                states[st.InstanceId] = st;
        }
        lock (historySync)
        {
            history.Clear();
            history.AddRange(doc.History.OrderByDescending(h => h.TimestampUtc).Take(AutomaticRetakeStore.MaxHistoryEntries));
        }

        ReconcileStartupOverlays();

        if (startBackgroundLoop && disposed == 0)
        {
            loopTimer = timeProvider.CreateTimer(_ => _ = OnLoopTickAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }
    }

    private void ReconcileStartupOverlays()
    {
        var profiles = resolveProfiles();
        foreach (var p in profiles)
        {
            string id = p.Instance.Id;
            if (!configs.TryGetValue(id, out var cfg) || !cfg.Enabled)
            {
                activeOverlays[id] = null;
                continue;
            }

            var st = GetOrCreateState(id);
            var target = st.InterruptedTransition == "ToCasual" || st.ActiveRoomId.HasValue || st.MatchActive || st.CurrentProfile == RetakeRuntimeProfileKind.CasualMix
                ? RetakeRuntimeProfileKind.CasualMix
                : RetakeRuntimeProfileKind.Retake;
            activeOverlays[id] = RetakeProfileService.BuildOverlay(target, cfg, p);
            st.DesiredProfile = target;

            var snap = lifecycle.GetSnapshot(id);
            if (snap.State is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated)
            {
                // Keep currently running profile intact until next poll reconciles state safely.
                if (st.CurrentProfile == RetakeRuntimeProfileKind.Original)
                    st.CurrentProfile = target;
            }
        }
    }

    public async Task<AutomaticRetakeSnapshotDto> GetSnapshotAsync(CancellationToken token = default)
    {
        var siteDoc = await siteStore.LoadAsync(token).ConfigureAwait(false);
        var site = ResolvePrimaryDotrakSite(siteDoc);
        var profiles = resolveProfiles();
        var now = timeProvider.GetUtcNow();

        var instDtos = new List<AutomaticRetakeInstanceStatusDto>(profiles.Count);
        var cfgDtos = new List<AutomaticRetakeInstanceConfigDto>(profiles.Count);

        foreach (var p in profiles)
        {
            var cfg = configs.TryGetValue(p.Instance.Id, out var c)
                ? c
                : AutomaticRetakeInstanceConfigDto.DefaultFor(p.Instance.Id);
            cfgDtos.Add(cfg);

            var mapping = site?.Mappings.FirstOrDefault(m =>
                string.Equals(m.ManagerInstanceId, p.Instance.Id, StringComparison.OrdinalIgnoreCase) && m.Enabled);
            int integrationId = mapping?.SiteServerId ?? 0;

            var st = GetOrCreateState(p.Instance.Id);
            if (integrationId > 0) st.IntegrationId = integrationId;
            instDtos.Add(BuildStatusDto(p, cfg, st, site?.Id, integrationId));
        }

        List<RetakeTransitionHistoryEntryDto> histCopy;
        lock (historySync) histCopy = history.OrderByDescending(h => h.TimestampUtc).ToList();

        return new AutomaticRetakeSnapshotDto(
            isWorkerOnline(),
            lastApiEndpointSupported,
            lastApiStatusSummary,
            cfgDtos,
            instDtos,
            histCopy,
            now);
    }

    public RetakeValidationResultDto ValidateConfig(AutomaticRetakeInstanceConfigDto config, int? mappedIntegrationId = null, SiteIntegrationDto? explicitSite = null)
    {
        var baseProfile = resolveProfiles().FirstOrDefault(p =>
            string.Equals(p.Instance.Id, config.InstanceId, StringComparison.OrdinalIgnoreCase));
        var install = resolveInstallation();
        return RetakeProfileService.ValidateConfig(install, baseProfile, config, explicitSite, mappedIntegrationId);
    }

    public async Task<RetakeValidationResultDto> ValidateConfigWithStoreAsync(AutomaticRetakeInstanceConfigDto config, int? mappedIntegrationId = null, CancellationToken token = default)
    {
        var siteDoc = await siteStore.LoadAsync(token).ConfigureAwait(false);
        var siteRecord = ResolvePrimaryDotrakSite(siteDoc);
        var siteDto = siteRecord is null ? null : ToMinimalSiteDto(siteRecord);
        return ValidateConfig(config, mappedIntegrationId, siteDto);
    }

    public async Task<AutomaticRetakeActionResultDto> SaveConfigAsync(SaveAutomaticRetakeConfigRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var norm = AutomaticRetakeSettingsNormalizer.Normalize(request.Config);

        var siteDoc = await siteStore.LoadAsync(token).ConfigureAwait(false);
        var siteRecord = ResolvePrimaryDotrakSite(siteDoc);
        var siteDto = siteRecord is null ? null : ToMinimalSiteDto(siteRecord);
        var validation = ValidateConfig(norm, explicitSite: siteDto);

        if (request.ValidateOnly)
            return new AutomaticRetakeActionResultDto(validation.IsValid, validation.Summary, validation);

        if (!validation.IsValid)
            return new AutomaticRetakeActionResultDto(false, validation.Summary, validation, Snapshot: await GetSnapshotAsync(token).ConfigureAwait(false));

        var prevCfg = configs.TryGetValue(norm.InstanceId, out var existing) ? existing : null;
        configs[norm.InstanceId] = norm;

        var st = GetOrCreateState(norm.InstanceId);
        var baseProfile = resolveProfiles().FirstOrDefault(p => string.Equals(p.Instance.Id, norm.InstanceId, StringComparison.OrdinalIgnoreCase));

        if (!norm.Enabled)
        {
            st.State = AutomaticRetakeAutomationState.Disabled;
            st.DesiredProfile = RetakeRuntimeProfileKind.Original;
            st.IsPaused = false;
            st.InterruptedTransition = null;
            st.InterruptedTransitionRoomId = null;
            activeOverlays[norm.InstanceId] = null;

            if (prevCfg?.Enabled == true)
            {
                AppendHistory(norm.InstanceId, baseProfile?.Instance.Name ?? norm.InstanceId, st.IntegrationId, st.ActiveRoomId,
                    st.CurrentProfile, RetakeRuntimeProfileKind.Original, "Automação desativada", "Retake automático desativado pelo utilizador.", "Concluído", true);
            }
        }
        else
        {
            if (prevCfg?.Enabled != true)
            {
                st.State = AutomaticRetakeAutomationState.Checking;
                st.LastError = null;
                st.RecoveryAttempts = 0;
                st.IsPaused = false;
                AppendHistory(norm.InstanceId, baseProfile?.Instance.Name ?? norm.InstanceId, st.IntegrationId, st.ActiveRoomId,
                    st.CurrentProfile, st.CurrentProfile, "Automação ativada", "Retake automático ativado para esta instância.", "Concluído", true);
            }
            if (siteRecord is not null)
                nextPollBySite[siteRecord.Id] = timeProvider.GetUtcNow();
        }

        await PersistAsync(token).ConfigureAwait(false);
        RaiseStateChanged();

        var snap = await GetSnapshotAsync(token).ConfigureAwait(false);
        var instStatus = snap.Instances.FirstOrDefault(i => string.Equals(i.InstanceId, norm.InstanceId, StringComparison.OrdinalIgnoreCase));
        return new AutomaticRetakeActionResultDto(true, "Configuração de Retake automático guardada.", validation, instStatus, snap);
    }

    public async Task<AutomaticRetakeActionResultDto> ExecuteActionAsync(AutomaticRetakeActionRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string id = (request.InstanceId ?? string.Empty).Trim();
        var baseProfile = resolveProfiles().FirstOrDefault(p => string.Equals(p.Instance.Id, id, StringComparison.OrdinalIgnoreCase));
        if (baseProfile is null)
            return new AutomaticRetakeActionResultDto(false, $"Instância '{id}' não encontrada.");

        var cfg = configs.TryGetValue(id, out var c) ? c : AutomaticRetakeInstanceConfigDto.DefaultFor(id);
        var st = GetOrCreateState(id);

        switch (request.Action)
        {
            case RetakeManualActionKind.CheckNow:
                await PollAllEnabledSitesAsync(forceImmediate: true, targetInstanceFilter: id, token).ConfigureAwait(false);
                return await BuildActionResultAsync(id, true, "Verificação de reserva concluída.", token).ConfigureAwait(false);

            case RetakeManualActionKind.Pause:
                st.IsPaused = true;
                AppendHistory(id, baseProfile.Instance.Name, st.IntegrationId, st.ActiveRoomId,
                    st.CurrentProfile, st.CurrentProfile, "Automação pausada", request.Reason ?? "Pausada manualmente.", "Concluído", true);
                await PersistAsync(token).ConfigureAwait(false);
                RaiseStateChanged();
                return await BuildActionResultAsync(id, true, "Retake automático pausado para esta instância.", token).ConfigureAwait(false);

            case RetakeManualActionKind.Resume:
                st.IsPaused = false;
                st.RecoveryAttempts = 0;
                st.LastError = null;
                AppendHistory(id, baseProfile.Instance.Name, st.IntegrationId, st.ActiveRoomId,
                    st.CurrentProfile, st.CurrentProfile, "Automação retomada", request.Reason ?? "Retomada manualmente.", "Concluído", true);
                await PersistAsync(token).ConfigureAwait(false);
                RaiseStateChanged();
                await PollAllEnabledSitesAsync(forceImmediate: true, targetInstanceFilter: id, token).ConfigureAwait(false);
                return await BuildActionResultAsync(id, true, "Retake automático retomado.", token).ConfigureAwait(false);

            case RetakeManualActionKind.StartRetake:
                if (st.MatchActive && !request.ForceInterruptActiveMatch)
                    return await BuildActionResultAsync(id, false, "Existe uma partida ativa. Utilize uma operação administrativa explícita para interromper.", token).ConfigureAwait(false);
                var toRetake = await ExecuteManagedTransitionAsync(baseProfile, cfg, st, RetakeRuntimeProfileKind.Retake, null, request.Reason ?? "Início manual de Retake", null, token).ConfigureAwait(false);
                return await BuildActionResultAsync(id, toRetake.Succeeded, toRetake.Message, token).ConfigureAwait(false);

            case RetakeManualActionKind.RestoreCasual:
                var toCasual = await ExecuteManagedTransitionAsync(baseProfile, cfg, st, RetakeRuntimeProfileKind.CasualMix, st.ActiveRoomId, request.Reason ?? "Restauro manual do modo Casual", null, token).ConfigureAwait(false);
                return await BuildActionResultAsync(id, toCasual.Succeeded, toCasual.Message, token).ConfigureAwait(false);

            case RetakeManualActionKind.RestoreOriginal:
                if (st.MatchActive && !request.ForceInterruptActiveMatch)
                    return await BuildActionResultAsync(id, false, "Existe uma partida ativa. Não é seguro restaurar a configuração original agora.", token).ConfigureAwait(false);
                cfg = cfg with { Enabled = false };
                configs[id] = cfg;
                st.State = AutomaticRetakeAutomationState.Disabled;
                st.DesiredProfile = RetakeRuntimeProfileKind.Original;
                var toOrig = await ExecuteManagedTransitionAsync(baseProfile, cfg, st, RetakeRuntimeProfileKind.Original, null, request.Reason ?? "Restauro manual da configuração original", null, token).ConfigureAwait(false);
                return await BuildActionResultAsync(id, toOrig.Succeeded, toOrig.Message, token).ConfigureAwait(false);

            default:
                return await BuildActionResultAsync(id, false, "Ação inválida.", token).ConfigureAwait(false);
        }
    }

    public async Task PollAllEnabledSitesAsync(bool forceImmediate = false, string? targetInstanceFilter = null, CancellationToken token = default)
    {
        if (disposed != 0) return;
        if (Interlocked.Exchange(ref pollBusy, 1) == 1) return;

        try
        {
            var enabledConfigs = configs.Values
                .Where(c => c.Enabled && (targetInstanceFilter is null || string.Equals(c.InstanceId, targetInstanceFilter, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (enabledConfigs.Length == 0)
                return;

            var siteDoc = await siteStore.LoadAsync(token).ConfigureAwait(false);
            var siteRecord = ResolvePrimaryDotrakSite(siteDoc);
            if (siteRecord is null || !siteRecord.Enabled || siteRecord.IsPaused)
            {
                lastApiStatusSummary = siteRecord?.IsPaused == true
                    ? "Integração Dotrak pausada."
                    : "Integração Dotrak não configurada.";
                foreach (var cfg in enabledConfigs)
                {
                    var st = GetOrCreateState(cfg.InstanceId);
                    st.State = AutomaticRetakeAutomationState.ConnectionLost;
                    st.LastError = lastApiStatusSummary;
                }
                RaiseStateChanged();
                return;
            }

            var now = timeProvider.GetUtcNow();
            if (!forceImmediate && nextPollBySite.TryGetValue(siteRecord.Id, out var scheduled) && now < scheduled)
                return;

            var mappedTargets = new List<(InstanceLaunchProfile Profile, AutomaticRetakeInstanceConfigDto Config, int IntegrationId)>();
            var allProfiles = resolveProfiles().ToDictionary(p => p.Instance.Id, StringComparer.OrdinalIgnoreCase);

            foreach (var cfg in enabledConfigs)
            {
                var st = GetOrCreateState(cfg.InstanceId);
                if (st.IsPaused && !forceImmediate)
                    continue;
                if (!allProfiles.TryGetValue(cfg.InstanceId, out var profile))
                    continue;
                var map = siteRecord.Mappings.FirstOrDefault(m =>
                    string.Equals(m.ManagerInstanceId, cfg.InstanceId, StringComparison.OrdinalIgnoreCase) && m.Enabled);
                if (map is null || !SiteIntegrationIdValidator.IsValid(map.SiteServerId))
                {
                    st.State = AutomaticRetakeAutomationState.Error;
                    st.LastError = "ID Dotrak de 4 dígitos inválido ou ausente nesta instância.";
                    continue;
                }
                st.IntegrationId = map.SiteServerId;
                mappedTargets.Add((profile, cfg, map.SiteServerId));
            }

            if (mappedTargets.Count == 0)
                return;

            string? credential = await siteStore.GetCredentialAsync(siteRecord.Id, token).ConfigureAwait(false);
            var siteDto = ToMinimalSiteDto(siteRecord);
            var integrationIds = mappedTargets.Select(t => t.IntegrationId).Distinct().ToArray();

            DotrakReservationQueryResult result;
            try
            {
                result = await reservationProvider.QueryReservationsAsync(siteDto, credential ?? string.Empty, integrationIds, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = new DotrakReservationQueryResult(false, false, null, $"Exceção ao consultar reservas: {ex.Message}", null, new Dictionary<int, DotrakServerReservation>());
            }

            if (!result.Succeeded)
            {
                HandleApiFailure(siteRecord.Id, mappedTargets, result, now);
                await PersistAsync(token).ConfigureAwait(false);
                RaiseStateChanged();
                return;
            }

            // API recovered!
            bool recoveredFromOutage = apiFailureCountBySite.TryRemove(siteRecord.Id, out int prevFails) && prevFails > 0;
            lastApiEndpointSupported = true;
            lastApiStatusSummary = $"OK · {integrationIds.Length} servidor(es) consultado(s) às {now.LocalDateTime:HH:mm:ss}.";

            TimeSpan shortestNextPoll = TimeSpan.FromSeconds(15);
            foreach (var (profile, cfg, integrationId) in mappedTargets)
            {
                var st = GetOrCreateState(cfg.InstanceId);
                bool wasConnLost = st.State == AutomaticRetakeAutomationState.ConnectionLost || !st.ApiEndpointSupported;
                st.ApiEndpointSupported = true;
                st.LastCheckedAtUtc = now;

                if (recoveredFromOutage || wasConnLost)
                {
                    st.LastError = null;
                    AppendHistory(cfg.InstanceId, profile.Instance.Name, integrationId, st.ActiveRoomId,
                        st.CurrentProfile, st.CurrentProfile, "Recuperação da comunicação",
                        "Comunicação com a API de reservas do Dotrak restabelecida.", "Concluído", true);
                }

                if (!result.Reservations.TryGetValue(integrationId, out var reservation))
                {
                    // Missing entry for this server ID is NOT assumed free unless explicitly returned.
                    st.LastError = $"Dotrak não devolveu dados para o ID {integrationId}.";
                    continue;
                }

                // Ignore out-of-order stale updates.
                if (st.LastApiConfirmationAtUtc.HasValue && reservation.UpdatedAtUtc < st.LastApiConfirmationAtUtc.Value)
                    continue;

                st.LastApiConfirmationAtUtc = reservation.UpdatedAtUtc;
                st.LastError = null;

                await EvaluateInstanceReservationAsync(profile, cfg, st, reservation, now, token).ConfigureAwait(false);

                var pollInterval = AutomaticRetakeSettingsNormalizer.ResolvePollInterval(
                    cfg, reservation.PlayerCount, reservation.MaxPlayers, reservation.HasActiveRoom);
                st.NextCheckAtUtc = now + pollInterval;
                if (pollInterval < shortestNextPoll)
                    shortestNextPoll = pollInterval;
            }

            nextPollBySite[siteRecord.Id] = now + shortestNextPoll;
            await PersistAsync(token).ConfigureAwait(false);
            RaiseStateChanged();
        }
        finally
        {
            Volatile.Write(ref pollBusy, 0);
        }
    }

    private void HandleApiFailure(
        string siteId,
        IReadOnlyList<(InstanceLaunchProfile Profile, AutomaticRetakeInstanceConfigDto Config, int IntegrationId)> targets,
        DotrakReservationQueryResult result,
        DateTimeOffset now)
    {
        int fails = apiFailureCountBySite.AddOrUpdate(siteId, 1, (_, prev) => prev + 1);
        int backoff = ApiBackoffSeconds[Math.Min(fails - 1, ApiBackoffSeconds.Length - 1)];
        nextPollBySite[siteId] = now.AddSeconds(backoff);

        lastApiEndpointSupported = !result.EndpointUnsupported;
        lastApiStatusSummary = result.ErrorMessage ?? "Falha ao consultar reservas do Dotrak.";

        foreach (var (profile, cfg, integrationId) in targets)
        {
            var st = GetOrCreateState(cfg.InstanceId);
            bool newlyLost = st.State != AutomaticRetakeAutomationState.ConnectionLost;
            st.ApiEndpointSupported = !result.EndpointUnsupported;
            st.LastCheckedAtUtc = now;
            st.NextCheckAtUtc = now.AddSeconds(backoff);
            st.LastError = result.ErrorMessage;
            st.State = AutomaticRetakeAutomationState.ConnectionLost;

            if (newlyLost)
            {
                AppendHistory(cfg.InstanceId, profile.Instance.Name, integrationId, st.ActiveRoomId,
                    st.CurrentProfile, st.CurrentProfile, "Falha de comunicação",
                    result.ErrorMessage ?? "API indisponível; modo atual mantido com segurança.", "Aviso", false);
            }
        }
    }

    private async Task EvaluateInstanceReservationAsync(
        InstanceLaunchProfile profile,
        AutomaticRetakeInstanceConfigDto cfg,
        PersistedRetakeInstanceState st,
        DotrakServerReservation res,
        DateTimeOffset now,
        CancellationToken token)
    {
        string id = cfg.InstanceId;

        // Track metadata changes without spamming history or triggering spurious restarts.
        int? prevRoomId = st.ActiveRoomId;
        int? prevPlayers = st.PlayersInRoom;
        int? prevCaptains = st.CaptainsCount;
        bool? prevCaptainsSelected = st.CaptainsSelected;
        bool prevMatchActive = st.MatchActive;

        st.PlayersInRoom = res.HasActiveRoom ? res.PlayerCount : 0;
        st.MaxRoomPlayers = res.MaxPlayers;
        st.CaptainsCount = res.HasActiveRoom ? res.CaptainCount : 0;
        st.CaptainsSelected = res.HasActiveRoom && res.CaptainsSelected;
        st.RoomPhase = res.Phase;
        st.MatchActive = res.MatchActive || res.MatchPaused || res.MatchInIntermissionOrOvertime || res.MatchInRecovery;
        st.ServerReleased = res.ServerReleased;

        if (res.HasActiveRoom && res.RoomId.HasValue && prevRoomId != res.RoomId)
        {
            AppendHistory(id, profile.Instance.Name, st.IntegrationId, res.RoomId,
                st.CurrentProfile, st.CurrentProfile, "Sala detetada",
                $"Sala #{res.RoomId} associada ao servidor ({res.PlayerCount}/{res.MaxPlayers} jogadores).", "Informativo", true);
        }
        else if (res.HasActiveRoom && res.PlayerCount >= res.MaxPlayers && (prevPlayers ?? 0) < res.MaxPlayers && !res.CaptainsSelected)
        {
            AppendHistory(id, profile.Instance.Name, st.IntegrationId, res.RoomId,
                st.CurrentProfile, st.CurrentProfile, "Sala cheia",
                $"Sala #{res.RoomId} atingiu {res.PlayerCount}/{res.MaxPlayers} jogadores. A aguardar confirmação dos dois capitães.", "Informativo", true);
        }

        if (res.MatchActive && !prevMatchActive)
        {
            AppendHistory(id, profile.Instance.Name, st.IntegrationId, res.RoomId,
                st.CurrentProfile, st.CurrentProfile, "Partida iniciada",
                $"Partida em andamento (sala #{res.RoomId}). Controlo exclusivo do {cfg.BricsPluginName}.", "Informativo", true);
        }

        // Respect manual stop, archived state, or coordinated maintenance.
        if (resolveIntent is not null && resolveIntent(id) == ServerOperationalIntent.ManuallyStopped)
        {
            st.State = st.CurrentProfile == RetakeRuntimeProfileKind.CasualMix
                ? AutomaticRetakeAutomationState.CasualRunning
                : AutomaticRetakeAutomationState.WaitingForPlayers;
            return;
        }
        if (isMaintenanceBlocked?.Invoke(id) == true)
            return;

        // Recover interrupted transition safely (prioritizing reserved CasualMix if a room was confirmed).
        if (!string.IsNullOrWhiteSpace(st.InterruptedTransition))
        {
            var recoverTarget = st.InterruptedTransition == "ToCasual" || res.CaptainsSelected || st.MatchActive
                ? RetakeRuntimeProfileKind.CasualMix
                : RetakeRuntimeProfileKind.Retake;
            st.State = AutomaticRetakeAutomationState.Recovering;
            await ExecuteManagedTransitionAsync(profile, cfg, st, recoverTarget, st.InterruptedTransitionRoomId ?? res.RoomId,
                "Recuperação de transição interrompida", null, token).ConfigureAwait(false);
            return;
        }

        bool captainsReady = res.HasActiveRoom && res.CaptainsSelected && res.CaptainCount >= 2;
        bool protectMatch = res.MatchActive || res.MatchPaused || res.MatchInIntermissionOrOvertime || res.MatchInRecovery;

        // === CASE 1: Active, paused, intermission, overtime, or recovering match => NEVER interfere ===
        if (protectMatch)
        {
            st.ActiveRoomId = res.RoomId ?? st.ActiveRoomId;
            st.LastHandledRoomId = res.RoomId ?? st.LastHandledRoomId;
            st.ConsecutiveReleaseConfirmations = 0;
            st.ReleaseFirstConfirmedAtUtc = null;
            st.DesiredProfile = RetakeRuntimeProfileKind.CasualMix;
            st.State = AutomaticRetakeAutomationState.MatchActive;

            var snap = lifecycle.GetSnapshot(id);
            if (st.CurrentProfile != RetakeRuntimeProfileKind.CasualMix || snap.State is InstanceLifecycleState.Stopped or InstanceLifecycleState.Failed)
            {
                if (CanAttemptRecovery(cfg, st, now))
                {
                    await ExecuteManagedTransitionAsync(profile, cfg, st, RetakeRuntimeProfileKind.CasualMix, res.RoomId,
                        "Partida ativa/em recuperação — garantir perfil Casual com BricsPlugin", null, token).ConfigureAwait(false);
                }
            }
            return;
        }

        // === CASE 2: Two distinct captains confirmed => transition Retake -> Casual ===
        if (captainsReady)
        {
            st.ConsecutiveReleaseConfirmations = 0;
            st.ReleaseFirstConfirmedAtUtc = null;

            bool isNewReservation = !st.LastHandledRoomId.HasValue || st.LastHandledRoomId != res.RoomId;
            if (isNewReservation && (prevCaptainsSelected != true || prevRoomId != res.RoomId || (prevCaptains ?? 0) < 2))
            {
                AppendHistory(id, profile.Instance.Name, st.IntegrationId, res.RoomId,
                    st.CurrentProfile, RetakeRuntimeProfileKind.CasualMix, "Capitães confirmados",
                    $"Dois capitães confirmados na sala #{res.RoomId}. Início da preparação do modo Casual.", "Informativo", true);
            }

            st.ActiveRoomId = res.RoomId;
            st.DesiredProfile = RetakeRuntimeProfileKind.CasualMix;

            // Idempotency guard: if ALREADY running Casual for this room (or any room while confirmed), DO NOT restart again!
            var snap = lifecycle.GetSnapshot(id);
            if (st.CurrentProfile == RetakeRuntimeProfileKind.CasualMix
                && snap.State is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated)
            {
                st.LastHandledRoomId = res.RoomId;
                st.State = AutomaticRetakeAutomationState.CasualRunning;
                return;
            }

            // Same room already handled successfully in Casual and server crashed -> only recover within limit.
            if (!CanAttemptRecovery(cfg, st, now))
            {
                st.State = AutomaticRetakeAutomationState.Error;
                st.LastError = $"Limite de tentativas ({cfg.MaxRecoveryAttempts}) atingido na janela de {MaxRecoveryWindowMinutes} min.";
                return;
            }

            st.State = AutomaticRetakeAutomationState.CaptainsConfirmed;
            await ExecuteManagedTransitionAsync(
                profile,
                cfg,
                st,
                RetakeRuntimeProfileKind.CasualMix,
                res.RoomId,
                $"Dois capitães confirmados (sala #{res.RoomId})",
                confirmBeforeStop: async ct =>
                {
                    if (res.RoomId is null) return true;
                    var siteDoc2 = await siteStore.LoadAsync(ct).ConfigureAwait(false);
                    var sr = ResolvePrimaryDotrakSite(siteDoc2);
                    if (sr is null) return true; // Keep transition safe on transient read gap
                    var cred = await siteStore.GetCredentialAsync(sr.Id, ct).ConfigureAwait(false);
                    var recheck = await reservationProvider.QueryReservationsAsync(ToMinimalSiteDto(sr), cred ?? string.Empty, [st.IntegrationId], ct).ConfigureAwait(false);
                    if (!recheck.Succeeded || !recheck.Reservations.TryGetValue(st.IntegrationId, out var fresh))
                        return true; // API glitch must NOT cancel a confirmed captain reservation
                    bool stillValid = fresh.MatchActive || fresh.MatchInRecovery || (fresh.HasActiveRoom && fresh.CaptainsSelected && fresh.CaptainCount >= 2);
                    if (!stillValid)
                    {
                        AppendHistory(id, profile.Instance.Name, st.IntegrationId, res.RoomId,
                            st.CurrentProfile, RetakeRuntimeProfileKind.Retake, "Transição cancelada",
                            $"Sala #{res.RoomId} cancelada/invalidada durante a contagem regressiva.", "Cancelado", true);
                    }
                    return stillValid;
                },
                token).ConfigureAwait(false);
            return;
        }

        // === CASE 3: No captains confirmed yet (no room, 1..9 players, 10/10 without captains, or 1/2 captain) ===
        if (st.CurrentProfile == RetakeRuntimeProfileKind.CasualMix)
        {
            if (!cfg.AutoReturnToRetake)
            {
                st.State = AutomaticRetakeAutomationState.CasualRunning;
                return;
            }

            // Require completed stats processing + explicit serverReleased + post-close wait + N consecutive confirmations.
            bool safeToRelease = res.ServerReleased && res.StatsProcessingComplete && !res.MatchActive && !res.MatchPaused && !res.MatchInIntermissionOrOvertime && !res.MatchInRecovery;
            if (!safeToRelease)
            {
                st.ConsecutiveReleaseConfirmations = 0;
                st.ReleaseFirstConfirmedAtUtc = null;
                st.State = AutomaticRetakeAutomationState.CasualRunning;
                return;
            }

            if (st.ConsecutiveReleaseConfirmations == 0)
            {
                st.ReleaseFirstConfirmedAtUtc = now;
                AppendHistory(id, profile.Instance.Name, st.IntegrationId, st.ActiveRoomId,
                    RetakeRuntimeProfileKind.CasualMix, RetakeRuntimeProfileKind.Retake, "Sala encerrada",
                    $"Libertação do servidor detetada. A aguardar {cfg.PostCloseWaitSeconds}s e {cfg.RequiredReleaseConfirmations} confirmação(ões).", "A aguardar", true);
            }
            st.ConsecutiveReleaseConfirmations++;
            st.State = AutomaticRetakeAutomationState.WaitingRetake;

            bool waitElapsed = st.ReleaseFirstConfirmedAtUtc.HasValue
                && (now - st.ReleaseFirstConfirmedAtUtc.Value).TotalSeconds >= cfg.PostCloseWaitSeconds;
            bool confirmationsReached = st.ConsecutiveReleaseConfirmations >= cfg.RequiredReleaseConfirmations;

            if (!waitElapsed || !confirmationsReached)
                return;

            // Final check before stopping Casual: if a NEW room with 2 captains appeared, stay in Casual!
            int? returningFromRoom = st.ActiveRoomId;
            var outcome = await ExecuteManagedTransitionAsync(
                profile,
                cfg,
                st,
                RetakeRuntimeProfileKind.Retake,
                returningFromRoom,
                "Sala encerrada e libertação confirmada — regresso ao Retake",
                confirmBeforeStop: async ct =>
                {
                    var siteDoc2 = await siteStore.LoadAsync(ct).ConfigureAwait(false);
                    var sr = ResolvePrimaryDotrakSite(siteDoc2);
                    if (sr is null) return false;
                    var cred = await siteStore.GetCredentialAsync(sr.Id, ct).ConfigureAwait(false);
                    var recheck = await reservationProvider.QueryReservationsAsync(ToMinimalSiteDto(sr), cred ?? string.Empty, [st.IntegrationId], ct).ConfigureAwait(false);
                    if (!recheck.Succeeded || !recheck.Reservations.TryGetValue(st.IntegrationId, out var fresh))
                        return false; // Never return to Retake on API failure!

                    if (fresh.MatchActive || fresh.MatchInRecovery || (fresh.HasActiveRoom && fresh.CaptainsSelected && fresh.CaptainCount >= 2))
                    {
                        st.ActiveRoomId = fresh.RoomId;
                        st.LastHandledRoomId = fresh.RoomId;
                        st.ConsecutiveReleaseConfirmations = 0;
                        st.ReleaseFirstConfirmedAtUtc = null;
                        st.State = fresh.MatchActive ? AutomaticRetakeAutomationState.MatchActive : AutomaticRetakeAutomationState.CasualRunning;
                        AppendHistory(id, profile.Instance.Name, st.IntegrationId, fresh.RoomId,
                            RetakeRuntimeProfileKind.CasualMix, RetakeRuntimeProfileKind.CasualMix, "Transição cancelada",
                            $"Nova reserva pronta detetada (sala #{fresh.RoomId}) durante regresso ao Retake; servidor mantido em Casual.", "Cancelado", true);
                        return false;
                    }
                    return fresh.ServerReleased && fresh.StatsProcessingComplete;
                },
                token).ConfigureAwait(false);

            if (outcome.Succeeded && !outcome.Cancelled)
            {
                st.ActiveRoomId = null;
                st.LastHandledRoomId = null;
                st.ConsecutiveReleaseConfirmations = 0;
                st.ReleaseFirstConfirmedAtUtc = null;
                st.State = res.HasActiveRoom
                    ? (res.PlayerCount >= res.MaxPlayers ? AutomaticRetakeAutomationState.WaitingForCaptains : AutomaticRetakeAutomationState.WaitingForPlayers)
                    : AutomaticRetakeAutomationState.RetakeRunning;
            }
            return;
        }

        // Already free / waiting for players or captains -> stay in Retake (ensure running if not manually stopped).
        st.ActiveRoomId = res.HasActiveRoom ? res.RoomId : null;
        st.DesiredProfile = RetakeRuntimeProfileKind.Retake;
        st.ConsecutiveReleaseConfirmations = 0;
        st.ReleaseFirstConfirmedAtUtc = null;

        var currentSnap = lifecycle.GetSnapshot(id);
        if (st.CurrentProfile != RetakeRuntimeProfileKind.Retake || currentSnap.State is InstanceLifecycleState.Failed or InstanceLifecycleState.Stopped)
        {
            if (CanAttemptRecovery(cfg, st, now))
            {
                await ExecuteManagedTransitionAsync(profile, cfg, st, RetakeRuntimeProfileKind.Retake, null,
                    "Servidor livre — ativar perfil Retake", null, token).ConfigureAwait(false);
            }
            else
            {
                st.State = AutomaticRetakeAutomationState.Error;
                st.LastError = $"Limite de tentativas ({cfg.MaxRecoveryAttempts}) atingido na janela de {MaxRecoveryWindowMinutes} min.";
            }
            return;
        }

        st.State = !res.HasActiveRoom
            ? AutomaticRetakeAutomationState.RetakeRunning
            : (res.PlayerCount >= res.MaxPlayers || res.CaptainCount == 1
                ? AutomaticRetakeAutomationState.WaitingForCaptains
                : AutomaticRetakeAutomationState.WaitingForPlayers);
    }

    private async Task<RetakeTransitionOutcome> ExecuteManagedTransitionAsync(
        InstanceLaunchProfile profile,
        AutomaticRetakeInstanceConfigDto cfg,
        PersistedRetakeInstanceState st,
        RetakeRuntimeProfileKind targetProfile,
        int? roomId,
        string reason,
        Func<CancellationToken, Task<bool>>? confirmBeforeStop,
        CancellationToken token)
    {
        var previousProfile = st.CurrentProfile;
        var now = timeProvider.GetUtcNow();

        st.DesiredProfile = targetProfile;
        st.InterruptedTransition = targetProfile == RetakeRuntimeProfileKind.CasualMix ? "ToCasual" : (targetProfile == RetakeRuntimeProfileKind.Retake ? "ToRetake" : null);
        st.InterruptedTransitionRoomId = roomId;
        RecordAttempt(st, now);

        AppendHistory(cfg.InstanceId, profile.Instance.Name, st.IntegrationId, roomId,
            previousProfile, targetProfile, "Reinício iniciado", reason, "Em curso", true);
        await PersistAsync(token).ConfigureAwait(false);
        RaiseStateChanged();

        var outcome = await transitionManager.TransitionToProfileAsync(
            cfg,
            targetProfile,
            roomId,
            onPhaseChanged: async (phase, msg, ct) =>
            {
                st.State = phase;
                if (phase == AutomaticRetakeAutomationState.RestartCountdown)
                {
                    AppendHistory(cfg.InstanceId, profile.Instance.Name, st.IntegrationId, roomId,
                        previousProfile, targetProfile, "Contagem regressiva iniciada", msg, "Em curso", true);
                }
                await PersistAsync(ct).ConfigureAwait(false);
                RaiseStateChanged();
            },
            confirmStillNeededBeforeStop: confirmBeforeStop,
            resolveConnectedPlayers: resolveConnectedPlayers,
            reason: reason,
            token: token).ConfigureAwait(false);

        st.LastRestartDurationSeconds = outcome.DurationSeconds;
        st.LastTransitionAtUtc = timeProvider.GetUtcNow();

        if (outcome.Cancelled)
        {
            st.InterruptedTransition = null;
            st.InterruptedTransitionRoomId = null;
            st.DesiredProfile = st.CurrentProfile;
            st.State = st.CurrentProfile == RetakeRuntimeProfileKind.CasualMix
                ? AutomaticRetakeAutomationState.CasualRunning
                : AutomaticRetakeAutomationState.RetakeRunning;
            await PersistAsync(token).ConfigureAwait(false);
            RaiseStateChanged();
            return outcome;
        }

        st.InterruptedTransition = null;
        st.InterruptedTransitionRoomId = null;

        if (outcome.Succeeded)
        {
            st.CurrentProfile = targetProfile;
            st.BricsConfirmedLoaded = outcome.BricsConfirmedLoaded;
            st.LastError = null;
            st.RecoveryAttempts = 0;
            st.RecoveryWindowStartUtc = null;
            if (targetProfile == RetakeRuntimeProfileKind.CasualMix)
                st.LastHandledRoomId = roomId;
            st.State = targetProfile switch
            {
                RetakeRuntimeProfileKind.Retake => AutomaticRetakeAutomationState.RetakeRunning,
                RetakeRuntimeProfileKind.CasualMix => st.MatchActive
                    ? AutomaticRetakeAutomationState.MatchActive
                    : AutomaticRetakeAutomationState.CasualRunning,
                _ => AutomaticRetakeAutomationState.Disabled
            };

            string evtKind = targetProfile switch
            {
                RetakeRuntimeProfileKind.Retake => "Entrada em Retake",
                RetakeRuntimeProfileKind.CasualMix => outcome.BricsConfirmedLoaded == true ? "BricsPlugin confirmado" : "Perfil Casual carregado",
                _ => "Configuração original restaurada"
            };
            AppendHistory(cfg.InstanceId, profile.Instance.Name, st.IntegrationId, roomId,
                previousProfile, targetProfile, evtKind, outcome.Message, "Concluído", true, outcome.DurationSeconds);
        }
        else
        {
            st.BricsConfirmedLoaded = outcome.BricsConfirmedLoaded;
            st.LastError = outcome.ErrorDetail ?? outcome.Message;
            st.State = AutomaticRetakeAutomationState.Error;
            AppendHistory(cfg.InstanceId, profile.Instance.Name, st.IntegrationId, roomId,
                previousProfile, targetProfile, "Falha de inicialização", outcome.Message, "Falha", false, outcome.DurationSeconds);
        }

        await PersistAsync(token).ConfigureAwait(false);
        RaiseStateChanged();
        return outcome;
    }

    private bool CanAttemptRecovery(AutomaticRetakeInstanceConfigDto cfg, PersistedRetakeInstanceState st, DateTimeOffset now)
    {
        if (!st.RecoveryWindowStartUtc.HasValue || (now - st.RecoveryWindowStartUtc.Value).TotalMinutes >= MaxRecoveryWindowMinutes)
        {
            st.RecoveryWindowStartUtc = now;
            st.RecoveryAttempts = 0;
        }
        return st.RecoveryAttempts < cfg.MaxRecoveryAttempts;
    }

    private static void RecordAttempt(PersistedRetakeInstanceState st, DateTimeOffset now)
    {
        if (!st.RecoveryWindowStartUtc.HasValue || (now - st.RecoveryWindowStartUtc.Value).TotalMinutes >= MaxRecoveryWindowMinutes)
        {
            st.RecoveryWindowStartUtc = now;
            st.RecoveryAttempts = 1;
        }
        else
        {
            st.RecoveryAttempts++;
        }
    }

    private PersistedRetakeInstanceState GetOrCreateState(string instanceId) =>
        states.GetOrAdd(instanceId, id => new PersistedRetakeInstanceState { InstanceId = id });

    private void AppendHistory(
        string instanceId,
        string instanceName,
        int integrationId,
        int? roomId,
        RetakeRuntimeProfileKind prev,
        RetakeRuntimeProfileKind next,
        string eventKind,
        string reason,
        string outcome,
        bool succeeded,
        double? durationSeconds = null)
    {
        var entry = new RetakeTransitionHistoryEntryDto(
            Guid.NewGuid().ToString("N")[..12],
            timeProvider.GetUtcNow(),
            instanceId,
            instanceName,
            integrationId,
            roomId,
            prev,
            next,
            eventKind,
            SensitiveDataSanitizer.SanitizeText(reason) ?? reason,
            outcome,
            succeeded,
            durationSeconds);

        lock (historySync)
        {
            history.Insert(0, entry);
            if (history.Count > AutomaticRetakeStore.MaxHistoryEntries)
                history.RemoveRange(AutomaticRetakeStore.MaxHistoryEntries, history.Count - AutomaticRetakeStore.MaxHistoryEntries);
        }
    }

    private async Task<AutomaticRetakeActionResultDto> BuildActionResultAsync(string instanceId, bool succeeded, string message, CancellationToken token)
    {
        var snap = await GetSnapshotAsync(token).ConfigureAwait(false);
        var inst = snap.Instances.FirstOrDefault(i => string.Equals(i.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase));
        return new AutomaticRetakeActionResultDto(succeeded, message, InstanceStatus: inst, Snapshot: snap);
    }

    private static AutomaticRetakeInstanceStatusDto BuildStatusDto(
        InstanceLaunchProfile profile,
        AutomaticRetakeInstanceConfigDto cfg,
        PersistedRetakeInstanceState st,
        string? siteId,
        int integrationId)
    {
        var (badge, tone, headline, subline) = FormatPresentation(cfg, st);
        string summary = st.CurrentProfile switch
        {
            RetakeRuntimeProfileKind.Retake => $"Retake ({cfg.RetakeInitialMap})",
            RetakeRuntimeProfileKind.CasualMix => st.BricsConfirmedLoaded == true ? $"Casual · {cfg.BricsPluginName} ativo" : "Casual / MIX",
            _ => $"Original ({profile.Instance.GameMode})"
        };

        return new AutomaticRetakeInstanceStatusDto(
            profile.Instance.Id,
            profile.Instance.Name,
            siteId,
            integrationId,
            cfg.Enabled,
            st.IsPaused,
            st.State,
            st.CurrentProfile,
            st.DesiredProfile,
            st.BricsConfirmedLoaded,
            st.ActiveRoomId,
            st.PlayersInRoom,
            st.MaxRoomPlayers,
            st.CaptainsCount,
            st.CaptainsSelected,
            st.RoomPhase,
            st.MatchActive,
            st.ServerReleased,
            st.ApiEndpointSupported,
            st.LastCheckedAtUtc,
            st.NextCheckAtUtc,
            st.LastTransitionAtUtc,
            st.LastRestartDurationSeconds,
            st.ConsecutiveReleaseConfirmations,
            st.RecoveryAttempts,
            st.LastError,
            summary,
            badge,
            tone,
            headline,
            subline);
    }

    public static (string Badge, RetakeBadgeTone Tone, string Headline, string Subline) FormatPresentation(
        AutomaticRetakeInstanceConfigDto cfg,
        PersistedRetakeInstanceState st)
    {
        if (!cfg.Enabled || st.State == AutomaticRetakeAutomationState.Disabled)
            return ("DESATIVADO", RetakeBadgeTone.Gray, "Retake automático desativado", "Modo original da instância preservado");

        if (st.IsPaused)
            return ("PAUSADO", RetakeBadgeTone.Gray, "Automação pausada", $"Perfil atual: {st.CurrentProfile}");

        return st.State switch
        {
            AutomaticRetakeAutomationState.RetakeRunning => (
                "RETAKE", RetakeBadgeTone.Green,
                "RETAKE", "Servidor livre"),
            AutomaticRetakeAutomationState.WaitingForPlayers => (
                "RETAKE", RetakeBadgeTone.Green,
                "RETAKE", $"Sala #{st.ActiveRoomId} · {st.PlayersInRoom ?? 0}/{st.MaxRoomPlayers ?? 10} jogadores"),
            AutomaticRetakeAutomationState.WaitingForCaptains => (
                "RESERVADO", RetakeBadgeTone.Yellow,
                "RETAKE", $"Sala #{st.ActiveRoomId} · {st.PlayersInRoom ?? 0}/{st.MaxRoomPlayers ?? 10} jogadores · Aguardando capitães · {st.CaptainsCount ?? 0}/2"),
            AutomaticRetakeAutomationState.CaptainsConfirmed or AutomaticRetakeAutomationState.RestartCountdown => (
                "RESERVADO", RetakeBadgeTone.Yellow,
                "A PREPARAR MIX", $"Sala #{st.ActiveRoomId} · Capitães confirmados · {st.CaptainsCount ?? 2}/2"),
            AutomaticRetakeAutomationState.Stopping or AutomaticRetakeAutomationState.StartingCasual or AutomaticRetakeAutomationState.StartingRetake or AutomaticRetakeAutomationState.Recovering => (
                "A REINICIAR", RetakeBadgeTone.Orange,
                "A REINICIAR", st.DesiredProfile == RetakeRuntimeProfileKind.CasualMix ? "A carregar perfil Casual" : "A carregar perfil Retake"),
            AutomaticRetakeAutomationState.CasualRunning => (
                "CASUAL", RetakeBadgeTone.Blue,
                "CASUAL", st.BricsConfirmedLoaded == true ? $"{cfg.BricsPluginName} ativo · Escolha das equipas" : "Perfil Casual ativo"),
            AutomaticRetakeAutomationState.MatchActive => (
                "PARTIDA", RetakeBadgeTone.Purple,
                "MIX", "Partida em andamento"),
            AutomaticRetakeAutomationState.WaitingRetake => (
                "A RESTAURAR", RetakeBadgeTone.Orange,
                "A RESTAURAR", $"Regresso ao Retake em {cfg.PostCloseWaitSeconds} segundos"),
            AutomaticRetakeAutomationState.ConnectionLost => (
                "ERRO", RetakeBadgeTone.Red,
                "LIGAÇÃO DEGRADADA", st.LastError ?? "Falha ao consultar API do Dotrak"),
            AutomaticRetakeAutomationState.Error => (
                "ERRO", RetakeBadgeTone.Red,
                "ERRO", st.LastError ?? "Falha na automação de Retake"),
            _ => (
                "RETAKE", RetakeBadgeTone.Green,
                "A VERIFICAR", "A consultar reservas do Dotrak")
        };
    }

    private static PersistedSiteIntegrationRecord? ResolvePrimaryDotrakSite(SiteIntegrationStoreDocument doc) =>
        doc.Sites.FirstOrDefault(s => s.Name.Contains("Dotrak", StringComparison.OrdinalIgnoreCase))
        ?? doc.Sites.FirstOrDefault();

    private static SiteIntegrationDto ToMinimalSiteDto(PersistedSiteIntegrationRecord s) => new(
        s.Id, s.Name, s.ApiUrl, s.InstallationId, true, s.Enabled, s.IsPaused, s.HealthRule,
        s.HeartbeatIntervalSeconds, s.ConnectionState, s.ConnectionState.ToString(),
        s.LastSyncAtUtc, s.NextSyncAtUtc, s.LastError, s.ConsecutiveFailures, s.LastSequence,
        s.Mappings.Count(m => m.Enabled),
        s.Mappings.Select(m => new SiteInstanceMappingDto(
            m.ManagerInstanceId,
            m.ManagerInstanceId,
            m.SiteServerId,
            m.Enabled,
            m.LastSentIp,
            m.LastSentPort,
            !string.IsNullOrWhiteSpace(m.LastSentIp) && m.LastSentPort > 0 ? $"{m.LastSentIp}:{m.LastSentPort}" : string.Empty,
            m.LastSentStatus,
            m.LastProcessStarted,
            m.LastCs2Ready,
            m.LastExternalReachability,
            m.LastReason,
            m.LastConfirmedAtUtc,
            m.LastError,
            m.LastSentPort,
            !SiteIntegrationIdValidator.IsValid(m.SiteServerId))).ToArray(),
        []);

    private async Task PersistAsync(CancellationToken token)
    {
        await docGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            List<RetakeTransitionHistoryEntryDto> histCopy;
            lock (historySync) histCopy = history.ToList();

            var doc = new AutomaticRetakeStoreDocument
            {
                SchemaVersion = 1,
                Configs = configs.Values.OrderBy(c => c.InstanceId, StringComparer.OrdinalIgnoreCase).ToList(),
                States = states.Values.OrderBy(s => s.InstanceId, StringComparer.OrdinalIgnoreCase).ToList(),
                History = histCopy
            };
            await store.SaveAsync(doc, token).ConfigureAwait(false);
        }
        finally
        {
            docGate.Release();
        }
    }

    private async Task OnLoopTickAsync()
    {
        if (disposed != 0 || lifetimeCts.IsCancellationRequested) return;
        try
        {
            await PollAllEnabledSitesAsync(forceImmediate: false, targetInstanceFilter: null, lifetimeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetimeCts.IsCancellationRequested) { }
        catch { }
    }

    private void RaiseStateChanged()
    {
        if (disposed == 0)
            StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        loopTimer?.Dispose();
        loopTimer = null;
        await lifetimeCts.CancelAsync().ConfigureAwait(false);
        lifetimeCts.Dispose();
        if (ownsProvider && reservationProvider is IDisposable disp)
            disp.Dispose();
    }
}
