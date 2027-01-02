using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Integrations;

public sealed record SiteIntegrationInstanceInput(
    string InstanceId,
    string Name,
    int Port,
    InstanceLifecycleState LifecycleState,
    int? PlayersOnline,
    int? MaxPlayers,
    string? ConfirmedMap);

public sealed record EvaluatedInstanceHealth(
    bool ProcessStarted,
    bool Cs2Ready,
    ExternalReachabilityState ExternalReachability,
    SitePublishedInstanceStatus PublishedStatus,
    string Reason);

/// <summary>
/// Autonomous 24/7 synchronization engine between CS2 Servers V2 (Worker) and external sites (e.g. Dotrak).
/// Protects credentials via DPAPI CurrentUser, strictly enforces HTTPS, preserves last valid public IP,
/// deduplicates unchanged state pushes, and uses bounded exponential backoff on outages.
/// </summary>
public sealed class SiteIntegrationSyncService : IAsyncDisposable
{
    public const int ContractVersion = 1;
    public const int DefaultHeartbeatIntervalSeconds = 60;
    public const int DefaultHeartbeatTimeoutSeconds = 180;
    public const int MaxConsecutiveFastRetries = 5;

    private static readonly int[] BackoffSeconds = [10, 20, 40, 80, 160, 300];
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SiteIntegrationStore store;
    private readonly PublicIpDiscoveryService ipDiscovery;
    private readonly Func<IReadOnlyList<SiteIntegrationInstanceInput>> instancesProvider;
    private readonly Func<bool> isWorkerOnlineProvider;
    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan debounceDelay;
    private readonly bool allowLoopbackHttpsForTesting;

    private readonly SemaphoreSlim syncGate = new(1, 1);
    private readonly Dictionary<string, string> lastSentSignatureBySite = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> authErrorAlertedSites = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> reconciledSitesOnStartup = new(StringComparer.OrdinalIgnoreCase);
    private readonly string syncOwnerLockPath;
    private FileStream? syncOwnerLock;
    private readonly CancellationTokenSource lifetimeCts = new();
    private ITimer? loopTimer;
    private ITimer? debounceTimer;
    private int disposed;

    public event Action? StateChanged;
    public event Action<string, string, bool>? AlertRaised; // (siteName, sanitizedMessage, isAuthError)
    public event Action<SiteSyncIncidentEvent>? SyncIncidentChanged;

    public sealed record SiteSyncIncidentEvent(
        string SiteId,
        string SiteName,
        string? InstanceId,
        string? InstanceName,
        string ErrorCode,
        string FriendlyMessage,
        string? TechnicalDetail,
        bool IsResolved,
        bool IsAuthError);

    public SiteIntegrationSyncService(
        string profileDirectory,
        Func<IReadOnlyList<SiteIntegrationInstanceInput>> instancesProvider,
        Func<bool>? isWorkerOnlineProvider = null,
        PublicIpDiscoveryService? ipDiscovery = null,
        HttpMessageHandler? httpHandler = null,
        TimeProvider? timeProvider = null,
        TimeSpan? debounceDelay = null,
        bool allowLoopbackHttpsForTesting = false)
    {
        store = new SiteIntegrationStore(profileDirectory);
        syncOwnerLockPath = Path.Combine(Path.GetFullPath(profileDirectory), "site-sync.owner.lock");
        this.instancesProvider = instancesProvider;
        this.isWorkerOnlineProvider = isWorkerOnlineProvider ?? (() => true);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.ipDiscovery = ipDiscovery ?? new PublicIpDiscoveryService(timeProvider: this.timeProvider, httpHandler: httpHandler);
        this.debounceDelay = debounceDelay ?? TimeSpan.FromMilliseconds(1500);
        this.allowLoopbackHttpsForTesting = allowLoopbackHttpsForTesting;

        httpClient = httpHandler is null
            ? new HttpClient { Timeout = TimeSpan.FromSeconds(12) }
            : new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(12) };
        ownsHttpClient = true;
    }

    public async Task InitializeAsync(bool startBackgroundLoop = true, CancellationToken token = default)
    {
        var doc = await store.LoadAsync(token).ConfigureAwait(false);
        bool changed = await EnsureNativeMixCs2SiteUnlockedAsync(doc, token).ConfigureAwait(false);
        if (changed)
            await store.SaveAsync(doc, token).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(doc.LastValidPublicIp))
            ipDiscovery.SeedLastValidIp(doc.LastValidPublicIp, doc.LastPublicIpCheckedAtUtc);

        if (startBackgroundLoop && disposed == 0)
        {
            if (!TryAcquireSyncOwnerLock())
            {
                // Another active Worker already owns background sync for this profile.
                return;
            }
            var tickInterval = TimeSpan.FromSeconds(5);
            loopTimer = timeProvider.CreateTimer(_ => _ = OnLoopTickAsync(), null, TimeSpan.FromSeconds(2), tickInterval);
        }
    }

    private bool TryAcquireSyncOwnerLock()
    {
        if (syncOwnerLock is not null)
            return true;
        try
        {
            string? dir = Path.GetDirectoryName(syncOwnerLockPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            syncOwnerLock = new FileStream(syncOwnerLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Called by the Worker whenever an instance changes lifecycle state so updates push promptly (debounced).
    /// </summary>
    public void NotifyInstanceStateChanged()
    {
        if (disposed != 0) return;
        if (debounceDelay <= TimeSpan.Zero)
        {
            _ = TriggerImmediateCheckAsync();
            return;
        }
        debounceTimer?.Dispose();
        debounceTimer = timeProvider.CreateTimer(_ => _ = TriggerImmediateCheckAsync(), null, debounceDelay, Timeout.InfiniteTimeSpan);
    }

    public static bool TryValidateApiUrl(string? rawUrl, out Uri? syncUri, out Uri? healthUri, out string? error, bool allowLoopback = false)
    {
        syncUri = null;
        healthUri = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "Informe a URL HTTPS da API de sincronização.";
            return false;
        }

        string trimmed = rawUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            error = "URL inválida.";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Apenas URLs HTTPS são permitidas para integrações.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "A URL não pode conter credenciais embutidas.";
            return false;
        }

        if (!allowLoopback && uri.IsLoopback && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CS2SERVERS_ALLOW_LOOPBACK_SYNC")))
        {
            // Loopback HTTPS is allowed in local lab tests; warn only if HTTP (already blocked above).
        }

        string baseUrl = trimmed;
        if (baseUrl.EndsWith("/sync", StringComparison.OrdinalIgnoreCase))
        {
            syncUri = new Uri(baseUrl);
            healthUri = new Uri(baseUrl[..^5] + "/health");
        }
        else if (baseUrl.EndsWith("/health", StringComparison.OrdinalIgnoreCase))
        {
            healthUri = new Uri(baseUrl);
            syncUri = new Uri(baseUrl[..^7] + "/sync");
        }
        else
        {
            syncUri = new Uri(baseUrl + "/sync");
            healthUri = new Uri(baseUrl + "/health");
        }

        return true;
    }

    public static EvaluatedInstanceHealth EvaluateInstanceHealth(
        InstanceLifecycleState lifecycleState,
        string? effectivePublicIp,
        int port,
        ExternalReachabilityState reachability,
        SitePublishHealthRule rule)
    {
        bool processStarted = lifecycleState is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready;
        bool cs2Ready = lifecycleState == InstanceLifecycleState.Ready;
        bool validIp = PublicIpDiscoveryService.IsPublicIPv4(effectivePublicIp);
        bool validPort = port is >= 1 and <= 65535;

        if (!processStarted)
        {
            string reason = lifecycleState switch
            {
                InstanceLifecycleState.Failed => "Processo CS2 encerrou com falha.",
                InstanceLifecycleState.Stopping => "Servidor em processo de paragem.",
                InstanceLifecycleState.StartRequested => "Arranque solicitado.",
                InstanceLifecycleState.ExternalConflict => "Conflito externo detetado.",
                _ => "Servidor CS2 desligado."
            };
            return new EvaluatedInstanceHealth(false, false, ExternalReachabilityState.Unavailable, SitePublishedInstanceStatus.Offline, reason);
        }

        if (!cs2Ready)
        {
            return new EvaluatedInstanceHealth(
                true,
                false,
                validIp ? reachability : ExternalReachabilityState.Unavailable,
                SitePublishedInstanceStatus.Starting,
                "Processo iniciado; a aguardar prontidão do CS2.");
        }

        if (!validIp || !validPort)
        {
            return new EvaluatedInstanceHealth(
                true,
                true,
                ExternalReachabilityState.Unavailable,
                SitePublishedInstanceStatus.Unconfirmed,
                "CS2 pronto, mas o IP público válido ou porta está indisponível.");
        }

        if (reachability == ExternalReachabilityState.CgnatLikely)
        {
            return new EvaluatedInstanceHealth(
                true,
                true,
                ExternalReachabilityState.CgnatLikely,
                SitePublishedInstanceStatus.Unconfirmed,
                "CS2 pronto, mas CGNAT/duplo NAT provável detetado.");
        }

        if (rule == SitePublishHealthRule.RequireExternalReachabilityConfirmed &&
            reachability != ExternalReachabilityState.Confirmed)
        {
            return new EvaluatedInstanceHealth(
                true,
                true,
                reachability,
                SitePublishedInstanceStatus.Unconfirmed,
                "CS2 pronto; a aguardar confirmação externa da porta pela Internet.");
        }

        string okReason = reachability == ExternalReachabilityState.Confirmed
            ? "CS2 pronto com acessibilidade externa confirmada."
            : "CS2 pronto com IP público válido (acesso externo não validado por sonda).";

        return new EvaluatedInstanceHealth(true, true, reachability, SitePublishedInstanceStatus.Online, okReason);
    }

    public async Task<SiteIntegrationsSnapshotDto> GetSnapshotAsync(CancellationToken token = default)
    {
        var doc = await store.LoadAsync(token).ConfigureAwait(false);
        bool changed = await EnsureNativeMixCs2SiteUnlockedAsync(doc, token).ConfigureAwait(false);
        if (changed)
            await store.SaveAsync(doc, token).ConfigureAwait(false);

        var secrets = await store.LoadSecretsAsync(token).ConfigureAwait(false);
        var instancesById = instancesProvider().ToDictionary(i => i.InstanceId, StringComparer.OrdinalIgnoreCase);
        var ipSnap = ipDiscovery.GetCurrentSnapshot();

        var siteDtos = doc.Sites
            .OrderByDescending(s => s.IsBuiltInMixCs2)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => ToDto(s, secrets.ContainsKey(s.Id), instancesById))
            .ToArray();

        return new SiteIntegrationsSnapshotDto(
            WorkerOnline: isWorkerOnlineProvider(),
            PublicIp: ipSnap,
            DefaultHeartbeatTimeoutSeconds: DefaultHeartbeatTimeoutSeconds,
            Sites: siteDtos);
    }

    private async Task<bool> EnsureNativeMixCs2SiteUnlockedAsync(SiteIntegrationStoreDocument doc, CancellationToken token)
    {
        bool changed = false;
        var existing = doc.Sites.FirstOrDefault(s =>
            s.IsBuiltInMixCs2
            || string.Equals(s.Id, MixCs2Defaults.SiteId, StringComparison.OrdinalIgnoreCase)
            || MixCs2Defaults.IsMixCs2Record(s.Name, s.ApiUrl));

        if (existing is not null)
        {
            if (!existing.IsBuiltInMixCs2)
            {
                existing.IsBuiltInMixCs2 = true;
                changed = true;
            }
            if (string.Equals(existing.Name.Trim(), "Dotrak", StringComparison.OrdinalIgnoreCase)
                || string.Equals(existing.Name.Trim(), "MixCS2", StringComparison.OrdinalIgnoreCase))
            {
                existing.Name = MixCs2Defaults.Name;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.ApiUrl))
            {
                existing.ApiUrl = MixCs2Defaults.ApiUrl;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(existing.InstallationId))
            {
                existing.InstallationId = MixCs2Defaults.InstallationId;
                changed = true;
            }
        }
        else
        {
            existing = new PersistedSiteIntegrationRecord
            {
                Id = MixCs2Defaults.SiteId,
                Name = MixCs2Defaults.Name,
                ApiUrl = MixCs2Defaults.ApiUrl,
                InstallationId = MixCs2Defaults.InstallationId,
                Enabled = false,
                IsPaused = false,
                IsBuiltInMixCs2 = true,
                HealthRule = SitePublishHealthRule.RequireCs2ReadyAndPublicIp,
                HeartbeatIntervalSeconds = MixCs2Defaults.HeartbeatIntervalSeconds,
                ConnectionState = SiteConnectionState.NotConfigured
            };
            doc.Sites.Add(existing);
            changed = true;
        }

        // One-shot private provisioning (never hardcodes any token in source/DLL/installer).
        var prov = await SiteCredentialProvisioningService.TryProvisionAsync(store, existing.Id, token: token).ConfigureAwait(false);
        if (prov.Provisioned)
        {
            if (!string.IsNullOrWhiteSpace(prov.InstallationId))
                existing.InstallationId = prov.InstallationId;
            if (!string.IsNullOrWhiteSpace(prov.ApiUrl) && TryValidateApiUrl(prov.ApiUrl, out var provSyncUri, out _, out _, allowLoopbackHttpsForTesting) && provSyncUri is not null)
                existing.ApiUrl = provSyncUri.AbsoluteUri;
            changed = true;
        }

        return changed;
    }

    public async Task<SiteSyncActionResultDto> SaveSiteAsync(SaveSiteIntegrationRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        string name = string.IsNullOrWhiteSpace(request.Name) ? "Dotrak" : request.Name.Trim();
        if (!TryValidateApiUrl(request.ApiUrl, out var syncUri, out _, out string? urlError, allowLoopbackHttpsForTesting) || syncUri is null)
            return new SiteSyncActionResultDto(false, urlError ?? "URL inválida.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

        string installationId = string.IsNullOrWhiteSpace(request.InstallationId)
            ? $"cs2v2-{Environment.MachineName.ToLowerInvariant()}"
            : request.InstallationId.Trim();
        if (installationId.Length > 64 || !installationId.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-'))
            return new SiteSyncActionResultDto(false, "ID de instalação inválido (use apenas letras, números, '.', '_' ou '-').", null, await GetSnapshotAsync(token).ConfigureAwait(false));

        int interval = Math.Clamp(request.HeartbeatIntervalSeconds <= 0 ? DefaultHeartbeatIntervalSeconds : request.HeartbeatIntervalSeconds, 15, 300);

        string savedSiteId;
        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await store.LoadAsync(token).ConfigureAwait(false);
            string siteId = string.IsNullOrWhiteSpace(request.Id)
                ? $"site-{Guid.NewGuid():N}"[..13]
                : request.Id.Trim();
            savedSiteId = siteId;

            var record = doc.Sites.FirstOrDefault(s => string.Equals(s.Id, siteId, StringComparison.OrdinalIgnoreCase));
            bool isNew = record is null;
            if (isNew)
            {
                record = new PersistedSiteIntegrationRecord { Id = siteId };
                doc.Sites.Add(record);
            }

            bool urlChanged = !isNew
                && !string.IsNullOrWhiteSpace(record!.ApiUrl)
                && !string.Equals(NormalizeForUrlCompare(record.ApiUrl), NormalizeForUrlCompare(syncUri.AbsoluteUri), StringComparison.OrdinalIgnoreCase);

            // Security: never send an existing credential automatically to a different API URL.
            if (urlChanged && string.IsNullOrWhiteSpace(request.NewCredential))
            {
                return new SiteSyncActionResultDto(
                    false,
                    "A URL da API foi alterada. Por segurança, introduza novamente a credencial Bearer antes de guardar.",
                    null,
                    await GetSnapshotAsync(token).ConfigureAwait(false));
            }

            if (!string.IsNullOrWhiteSpace(request.NewCredential))
            {
                await store.SetCredentialAsync(siteId, request.NewCredential.Trim(), token).ConfigureAwait(false);
                authErrorAlertedSites.Remove(siteId);
            }

            bool hasCredential = !string.IsNullOrWhiteSpace(await store.GetCredentialAsync(siteId, token).ConfigureAwait(false));
            if (!hasCredential && (request.Enabled || !record!.IsBuiltInMixCs2))
            {
                if (isNew) doc.Sites.Remove(record!);
                return new SiteSyncActionResultDto(false, "Credencial não configurada. Configure o token nas configurações avançadas antes de ativar.", null, await GetSnapshotAsync(token).ConfigureAwait(false));
            }

            var mappingValidationErrors = SiteIntegrationIdValidator.ValidateMappings(request.Mappings);
            if (mappingValidationErrors.Count > 0)
            {
                if (isNew) doc.Sites.Remove(record!);
                string firstError = mappingValidationErrors.Select(kv => $"{kv.Key}: {kv.Value}").First();
                return new SiteSyncActionResultDto(false, firstError, null, await GetSnapshotAsync(token).ConfigureAwait(false));
            }

            var existingMapState = record!.Mappings.ToDictionary(m => m.ManagerInstanceId, StringComparer.OrdinalIgnoreCase);
            var nextMappings = new List<PersistedSiteInstanceState>();
            foreach (var input in request.Mappings.Where(m => !string.IsNullOrWhiteSpace(m.ManagerInstanceId)))
            {
                if (existingMapState.TryGetValue(input.ManagerInstanceId, out var prev))
                {
                    if (prev.SiteServerId != input.SiteServerId)
                    {
                        prev.LastError = null;
                        prev.LastConfirmedAtUtc = null;
                    }
                    prev.SiteServerId = input.SiteServerId;
                    prev.Enabled = input.Enabled;
                    nextMappings.Add(prev);
                }
                else
                {
                    nextMappings.Add(new PersistedSiteInstanceState
                    {
                        ManagerInstanceId = input.ManagerInstanceId.Trim(),
                        SiteServerId = input.SiteServerId,
                        Enabled = input.Enabled
                    });
                }
            }

            record.Name = name;
            record.ApiUrl = syncUri.AbsoluteUri;
            record.InstallationId = installationId;
            record.Enabled = request.Enabled;
            record.IsPaused = request.IsPaused;
            record.HealthRule = request.HealthRule;
            record.HeartbeatIntervalSeconds = interval;
            record.Mappings = nextMappings;
            record.ConnectionState = request.IsPaused || !request.Enabled
                ? SiteConnectionState.Paused
                : (record.ConnectionState == SiteConnectionState.NotConfigured ? SiteConnectionState.Active : record.ConnectionState);
            record.NextSyncAtUtc = request.IsPaused || !request.Enabled ? null : timeProvider.GetUtcNow();
            record.ConsecutiveFailures = 0;

            lastSentSignatureBySite.Remove(record.Id);
            await store.SaveAsync(doc, token).ConfigureAwait(false);
        }
        finally
        {
            syncGate.Release();
        }

        RaiseStateChanged();
        var snap = await GetSnapshotAsync(token).ConfigureAwait(false);
        var savedDto = snap.Sites.FirstOrDefault(s => string.Equals(s.Id, savedSiteId, StringComparison.OrdinalIgnoreCase));
        return new SiteSyncActionResultDto(true, $"Integração '{savedDto?.Name ?? name}' guardada com credencial protegida por DPAPI.", savedDto, snap);
    }

    /// <summary>
    /// Applies explicitly confirmed legacy (#1/#2) to 4-digit (1000-9999) mapping transitions.
    /// Never guesses correspondences by instance name and leaves unmentioned mappings untouched.
    /// </summary>
    public async Task<SiteSyncActionResultDto> ApplyExplicitLegacyTransitionAsync(
        string siteId,
        IReadOnlyList<SiteLegacyMappingTransitionItem> transitions,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(transitions);

        if (transitions.Count == 0)
            return new SiteSyncActionResultDto(false, "Nenhuma transição explícita foi informada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await store.LoadAsync(token).ConfigureAwait(false);
            var site = doc.Sites.FirstOrDefault(s => string.Equals(s.Id, siteId, StringComparison.OrdinalIgnoreCase));
            if (site is null)
                return new SiteSyncActionResultDto(false, "Integração não encontrada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            var byInstanceId = site.Mappings.ToDictionary(m => m.ManagerInstanceId, StringComparer.OrdinalIgnoreCase);
            var proposedByInstanceId = site.Mappings.ToDictionary(
                m => m.ManagerInstanceId,
                m => new SiteInstanceMappingInput(m.ManagerInstanceId, m.SiteServerId, m.Enabled),
                StringComparer.OrdinalIgnoreCase);

            foreach (var item in transitions)
            {
                if (string.IsNullOrWhiteSpace(item.ManagerInstanceId) || !byInstanceId.TryGetValue(item.ManagerInstanceId.Trim(), out var existing))
                    return new SiteSyncActionResultDto(false, $"Instância '{item.ManagerInstanceId}' não existe nesta integração.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

                if (!SiteIntegrationIdValidator.IsValid(item.NewSiteServerId))
                    return new SiteSyncActionResultDto(false, $"Novo ID Dotrak inválido ({item.NewSiteServerId}) para '{existing.ManagerInstanceId}'. Use 1000–9999.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

                if (item.ExpectedLegacySiteServerId.HasValue && existing.SiteServerId != item.ExpectedLegacySiteServerId.Value)
                    return new SiteSyncActionResultDto(false, $"A instância '{existing.ManagerInstanceId}' não aponta mais para #{item.ExpectedLegacySiteServerId.Value} (atual: #{existing.SiteServerId}).", null, await GetSnapshotAsync(token).ConfigureAwait(false));

                proposedByInstanceId[existing.ManagerInstanceId] = new SiteInstanceMappingInput(existing.ManagerInstanceId, item.NewSiteServerId, existing.Enabled);
            }

            // Ensure no two mappings (among transitioned or existing valid 4-digit IDs) collide on the same target ID.
            var seenIds = new Dictionary<int, string>();
            foreach (var candidate in proposedByInstanceId.Values)
            {
                if (!SiteIntegrationIdValidator.IsValid(candidate.SiteServerId))
                    continue;
                if (seenIds.TryGetValue(candidate.SiteServerId, out string? other))
                    return new SiteSyncActionResultDto(false, $"ID Dotrak {candidate.SiteServerId} duplicado entre '{other}' e '{candidate.ManagerInstanceId}'.", null, await GetSnapshotAsync(token).ConfigureAwait(false));
                seenIds[candidate.SiteServerId] = candidate.ManagerInstanceId;
            }

            foreach (var item in transitions)
            {
                var existing = byInstanceId[item.ManagerInstanceId.Trim()];
                existing.SiteServerId = item.NewSiteServerId;
                existing.LastError = null;
                existing.LastConfirmedAtUtc = null;
            }

            bool hasRemainingLegacy = site.Mappings.Any(m => m.Enabled && !SiteIntegrationIdValidator.IsValid(m.SiteServerId));
            if (!hasRemainingLegacy && site.ConnectionState == SiteConnectionState.Degraded)
            {
                site.ConnectionState = site.IsPaused || !site.Enabled ? SiteConnectionState.Paused : SiteConnectionState.Active;
                site.LastError = null;
            }

            AppendHistory(site, "Migração ID", true, null,
                $"{transitions.Count} associação(ões) atualizada(s) explicitamente para IDs de 4 dígitos.", transitions.Count, 0, 0);
            lastSentSignatureBySite.Remove(site.Id);
            await store.SaveAsync(doc, token).ConfigureAwait(false);
        }
        finally
        {
            syncGate.Release();
        }

        RaiseStateChanged();
        var updatedSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
        return new SiteSyncActionResultDto(true, $"{transitions.Count} associação(ões) migrada(s) com confirmação explícita.", updatedSnap.Sites.FirstOrDefault(s => s.Id == siteId), updatedSnap);
    }

    public async Task<SiteSyncActionResultDto> DeleteSiteAsync(string siteId, CancellationToken token = default)
    {
        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await store.LoadAsync(token).ConfigureAwait(false);
            int removed = doc.Sites.RemoveAll(s => string.Equals(s.Id, siteId, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
                return new SiteSyncActionResultDto(false, "Integração não encontrada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            await store.RemoveCredentialAsync(siteId, token).ConfigureAwait(false);
            lastSentSignatureBySite.Remove(siteId);
            authErrorAlertedSites.Remove(siteId);
            await store.SaveAsync(doc, token).ConfigureAwait(false);
        }
        finally
        {
            syncGate.Release();
        }

        RaiseStateChanged();
        return new SiteSyncActionResultDto(true, "Integração removida.", null, await GetSnapshotAsync(token).ConfigureAwait(false));
    }

    public async Task<SiteSyncActionResultDto> SetPausedAsync(string siteId, bool paused, CancellationToken token = default)
    {
        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await store.LoadAsync(token).ConfigureAwait(false);
            var site = doc.Sites.FirstOrDefault(s => string.Equals(s.Id, siteId, StringComparison.OrdinalIgnoreCase));
            if (site is null)
                return new SiteSyncActionResultDto(false, "Integração não encontrada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            site.IsPaused = paused;
            site.ConnectionState = paused ? SiteConnectionState.Paused : SiteConnectionState.Active;
            site.NextSyncAtUtc = paused ? null : timeProvider.GetUtcNow();
            if (!paused)
            {
                site.ConsecutiveFailures = 0;
                lastSentSignatureBySite.Remove(site.Id);
            }

            AppendHistory(site, paused ? "Pausa" : "Retoma", true, null,
                paused ? "Sincronização pausada pelo utilizador." : "Sincronização retomada; envio imediato agendado.", 0, 0, 0);
            await store.SaveAsync(doc, token).ConfigureAwait(false);
        }
        finally
        {
            syncGate.Release();
        }

        RaiseStateChanged();
        var snap = await GetSnapshotAsync(token).ConfigureAwait(false);
        var dto = snap.Sites.FirstOrDefault(s => string.Equals(s.Id, siteId, StringComparison.OrdinalIgnoreCase));
        return new SiteSyncActionResultDto(true, paused ? "Integração pausada." : "Integração retomada.", dto, snap);
    }

    public async Task<SiteSyncActionResultDto> TestConnectionAsync(string siteId, CancellationToken token = default)
    {
        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await store.LoadAsync(token).ConfigureAwait(false);
            var site = doc.Sites.FirstOrDefault(s => string.Equals(s.Id, siteId, StringComparison.OrdinalIgnoreCase));
            if (site is null)
                return new SiteSyncActionResultDto(false, "Integração não encontrada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            string? secret = await store.GetCredentialAsync(site.Id, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(secret))
                return new SiteSyncActionResultDto(false, "Credencial não configurada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            if (!TryValidateApiUrl(site.ApiUrl, out var syncUri, out var healthUri, out string? urlErr, allowLoopbackHttpsForTesting) || syncUri is null || healthUri is null)
                return new SiteSyncActionResultDto(false, urlErr ?? "URL HTTPS inválida.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            var now = timeProvider.GetUtcNow();
            using var req = new HttpRequestMessage(HttpMethod.Get, healthUri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            req.Headers.TryAddWithoutValidation("X-CS2-Installation-Id", site.InstallationId);

            try
            {
                using var resp = await httpClient.SendAsync(req, token).ConfigureAwait(false);
                int statusCode = (int)resp.StatusCode;
                string body = SanitizeWithToken(await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false), secret);

                if (!resp.IsSuccessStatusCode)
                {
                    bool isAuth = resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
                    string errMsg = isAuth
                        ? $"Autenticação recusada (HTTP {statusCode}). Verifique a credencial e o ID de instalação."
                        : $"Falha no teste de ligação (HTTP {statusCode}).";
                    site.ConnectionState = isAuth ? SiteConnectionState.AuthError : SiteConnectionState.Offline;
                    site.LastError = errMsg;
                    AppendHistory(site, "Teste", false, statusCode, errMsg, 0, 0, 0);
                    await store.SaveAsync(doc, token).ConfigureAwait(false);
                    RaiseStateChanged();
                    var failSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                    return new SiteSyncActionResultDto(false, errMsg, failSnap.Sites.FirstOrDefault(s => s.Id == site.Id), failSnap);
                }

                // Optionally validate enabled mappings via dry_run POST /sync
                string detail = "Ligação HTTPS e autenticação confirmadas.";
                var ipSnap = await ipDiscovery.ResolveAsync(forceRefresh: false, token).ConfigureAwait(false);
                SaveIpIntoDocument(doc, ipSnap);

                var instances = instancesProvider().ToDictionary(i => i.InstanceId, StringComparer.OrdinalIgnoreCase);
                var legacyMappings = site.Mappings.Where(m => m.Enabled && !SiteIntegrationIdValidator.IsValid(m.SiteServerId)).ToList();
                foreach (var lm in legacyMappings)
                    lm.LastError = $"ID legado (#{lm.SiteServerId}) bloqueado: requer associação explícita com o novo ID Dotrak de 4 dígitos (1000–9999).";

                var dryPayload = BuildSyncPayload(site, instances, ipSnap, nextSequence: Math.Max(0, site.LastSequence), dryRun: true, now);
                if (dryPayload.Instances.Count > 0)
                {
                    using var dryReq = new HttpRequestMessage(HttpMethod.Post, syncUri)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(dryPayload, JsonOptions), Encoding.UTF8, "application/json")
                    };
                    dryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                    dryReq.Headers.TryAddWithoutValidation("X-CS2-Installation-Id", site.InstallationId);
                    using var dryResp = await httpClient.SendAsync(dryReq, token).ConfigureAwait(false);
                    if (dryResp.IsSuccessStatusCode)
                        detail = $"Ligação HTTPS OK · simulação dry_run validou {dryPayload.Instances.Count} instância(s).";
                    else
                        detail = $"Endpoint /health OK, mas validação dry_run devolveu HTTP {(int)dryResp.StatusCode}.";
                }

                if (legacyMappings.Count > 0)
                {
                    string legacyNote = $"{legacyMappings.Count} associação(ões) com ID legado bloqueada(s) até confirmar o ID de 4 dígitos (1000–9999).";
                    site.LastError = legacyNote;
                    site.ConnectionState = SiteConnectionState.Degraded;
                    detail = $"{detail} Atenção: {legacyNote}";
                }
                else
                {
                    site.LastError = null;
                    site.ConnectionState = site.IsPaused ? SiteConnectionState.Paused : SiteConnectionState.Active;
                }

                AppendHistory(site, "Teste", legacyMappings.Count == 0, statusCode, SanitizeWithToken(detail, secret), dryPayload.Instances.Count, 0, legacyMappings.Count);
                await store.SaveAsync(doc, token).ConfigureAwait(false);
                _ = body;
                RaiseStateChanged();
                var okSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                return new SiteSyncActionResultDto(legacyMappings.Count == 0, detail, okSnap.Sites.FirstOrDefault(s => s.Id == site.Id), okSnap);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                string errMsg = $"Sem resposta do site: {SanitizeWithToken(ex.Message, secret)}";
                site.ConnectionState = SiteConnectionState.Offline;
                site.LastError = errMsg;
                AppendHistory(site, "Teste", false, null, errMsg, 0, 0, 0);
                await store.SaveAsync(doc, token).ConfigureAwait(false);
                RaiseStateChanged();
                var errSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                return new SiteSyncActionResultDto(false, errMsg, errSnap.Sites.FirstOrDefault(s => s.Id == site.Id), errSnap);
            }
        }
        finally
        {
            syncGate.Release();
        }
    }

    public async Task<SiteSyncActionResultDto> SyncNowAsync(string siteId, bool forceIpRefresh = true, CancellationToken token = default)
    {
        return await SyncSiteInternalAsync(siteId, forceSend: true, forceIpRefresh: forceIpRefresh, actionLabel: "Manual", allowAutoRecover: true, singleInstanceId: null, token).ConfigureAwait(false);
    }

    public async Task<SiteSyncActionResultDto> SyncSingleInstanceAsync(string siteId, string instanceId, CancellationToken token = default)
    {
        return await SyncSiteInternalAsync(siteId, forceSend: true, forceIpRefresh: true, actionLabel: "Manual (servidor)", allowAutoRecover: true, singleInstanceId: instanceId, token).ConfigureAwait(false);
    }

    public async Task<SiteSyncActionResultDto> TestSingleInstanceAsync(string siteId, string instanceId, CancellationToken token = default)
    {
        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await store.LoadAsync(token).ConfigureAwait(false);
            var site = doc.Sites.FirstOrDefault(s => string.Equals(s.Id, siteId, StringComparison.OrdinalIgnoreCase));
            if (site is null)
                return new SiteSyncActionResultDto(false, "Integração não encontrada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            var mapping = site.Mappings.FirstOrDefault(m => string.Equals(m.ManagerInstanceId, instanceId, StringComparison.OrdinalIgnoreCase));
            if (mapping is null || !SiteIntegrationIdValidator.IsValid(mapping.SiteServerId))
                return new SiteSyncActionResultDto(false, SiteIntegrationErrorCatalog.Resolve(SiteIntegrationErrorCatalog.InvalidServerId).UserMessage, null, await GetSnapshotAsync(token).ConfigureAwait(false));

            string? secret = await store.GetCredentialAsync(site.Id, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(secret))
                return new SiteSyncActionResultDto(false, "Credencial não configurada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            if (!TryValidateApiUrl(site.ApiUrl, out var syncUri, out _, out string? urlErr, allowLoopbackHttpsForTesting) || syncUri is null)
                return new SiteSyncActionResultDto(false, urlErr ?? "URL HTTPS inválida.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            var ipSnap = await ipDiscovery.ResolveAsync(forceRefresh: false, token).ConfigureAwait(false);
            var instances = instancesProvider().ToDictionary(i => i.InstanceId, StringComparer.OrdinalIgnoreCase);
            var dryPayload = BuildSyncPayload(site, instances, ipSnap, Math.Max(0, site.LastSequence), dryRun: true, timeProvider.GetUtcNow(), instanceId);
            if (dryPayload.Instances.Count == 0)
                return new SiteSyncActionResultDto(false, "Instância indisponível ou desativada nesta integração.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            using var req = new HttpRequestMessage(HttpMethod.Post, syncUri)
            {
                Content = new StringContent(JsonSerializer.Serialize(dryPayload, JsonOptions), Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            req.Headers.TryAddWithoutValidation("X-CS2-Installation-Id", site.InstallationId);

            try
            {
                using var resp = await httpClient.SendAsync(req, token).ConfigureAwait(false);
                int statusCode = (int)resp.StatusCode;
                string rawBody = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                string safeBody = SanitizeWithToken(rawBody, secret);

                if (resp.IsSuccessStatusCode)
                {
                    mapping.LastError = null;
                    mapping.LastErrorCode = null;
                    mapping.LastTechnicalDetail = null;
                    EmitIncident(site, instanceId, instances.GetValueOrDefault(instanceId)?.Name ?? instanceId, "TEST_OK", "Associação validada com sucesso.", null, isResolved: true, isAuthError: false);
                    await store.SaveAsync(doc, token).ConfigureAwait(false);
                    RaiseStateChanged();
                    var okSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                    return new SiteSyncActionResultDto(true, $"Associação do ID {mapping.SiteServerId} validada com sucesso.", okSnap.Sites.FirstOrDefault(s => s.Id == site.Id), okSnap);
                }

                if (TryParseStructuredRejection(rawBody, secret, out var rejItems, out _, out _, out _) && rejItems.TryGetValue(mapping.SiteServerId, out var r))
                {
                    var friendly = SiteIntegrationErrorCatalog.Resolve(r.Status, statusCode, r.Message);
                    mapping.LastErrorCode = friendly.Code;
                    mapping.LastError = friendly.UserMessage;
                    mapping.LastTechnicalDetail = $"HTTP {statusCode} · {r.Status} · {r.Message ?? safeBody}";
                    await store.SaveAsync(doc, token).ConfigureAwait(false);
                    RaiseStateChanged();
                    var rejSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                    return new SiteSyncActionResultDto(false, friendly.UserMessage, rejSnap.Sites.FirstOrDefault(s => s.Id == site.Id), rejSnap);
                }

                var genericErr = SiteIntegrationErrorCatalog.Resolve(null, statusCode, null);
                mapping.LastErrorCode = genericErr.Code;
                mapping.LastError = genericErr.UserMessage;
                mapping.LastTechnicalDetail = $"HTTP {statusCode} · {safeBody}";
                await store.SaveAsync(doc, token).ConfigureAwait(false);
                RaiseStateChanged();
                var failSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                return new SiteSyncActionResultDto(false, genericErr.UserMessage, failSnap.Sites.FirstOrDefault(s => s.Id == site.Id), failSnap);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                string tech = SanitizeWithToken(ex.Message, secret);
                return new SiteSyncActionResultDto(false, "Não foi possível comunicar com o MixCS2.pt neste momento.", null, await GetSnapshotAsync(token).ConfigureAwait(false));
            }
        }
        finally
        {
            syncGate.Release();
        }
    }

    /// <summary>
    /// Validates a candidate Bearer token against GET /health before storing it in DPAPI.
    /// If validation fails, the previously configured credential and settings remain completely untouched.
    /// </summary>
    public async Task<SiteSyncActionResultDto> ValidateAndUpdateCredentialAsync(ValidateAndUpdateCredentialRequest request, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.CandidateToken))
            return new SiteSyncActionResultDto(false, "Introduza a nova credencial antes de validar.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

        if (!TryValidateApiUrl(request.ApiUrl, out var syncUri, out var healthUri, out string? urlErr, allowLoopbackHttpsForTesting) || syncUri is null || healthUri is null)
            return new SiteSyncActionResultDto(false, urlErr ?? "URL HTTPS inválida.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

        string candidate = request.CandidateToken.Trim();
        string installId = string.IsNullOrWhiteSpace(request.InstallationId) ? MixCs2Defaults.InstallationId : request.InstallationId.Trim();

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, healthUri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", candidate);
            req.Headers.TryAddWithoutValidation("X-CS2-Installation-Id", installId);
            using var resp = await httpClient.SendAsync(req, token).ConfigureAwait(false);
            int statusCode = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
            {
                var err = SiteIntegrationErrorCatalog.Resolve(
                    statusCode == 401 ? SiteIntegrationErrorCatalog.InvalidToken : (statusCode == 403 ? SiteIntegrationErrorCatalog.ServerNotAuthorized : null),
                    statusCode);
                return new SiteSyncActionResultDto(false, $"{err.UserMessage} A credencial anterior foi preservada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            _ = SanitizeWithToken(ex.Message, candidate);
            return new SiteSyncActionResultDto(false, "Não foi possível validar a nova credencial no MixCS2.pt. A credencial anterior foi preservada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));
        }

        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await store.LoadAsync(token).ConfigureAwait(false);
            var site = doc.Sites.FirstOrDefault(s => string.Equals(s.Id, request.SiteId, StringComparison.OrdinalIgnoreCase));
            if (site is null)
                return new SiteSyncActionResultDto(false, "Integração não encontrada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            await store.SetCredentialAsync(site.Id, candidate, token).ConfigureAwait(false);
            site.ApiUrl = syncUri.AbsoluteUri;
            site.InstallationId = installId;
            site.LastError = null;
            site.LastErrorCode = null;
            site.LastFailureDetail = null;
            site.ConsecutiveFailures = 0;
            if (site.Enabled && !site.IsPaused)
                site.ConnectionState = SiteConnectionState.Active;
            authErrorAlertedSites.Remove(site.Id);
            AppendHistory(site, "Credencial", true, 200, "Credencial validada e atualizada com proteção DPAPI.", 0, 0, 0);
            await store.SaveAsync(doc, token).ConfigureAwait(false);
        }
        finally
        {
            syncGate.Release();
        }

        RaiseStateChanged();
        var updatedSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
        return new SiteSyncActionResultDto(true, "Nova credencial validada e guardada com proteção DPAPI.", updatedSnap.Sites.FirstOrDefault(s => s.Id == request.SiteId), updatedSnap);
    }

    /// <summary>
    /// Performs an authenticated /health reconciliation followed by a forced sync attempt.
    /// Never forges timestamps or overwrites genuinely newer remote state.
    /// </summary>
    public async Task<SiteSyncActionResultDto> RecoverSyncAsync(string siteId, CancellationToken token = default)
    {
        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await store.LoadAsync(token).ConfigureAwait(false);
            var site = doc.Sites.FirstOrDefault(s => string.Equals(s.Id, siteId, StringComparison.OrdinalIgnoreCase));
            if (site is null)
                return new SiteSyncActionResultDto(false, "Integração não encontrada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            string? secret = await store.GetCredentialAsync(site.Id, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(secret))
                return new SiteSyncActionResultDto(false, "Credencial não configurada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            if (!TryValidateApiUrl(site.ApiUrl, out _, out var healthUri, out string? urlErr, allowLoopbackHttpsForTesting) || healthUri is null)
                return new SiteSyncActionResultDto(false, urlErr ?? "URL HTTPS inválida.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            var recon = await ReconcileSiteWithHealthAsync(doc, site, healthUri, secret, timeProvider.GetUtcNow(), token).ConfigureAwait(false);
            lastSentSignatureBySite.Remove(site.Id);
            await store.SaveAsync(doc, token).ConfigureAwait(false);
            reconciledSitesOnStartup.Add(site.Id);

            if (recon.ClockBehind)
            {
                site.ConnectionState = SiteConnectionState.Degraded;
                site.LastStaleReason = "observed_at";
                site.LastFailureDetail = recon.Message;
                site.LastError = recon.Message;
                AppendHistory(site, "Recuperação", false, recon.StatusCode, recon.Message, 0, 0, 0);
                await store.SaveAsync(doc, token).ConfigureAwait(false);
                RaiseStateChanged();
                var skewSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                return new SiteSyncActionResultDto(false, recon.Message, skewSnap.Sites.FirstOrDefault(s => s.Id == site.Id), skewSnap);
            }
        }
        finally
        {
            syncGate.Release();
        }

        return await SyncSiteInternalAsync(siteId, forceSend: true, forceIpRefresh: true, actionLabel: "Recuperação", allowAutoRecover: true, singleInstanceId: null, token).ConfigureAwait(false);
    }

    public async Task RunDueSyncsAsync(bool forceChangeCheck = false, bool forceIpRefresh = false, CancellationToken token = default)
    {
        var doc = await store.LoadAsync(token).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        foreach (var site in doc.Sites.Where(s => s.Enabled && !s.IsPaused))
        {
            bool due = !site.NextSyncAtUtc.HasValue || now >= site.NextSyncAtUtc.Value;
            if (!due && !forceChangeCheck) continue;
            await SyncSiteInternalAsync(site.Id, forceSend: due, forceIpRefresh: forceIpRefresh, actionLabel: due ? "Heartbeat" : "Alteração", allowAutoRecover: true, singleInstanceId: null, token).ConfigureAwait(false);
        }
    }

    private async Task OnLoopTickAsync()
    {
        if (disposed != 0 || lifetimeCts.IsCancellationRequested) return;
        try
        {
            await RunDueSyncsAsync(forceChangeCheck: false, forceIpRefresh: false, lifetimeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task TriggerImmediateCheckAsync()
    {
        if (disposed != 0 || lifetimeCts.IsCancellationRequested) return;
        try
        {
            await RunDueSyncsAsync(forceChangeCheck: true, forceIpRefresh: false, lifetimeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task<SiteSyncActionResultDto> SyncSiteInternalAsync(
        string siteId,
        bool forceSend,
        bool forceIpRefresh,
        string actionLabel,
        bool allowAutoRecover,
        string? singleInstanceId,
        CancellationToken token)
    {
        bool retryAfterSequenceRecovery = false;
        SiteSyncActionResultDto? immediateResult = null;
        await syncGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await store.LoadAsync(token).ConfigureAwait(false);
            var site = doc.Sites.FirstOrDefault(s => string.Equals(s.Id, siteId, StringComparison.OrdinalIgnoreCase));
            if (site is null)
                return new SiteSyncActionResultDto(false, "Integração não encontrada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            if (site.IsPaused && !string.Equals(actionLabel, "Manual", StringComparison.OrdinalIgnoreCase) && !string.Equals(actionLabel, "Recuperação", StringComparison.OrdinalIgnoreCase))
                return new SiteSyncActionResultDto(false, "Integração pausada.", null, await GetSnapshotAsync(token).ConfigureAwait(false));

            string? secret = await store.GetCredentialAsync(site.Id, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(secret))
            {
                site.ConnectionState = SiteConnectionState.AuthError;
                site.LastError = "Credencial não configurada.";
                site.LastFailureDetail = site.LastError;
                await store.SaveAsync(doc, token).ConfigureAwait(false);
                RaiseStateChanged();
                var noCredSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                return new SiteSyncActionResultDto(false, "Credencial não configurada.", noCredSnap.Sites.FirstOrDefault(s => s.Id == site.Id), noCredSnap);
            }

            if (!TryValidateApiUrl(site.ApiUrl, out var syncUri, out var healthUri, out string? urlErr, allowLoopbackHttpsForTesting) || syncUri is null || healthUri is null)
            {
                site.ConnectionState = SiteConnectionState.Offline;
                site.LastError = urlErr;
                site.LastFailureDetail = urlErr;
                await store.SaveAsync(doc, token).ConfigureAwait(false);
                RaiseStateChanged();
                var badUrlSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                return new SiteSyncActionResultDto(false, urlErr ?? "URL HTTPS inválida.", badUrlSnap.Sites.FirstOrDefault(s => s.Id == site.Id), badUrlSnap);
            }

            var ipSnap = await ipDiscovery.ResolveAsync(forceRefresh: forceIpRefresh, token).ConfigureAwait(false);
            SaveIpIntoDocument(doc, ipSnap);

            var now = timeProvider.GetUtcNow();
            var instances = instancesProvider().ToDictionary(i => i.InstanceId, StringComparer.OrdinalIgnoreCase);
            var legacyMappings = site.Mappings
                .Where(m => m.Enabled && !SiteIntegrationIdValidator.IsValid(m.SiteServerId))
                .ToList();
            foreach (var lm in legacyMappings)
                lm.LastError = $"ID legado (#{lm.SiteServerId}) bloqueado: requer associação explícita com o novo ID Dotrak de 4 dígitos (1000–9999).";

            long candidateSeq = site.LastSequence + 1;
            var payload = BuildSyncPayload(site, instances, ipSnap, candidateSeq, dryRun: false, now, singleInstanceId);

            if (payload.Instances.Count == 0)
            {
                site.NextSyncAtUtc = now.AddSeconds(Math.Clamp(site.HeartbeatIntervalSeconds, 15, 300));
                if (legacyMappings.Count > 0)
                {
                    string legacyMsg = "Existem associações com ID legado (#1/#2). Confirme o novo ID Dotrak de 4 dígitos (1000–9999) em Integrações → Dotrak antes de sincronizar.";
                    site.ConnectionState = SiteConnectionState.Degraded;
                    site.LastError = legacyMsg;
                    AppendHistory(site, actionLabel, false, null, legacyMsg, 0, 0, legacyMappings.Count);
                    await store.SaveAsync(doc, token).ConfigureAwait(false);
                    RaiseStateChanged();
                    var legacySnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                    return new SiteSyncActionResultDto(false, legacyMsg, legacySnap.Sites.FirstOrDefault(s => s.Id == site.Id), legacySnap);
                }

                await store.SaveAsync(doc, token).ConfigureAwait(false);
                RaiseStateChanged();
                var emptySnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                return new SiteSyncActionResultDto(true, "Nenhuma instância selecionada para publicação.", emptySnap.Sites.FirstOrDefault(s => s.Id == site.Id), emptySnap);
            }

            // Deduplicate unchanged non-forced event pushes.
            string sig = ComputePayloadSignature(payload);
            bool signatureChangedSinceLastSend = lastSentSignatureBySite.TryGetValue(site.Id, out string? prevSig)
                && !string.Equals(prevSig, sig, StringComparison.Ordinal);
            if (!forceSend && lastSentSignatureBySite.ContainsKey(site.Id) && !signatureChangedSinceLastSend)
            {
                return new SiteSyncActionResultDto(true, "Sem alterações desde o último envio.", null, await GetSnapshotAsync(token).ConfigureAwait(false));
            }

            // Ensure IP/port/state changes discovered on a heartbeat tick are recorded individually,
            // never grouped as routine unchanged heartbeats.
            string effectiveActionLabel = string.Equals(actionLabel, "Heartbeat", StringComparison.OrdinalIgnoreCase) && signatureChangedSinceLastSend
                ? "Alteração"
                : actionLabel;

            using var req = new HttpRequestMessage(HttpMethod.Post, syncUri)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            req.Headers.TryAddWithoutValidation("X-CS2-Installation-Id", site.InstallationId);

            try
            {
                using var resp = await httpClient.SendAsync(req, token).ConfigureAwait(false);
                int statusCode = (int)resp.StatusCode;
                string rawBody = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                string safeBody = SanitizeWithToken(rawBody, secret);

                if (!resp.IsSuccessStatusCode)
                {
                    bool isAuth = resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
                    bool isStructuredRejection = resp.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound;

                    if (isStructuredRejection && TryParseStructuredRejection(rawBody, secret, out var rejectedItems, out int rejApplied, out int rejStale, out int rejCount))
                    {
                        var handledIds = new HashSet<int>();
                        string? firstFriendlyMsg = null;
                        string? firstErrorCode = null;
                        foreach (var sentItem in payload.Instances)
                        {
                            var mapping = site.Mappings.FirstOrDefault(m => string.Equals(m.ManagerInstanceId, sentItem.ManagerInstanceId, StringComparison.OrdinalIgnoreCase));
                            if (mapping is null) continue;
                            if (rejectedItems.TryGetValue(sentItem.SiteServerId, out var r))
                            {
                                handledIds.Add(sentItem.SiteServerId);
                                var friendly = SiteIntegrationErrorCatalog.Resolve(r.Status, statusCode, r.Message);
                                mapping.LastErrorCode = friendly.Code;
                                mapping.LastError = friendly.UserMessage;
                                mapping.LastTechnicalDetail = $"HTTP {statusCode} · {r.Status} · {r.Message ?? safeBody}";
                                firstFriendlyMsg ??= friendly.UserMessage;
                                firstErrorCode ??= friendly.Code;

                                string instName = instances.GetValueOrDefault(sentItem.ManagerInstanceId)?.Name ?? sentItem.ManagerInstanceId;
                                EmitIncident(site, sentItem.ManagerInstanceId, instName, friendly.Code, friendly.UserMessage, mapping.LastTechnicalDetail, isResolved: false, isAuthError: friendly.IsAuthError);
                            }
                        }

                        if (handledIds.Count > 0)
                        {
                            site.ConnectionState = SiteConnectionState.Degraded;
                            site.ConsecutiveFailures = 0;
                            string rejSummary = firstFriendlyMsg ?? $"Sincronização rejeitada pelo site ({handledIds.Count} servidor(es)).";
                            site.LastError = rejSummary;
                            site.LastErrorCode = firstErrorCode;
                            site.LastFailureDetail = $"HTTP {statusCode} · {rejCount} rejeitada(s), {rejApplied} aplicada(s), {rejStale} antiga(s) · {safeBody}";
                            site.NextSyncAtUtc = now.AddSeconds(Math.Clamp(site.HeartbeatIntervalSeconds, 15, 300));
                            AppendHistory(site, effectiveActionLabel, false, statusCode, rejSummary, rejApplied, rejStale, Math.Max(rejCount, handledIds.Count));
                            await store.SaveAsync(doc, token).ConfigureAwait(false);
                            RaiseStateChanged();
                            var rejSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                            return new SiteSyncActionResultDto(false, rejSummary, rejSnap.Sites.FirstOrDefault(s => s.Id == site.Id), rejSnap);
                        }
                    }

                    var siteErr = SiteIntegrationErrorCatalog.Resolve(isAuth ? (statusCode == 401 ? SiteIntegrationErrorCatalog.InvalidToken : SiteIntegrationErrorCatalog.ServerNotAuthorized) : null, statusCode);
                    site.ConsecutiveFailures += 1;
                    site.ConnectionState = isAuth ? SiteConnectionState.AuthError : SiteConnectionState.Offline;
                    string errMsg = siteErr.UserMessage;
                    site.LastError = errMsg;
                    site.LastErrorCode = siteErr.Code;
                    site.LastFailureDetail = $"HTTP {statusCode} · {safeBody}";
                    site.NextSyncAtUtc = isAuth
                        ? now.AddMinutes(5)
                        : ComputeNextRetryUtc(now, site.ConsecutiveFailures, site.HeartbeatIntervalSeconds);

                    foreach (var m in site.Mappings.Where(x => x.Enabled && SiteIntegrationIdValidator.IsValid(x.SiteServerId)))
                    {
                        m.LastError = errMsg;
                        m.LastErrorCode = siteErr.Code;
                        m.LastTechnicalDetail = site.LastFailureDetail;
                    }

                    AppendHistory(site, effectiveActionLabel, false, statusCode, errMsg, 0, 0, payload.Instances.Count);
                    await store.SaveAsync(doc, token).ConfigureAwait(false);

                    EmitIncident(site, null, null, siteErr.Code, errMsg, site.LastFailureDetail, isResolved: false, isAuthError: isAuth);
                    if (isAuth && authErrorAlertedSites.Add(site.Id))
                        AlertRaised?.Invoke(site.Name, errMsg, true);
                    else if (!isAuth && site.ConsecutiveFailures == MaxConsecutiveFastRetries)
                        AlertRaised?.Invoke(site.Name, $"Site '{site.Name}' inacessível após {site.ConsecutiveFailures} tentativas consecutivas.", false);

                    RaiseStateChanged();
                    var failSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                    return new SiteSyncActionResultDto(false, errMsg, failSnap.Sites.FirstOrDefault(s => s.Id == site.Id), failSnap);
                }

                // Parse per-instance results safely (including diagnostic stale metadata)
                int applied = 0, stale = 0, rejected = 0;
                DateTimeOffset? serverTimeUtc = null;
                var perItemMap = new Dictionary<int, ParsedSyncResultItem>();
                try
                {
                    using var jdoc = JsonDocument.Parse(rawBody);
                    if (jdoc.RootElement.TryGetProperty("applied_count", out var ac) && ac.ValueKind == JsonValueKind.Number) applied = ac.GetInt32();
                    if (jdoc.RootElement.TryGetProperty("stale_count", out var sc) && sc.ValueKind == JsonValueKind.Number) stale = sc.GetInt32();
                    if (jdoc.RootElement.TryGetProperty("rejected_count", out var rc) && rc.ValueKind == JsonValueKind.Number) rejected = rc.GetInt32();
                    if (jdoc.RootElement.TryGetProperty("server_time_utc", out var stUtc) && stUtc.ValueKind == JsonValueKind.String
                        && DateTimeOffset.TryParse(stUtc.GetString(), out var parsedServerTime))
                        serverTimeUtc = parsedServerTime.ToUniversalTime();

                    if (jdoc.RootElement.TryGetProperty("results", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in resArr.EnumerateArray())
                        {
                            if (!el.TryGetProperty("site_server_id", out var sidProp) || sidProp.ValueKind != JsonValueKind.Number) continue;
                            int sid = sidProp.GetInt32();
                            bool ok = el.TryGetProperty("accepted", out var accProp) && accProp.GetBoolean();
                            string st = el.TryGetProperty("status", out var stProp) && stProp.ValueKind == JsonValueKind.String ? (stProp.GetString() ?? "") : "";
                            string? msg = el.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String ? SanitizeWithToken(msgProp.GetString(), secret) : null;
                            string? staleReason = el.TryGetProperty("stale_reason", out var srProp) && srProp.ValueKind == JsonValueKind.String ? srProp.GetString() : null;
                            long? serverSeq = el.TryGetProperty("server_sequence", out var ssProp) && ssProp.ValueKind == JsonValueKind.Number ? ssProp.GetInt64() : null;
                            long? acceptedSeq = el.TryGetProperty("accepted_sequence", out var asProp) && asProp.ValueKind == JsonValueKind.Number ? asProp.GetInt64() : null;
                            DateTimeOffset? serverObs = el.TryGetProperty("server_observed_at_utc", out var soProp) && soProp.ValueKind == JsonValueKind.String
                                && DateTimeOffset.TryParse(soProp.GetString(), out var parsedObs)
                                ? parsedObs.ToUniversalTime()
                                : null;
                            perItemMap[sid] = new ParsedSyncResultItem(ok, st, msg, staleReason, serverSeq, acceptedSeq, serverObs);
                        }
                    }
                }
                catch { }

                site.LastSentSequence = candidateSeq;
                long? highestServerSeqSeen = null;
                bool hasTimestampStale = false;
                bool hasSequenceStale = false;
                string? staleDetail = null;
                string? primaryStaleReason = null;

                // Update per-instance state
                foreach (var sentItem in payload.Instances)
                {
                    var mapping = site.Mappings.FirstOrDefault(m => string.Equals(m.ManagerInstanceId, sentItem.ManagerInstanceId, StringComparison.OrdinalIgnoreCase));
                    if (mapping is null) continue;

                    mapping.LastSentPort = sentItem.Port;
                    if (!string.IsNullOrWhiteSpace(sentItem.Ip))
                        mapping.LastSentIp = sentItem.Ip;
                    mapping.LastSentStatus = ParsePublishedStatus(sentItem.PublishedStatus);
                    mapping.LastProcessStarted = sentItem.ProcessStarted;
                    mapping.LastCs2Ready = sentItem.Cs2Ready;
                    mapping.LastExternalReachability = ParseReachability(sentItem.ExternalReachability);
                    mapping.LastReason = sentItem.Reason;

                    if (perItemMap.TryGetValue(sentItem.SiteServerId, out var r))
                    {
                        if (r.ServerSequence.HasValue)
                            highestServerSeqSeen = Math.Max(highestServerSeqSeen ?? 0, r.ServerSequence.Value);
                        if (r.ServerObservedAtUtc.HasValue)
                        {
                            mapping.LastServerObservedAtUtc = r.ServerObservedAtUtc;
                            if (!site.LastServerObservedAtUtc.HasValue || r.ServerObservedAtUtc > site.LastServerObservedAtUtc)
                                site.LastServerObservedAtUtc = r.ServerObservedAtUtc;
                        }

                        if (r.Accepted)
                        {
                            long confirmedSeq = r.AcceptedSequence ?? candidateSeq;
                            bool wasFailing = !string.IsNullOrWhiteSpace(mapping.LastErrorCode) || !string.IsNullOrWhiteSpace(mapping.LastError);
                            mapping.LastConfirmedAtUtc = now;
                            mapping.LastAcceptedSequence = Math.Max(mapping.LastAcceptedSequence ?? 0, confirmedSeq);
                            mapping.LastError = null;
                            mapping.LastErrorCode = null;
                            mapping.LastTechnicalDetail = null;
                            mapping.LastStaleReason = null;
                            if (wasFailing)
                                EmitIncident(site, sentItem.ManagerInstanceId, instances.GetValueOrDefault(sentItem.ManagerInstanceId)?.Name ?? sentItem.ManagerInstanceId, "RECOVERED", "Sincronização restabelecida com sucesso.", null, isResolved: true, isAuthError: false);
                        }
                        else if (string.Equals(r.Status, "STALE_STATE", StringComparison.OrdinalIgnoreCase))
                        {
                            mapping.LastStaleReason = r.StaleReason ?? "unknown";
                            if (r.ServerSequence.HasValue)
                                mapping.LastAcceptedSequence = Math.Max(mapping.LastAcceptedSequence ?? 0, r.ServerSequence.Value);

                            bool isClockOrTimestampBehind =
                                string.Equals(r.StaleReason, "observed_at", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(r.StaleReason, "sequence_and_observed_at", StringComparison.OrdinalIgnoreCase)
                                || (r.ServerObservedAtUtc.HasValue && now < r.ServerObservedAtUtc.Value);

                            if (isClockOrTimestampBehind)
                            {
                                hasTimestampStale = true;
                                primaryStaleReason ??= r.StaleReason ?? "observed_at";
                                staleDetail ??= r.Message
                                    ?? $"Timestamp local ({now:O}) anterior ao último estado no site ({r.ServerObservedAtUtc:O}). Verifique o relógio do Windows (UTC).";
                            }
                            else
                            {
                                hasSequenceStale = true;
                                primaryStaleReason ??= r.StaleReason ?? "sequence";
                                staleDetail ??= r.Message
                                    ?? $"Sequência local ({candidateSeq}) inferior à aceite pelo site ({r.ServerSequence}).";
                            }
                            var staleFriendly = SiteIntegrationErrorCatalog.Resolve(SiteIntegrationErrorCatalog.StaleState);
                            mapping.LastErrorCode = staleFriendly.Code;
                            mapping.LastError = staleFriendly.UserMessage;
                            mapping.LastTechnicalDetail = $"{r.Status}: {r.Message ?? staleDetail}";
                        }
                        else
                        {
                            var itemFriendly = SiteIntegrationErrorCatalog.Resolve(r.Status, statusCode, r.Message);
                            mapping.LastErrorCode = itemFriendly.Code;
                            mapping.LastError = itemFriendly.UserMessage;
                            mapping.LastTechnicalDetail = $"HTTP {statusCode} · {r.Status} · {r.Message ?? "Rejeitado pelo site."}";
                            EmitIncident(site, sentItem.ManagerInstanceId, instances.GetValueOrDefault(sentItem.ManagerInstanceId)?.Name ?? sentItem.ManagerInstanceId, itemFriendly.Code, itemFriendly.UserMessage, mapping.LastTechnicalDetail, isResolved: false, isAuthError: itemFriendly.IsAuthError);
                        }
                    }
                    else
                    {
                        mapping.LastConfirmedAtUtc = now;
                        mapping.LastAcceptedSequence = Math.Max(mapping.LastAcceptedSequence ?? 0, candidateSeq);
                        mapping.LastError = null;
                        mapping.LastStaleReason = null;
                    }
                }

                // Always track the highest sequence accepted by the site when reported.
                if (highestServerSeqSeen.HasValue && highestServerSeqSeen.Value > site.LastSequence)
                {
                    site.LastAcceptedSequence = Math.Max(site.LastAcceptedSequence ?? 0, highestServerSeqSeen.Value);
                    site.LastSequence = highestServerSeqSeen.Value;
                }

                // Legacy backend fallback: if STALE_STATE had no stale_reason, reconcile via GET /health to distinguish sequence vs timestamp.
                if (stale > 0 && !hasSequenceStale && !hasTimestampStale && allowAutoRecover)
                {
                    var recon = await ReconcileSiteWithHealthAsync(doc, site, healthUri, secret, now, token).ConfigureAwait(false);
                    if (recon.ClockBehind)
                    {
                        hasTimestampStale = true;
                        primaryStaleReason = "observed_at";
                        staleDetail = recon.Message;
                    }
                    else if (recon.AdvancedSequence)
                    {
                        hasSequenceStale = true;
                        primaryStaleReason = "sequence";
                        staleDetail = recon.Message;
                    }
                }

                bool canAutoRecoverSequence =
                    allowAutoRecover &&
                    stale > 0 &&
                    !hasTimestampStale &&
                    (hasSequenceStale || (highestServerSeqSeen.HasValue && highestServerSeqSeen.Value >= candidateSeq)) &&
                    (!serverTimeUtc.HasValue || (serverTimeUtc.Value - now) <= TimeSpan.FromSeconds(30));

                if (canAutoRecoverSequence)
                {
                    site.LastStaleReason = primaryStaleReason ?? "sequence";
                    site.LastFailureDetail = $"Recuperação automática de sequência iniciada (local {candidateSeq} -> site {site.LastSequence}).";
                    site.NextSyncAtUtc = now;
                    AppendHistory(site, "Recuperação", true, statusCode,
                        $"Sequência recuperada automaticamente de {candidateSeq} para {site.LastSequence}; a reenviar heartbeat.", applied, stale, rejected);
                    await store.SaveAsync(doc, token).ConfigureAwait(false);
                    lastSentSignatureBySite.Remove(site.Id);
                    retryAfterSequenceRecovery = true;
                }
                else
                {
                    if (applied > 0)
                    {
                        site.LastSequence = Math.Max(site.LastSequence, candidateSeq);
                        site.LastAcceptedSequence = Math.Max(site.LastAcceptedSequence ?? 0, candidateSeq);
                        site.LastConfirmedAtUtc = now;
                    }
                    else if (!hasTimestampStale && !hasSequenceStale && stale == 0 && rejected == 0)
                    {
                        site.LastSequence = Math.Max(site.LastSequence, candidateSeq);
                    }

                    site.LastSyncAtUtc = now;
                    site.NextSyncAtUtc = now.AddSeconds(Math.Clamp(site.HeartbeatIntervalSeconds, 15, 300));
                    site.ConsecutiveFailures = 0;
                    authErrorAlertedSites.Remove(site.Id);
                    if (applied > 0 && stale == 0 && rejected == 0)
                        lastSentSignatureBySite[site.Id] = sig;

                    if (rejected > 0 || stale > 0 || legacyMappings.Count > 0)
                    {
                        site.ConnectionState = SiteConnectionState.Degraded;
                        site.LastStaleReason = stale > 0 ? (primaryStaleReason ?? "unknown") : null;
                        site.LastFailureDetail = stale > 0
                            ? (staleDetail ?? $"Estado antigo rejeitado ({stale} antiga(s)).")
                            : legacyMappings.Count > 0
                                ? $"{legacyMappings.Count} associação(ões) com ID legado bloqueada(s). Atualize para ID de 4 dígitos (1000–9999)."
                                : $"Enviado com avisos: {applied} aplicada(s), {stale} antiga(s), {rejected} rejeitada(s).";
                        site.LastError = legacyMappings.Count > 0
                            ? $"{legacyMappings.Count} associação(ões) com ID legado bloqueada(s). Atualize para ID de 4 dígitos (1000–9999)."
                            : $"Enviado com avisos: {applied} aplicada(s), {stale} antiga(s), {rejected} rejeitada(s)."
                              + (stale > 0 && !string.IsNullOrWhiteSpace(staleDetail) ? $" ({staleDetail})" : "");
                    }
                    else
                    {
                        bool siteWasFailing = !string.IsNullOrWhiteSpace(site.LastErrorCode) || site.ConnectionState is SiteConnectionState.Offline or SiteConnectionState.AuthError;
                        site.ConnectionState = site.IsPaused ? SiteConnectionState.Paused : SiteConnectionState.Active;
                        site.LastError = null;
                        site.LastErrorCode = null;
                        site.LastStaleReason = null;
                        site.LastFailureDetail = null;
                        if (siteWasFailing)
                            EmitIncident(site, null, null, "RECOVERED", "Sincronização restabelecida com sucesso.", null, isResolved: true, isAuthError: false);
                    }

                    string summary = $"{applied} aplicada(s)"
                        + (stale > 0 ? $", {stale} antiga(s)" : "")
                        + (rejected > 0 ? $", {rejected} rejeitada(s)" : "")
                        + (legacyMappings.Count > 0 ? $", {legacyMappings.Count} legado(s) bloqueado(s)" : "");
                    AppendHistory(site, effectiveActionLabel, rejected == 0 && stale == 0 && legacyMappings.Count == 0, statusCode, summary, applied, stale, rejected + legacyMappings.Count);
                    await store.SaveAsync(doc, token).ConfigureAwait(false);
                    _ = safeBody;
                    RaiseStateChanged();

                    var okSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                    immediateResult = new SiteSyncActionResultDto(
                        rejected == 0 && stale == 0 && legacyMappings.Count == 0,
                        $"Sincronização concluída: {summary}.",
                        okSnap.Sites.FirstOrDefault(s => s.Id == site.Id),
                        okSnap);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                site.ConsecutiveFailures += 1;
                site.ConnectionState = SiteConnectionState.Offline;
                string errMsg = $"Falha de rede: {SanitizeWithToken(ex.Message, secret)}";
                site.LastError = errMsg;
                site.NextSyncAtUtc = ComputeNextRetryUtc(now, site.ConsecutiveFailures, site.HeartbeatIntervalSeconds);

                foreach (var m in site.Mappings.Where(x => x.Enabled && x.SiteServerId > 0))
                    m.LastError = errMsg;

                AppendHistory(site, effectiveActionLabel, false, null, errMsg, 0, 0, payload.Instances.Count);
                await store.SaveAsync(doc, token).ConfigureAwait(false);
                if (site.ConsecutiveFailures == MaxConsecutiveFastRetries)
                    AlertRaised?.Invoke(site.Name, $"Site '{site.Name}' indisponível após {site.ConsecutiveFailures} falhas de rede.", false);

                RaiseStateChanged();
                var errSnap = await GetSnapshotAsync(token).ConfigureAwait(false);
                return new SiteSyncActionResultDto(false, errMsg, errSnap.Sites.FirstOrDefault(s => s.Id == site.Id), errSnap);
            }
        }
        finally
        {
            syncGate.Release();
        }

        if (retryAfterSequenceRecovery)
            return await SyncSiteInternalAsync(siteId, forceSend: true, forceIpRefresh: false, actionLabel: "Recuperação", allowAutoRecover: false, singleInstanceId, token).ConfigureAwait(false);

        return immediateResult!;
    }

    private async Task<HealthReconcileResult> ReconcileSiteWithHealthAsync(
        SiteIntegrationStoreDocument doc,
        PersistedSiteIntegrationRecord site,
        Uri healthUri,
        string secret,
        DateTimeOffset now,
        CancellationToken token)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, healthUri);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            req.Headers.TryAddWithoutValidation("X-CS2-Installation-Id", site.InstallationId);
            using var resp = await httpClient.SendAsync(req, token).ConfigureAwait(false);
            int statusCode = (int)resp.StatusCode;
            if (!resp.IsSuccessStatusCode)
                return new HealthReconcileResult(false, false, statusCode, $"GET /health devolveu HTTP {statusCode}.");

            string raw = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            long remoteMaxSeq = 0;
            bool clockBehind = false;
            DateTimeOffset? serverTimeUtc = null;
            DateTimeOffset? maxServerObserved = null;
            var mappedIds = site.Mappings
                .Where(m => m.Enabled && SiteIntegrationIdValidator.IsValid(m.SiteServerId))
                .Select(m => m.SiteServerId)
                .ToHashSet();

            using (var jdoc = JsonDocument.Parse(raw))
            {
                if (jdoc.RootElement.TryGetProperty("server_time_utc", out var stProp) && stProp.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(stProp.GetString(), out var parsedServerTime))
                {
                    serverTimeUtc = parsedServerTime.ToUniversalTime();
                    if ((serverTimeUtc.Value - now) > TimeSpan.FromSeconds(30))
                        clockBehind = true;
                }

                if (jdoc.RootElement.TryGetProperty("max_accepted_sequence", out var maxProp) && maxProp.ValueKind == JsonValueKind.Number)
                    remoteMaxSeq = Math.Max(remoteMaxSeq, maxProp.GetInt64());

                if (jdoc.RootElement.TryGetProperty("servers", out var serversProp) && serversProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in serversProp.EnumerateArray())
                    {
                        if (!el.TryGetProperty("site_server_id", out var sidProp) || sidProp.ValueKind != JsonValueKind.Number)
                            continue;
                        int sid = sidProp.GetInt32();
                        string? srvInstall = el.TryGetProperty("sync_installation_id", out var instProp) && instProp.ValueKind == JsonValueKind.String
                            ? instProp.GetString()
                            : null;
                        bool sameInstall = string.IsNullOrWhiteSpace(srvInstall)
                            || string.Equals(srvInstall, site.InstallationId, StringComparison.OrdinalIgnoreCase);

                        long srvSeq = el.TryGetProperty("sync_sequence", out var seqProp) && seqProp.ValueKind == JsonValueKind.Number
                            ? seqProp.GetInt64()
                            : 0;
                        DateTimeOffset? srvObs = el.TryGetProperty("sync_observed_at_utc", out var obsProp) && obsProp.ValueKind == JsonValueKind.String
                            && DateTimeOffset.TryParse(obsProp.GetString(), out var parsedObs)
                            ? parsedObs.ToUniversalTime()
                            : null;

                        if (mappedIds.Contains(sid))
                        {
                            if (sameInstall && srvSeq > remoteMaxSeq)
                                remoteMaxSeq = srvSeq;

                            if (srvObs.HasValue)
                            {
                                if (!maxServerObserved.HasValue || srvObs > maxServerObserved)
                                    maxServerObserved = srvObs;
                                if (srvObs.Value > now.AddSeconds(30))
                                    clockBehind = true;
                            }

                            var mapping = site.Mappings.FirstOrDefault(m => m.SiteServerId == sid);
                            if (mapping is not null)
                            {
                                if (sameInstall && srvSeq > 0)
                                    mapping.LastAcceptedSequence = Math.Max(mapping.LastAcceptedSequence ?? 0, srvSeq);
                                if (srvObs.HasValue)
                                    mapping.LastServerObservedAtUtc = srvObs;
                            }
                        }
                    }
                }
            }

            if (maxServerObserved.HasValue)
                site.LastServerObservedAtUtc = maxServerObserved;

            bool advanced = false;
            if (remoteMaxSeq > site.LastSequence)
            {
                long prevSeq = site.LastSequence;
                site.LastSequence = remoteMaxSeq;
                site.LastAcceptedSequence = Math.Max(site.LastAcceptedSequence ?? 0, remoteMaxSeq);
                site.LastReconciledAtUtc = now;
                advanced = true;
                AppendHistory(site, "Reconciliação", true, statusCode,
                    $"Sequência alinhada com o site: local {prevSeq} -> aceite {remoteMaxSeq}.", 0, 0, 0);
            }
            else if (remoteMaxSeq > 0)
            {
                site.LastAcceptedSequence = Math.Max(site.LastAcceptedSequence ?? 0, remoteMaxSeq);
                site.LastReconciledAtUtc = now;
            }

            await store.SaveAsync(doc, token).ConfigureAwait(false);

            if (clockBehind)
            {
                string msg = $"Relógio local atrasado face ao site (local {now:O}, site {(serverTimeUtc ?? maxServerObserved):O}). Ajuste a data/hora UTC do Windows.";
                return new HealthReconcileResult(advanced, true, statusCode, msg);
            }

            return new HealthReconcileResult(advanced, false, statusCode,
                advanced
                    ? $"Sequência reconciliada para {site.LastSequence}."
                    : $"Sequência local ({site.LastSequence}) já alinhada com o site ({remoteMaxSeq}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
        {
            return new HealthReconcileResult(false, false, null, $"Falha ao reconciliar com /health: {SanitizeWithToken(ex.Message, secret)}");
        }
    }

    private static bool TryParseStructuredRejection(
        string rawBody,
        string secret,
        out Dictionary<int, (bool Accepted, string Status, string? Message)> perItemMap,
        out int applied,
        out int stale,
        out int rejected)
    {
        perItemMap = new Dictionary<int, (bool Accepted, string Status, string? Message)>();
        applied = 0;
        stale = 0;
        rejected = 0;

        if (string.IsNullOrWhiteSpace(rawBody))
            return false;

        try
        {
            using var jdoc = JsonDocument.Parse(rawBody);
            if (jdoc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if (jdoc.RootElement.TryGetProperty("applied_count", out var ac) && ac.ValueKind == JsonValueKind.Number)
                applied = ac.GetInt32();
            if (jdoc.RootElement.TryGetProperty("stale_count", out var sc) && sc.ValueKind == JsonValueKind.Number)
                stale = sc.GetInt32();
            if (jdoc.RootElement.TryGetProperty("rejected_count", out var rc) && rc.ValueKind == JsonValueKind.Number)
                rejected = rc.GetInt32();

            if (!jdoc.RootElement.TryGetProperty("results", out var resArr) || resArr.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var el in resArr.EnumerateArray())
            {
                if (!el.TryGetProperty("site_server_id", out var sidProp) || sidProp.ValueKind != JsonValueKind.Number)
                    continue;
                int sid = sidProp.GetInt32();
                bool ok = el.TryGetProperty("accepted", out var accProp) && accProp.ValueKind == JsonValueKind.True;
                string st = el.TryGetProperty("status", out var stProp) && stProp.ValueKind == JsonValueKind.String
                    ? (stProp.GetString() ?? string.Empty)
                    : string.Empty;
                string? msg = el.TryGetProperty("message", out var msgProp) && msgProp.ValueKind == JsonValueKind.String
                    ? SanitizeWithToken(msgProp.GetString(), secret)
                    : null;
                perItemMap[sid] = (ok, st, msg);
            }

            return perItemMap.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    private static DateTimeOffset ComputeNextRetryUtc(DateTimeOffset now, int consecutiveFailures, int normalIntervalSeconds)
    {
        if (consecutiveFailures >= MaxConsecutiveFastRetries)
            return now.AddSeconds(Math.Max(normalIntervalSeconds, 300));
        int idx = Math.Clamp(consecutiveFailures - 1, 0, BackoffSeconds.Length - 1);
        return now.AddSeconds(BackoffSeconds[idx]);
    }

    private static void SaveIpIntoDocument(SiteIntegrationStoreDocument doc, PublicIpSnapshotDto ipSnap)
    {
        if (!string.IsNullOrWhiteSpace(ipSnap.LastValidIp))
        {
            doc.LastValidPublicIp = ipSnap.LastValidIp;
            doc.LastPublicIpCheckedAtUtc = ipSnap.LastCheckedAtUtc;
        }
    }

    private static WireSyncPayload BuildSyncPayload(
        PersistedSiteIntegrationRecord site,
        IReadOnlyDictionary<string, SiteIntegrationInstanceInput> instancesById,
        PublicIpSnapshotDto ipSnap,
        long nextSequence,
        bool dryRun,
        DateTimeOffset now,
        string? onlyInstanceId = null)
    {
        string? effectiveIp = ipSnap.CurrentIp ?? ipSnap.LastValidIp;
        var items = new List<WireSyncInstancePayload>();
        var seenSiteIds = new HashSet<int>();
        foreach (var mapping in site.Mappings.Where(m => m.Enabled && SiteIntegrationIdValidator.IsValid(m.SiteServerId)))
        {
            if (onlyInstanceId is not null && !string.Equals(mapping.ManagerInstanceId, onlyInstanceId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!seenSiteIds.Add(mapping.SiteServerId))
                continue;
            if (!instancesById.TryGetValue(mapping.ManagerInstanceId, out var inst))
                continue;

            var health = EvaluateInstanceHealth(inst.LifecycleState, effectiveIp, inst.Port, ipSnap.Reachability, site.HealthRule);
            string? ipToSend = PublicIpDiscoveryService.IsPublicIPv4(effectiveIp)
                ? effectiveIp
                : mapping.LastSentIp;

            items.Add(new WireSyncInstancePayload(
                mapping.SiteServerId,
                inst.InstanceId,
                inst.Name,
                ipToSend,
                inst.Port,
                inst.LifecycleState.ToString(),
                health.ProcessStarted,
                health.Cs2Ready,
                ToWireReachability(health.ExternalReachability),
                ToWireStatus(health.PublishedStatus),
                site.HealthRule.ToString(),
                health.Reason,
                inst.PlayersOnline,
                inst.MaxPlayers,
                inst.ConfirmedMap,
                now));
        }

        return new WireSyncPayload(ContractVersion, site.InstallationId, now, nextSequence, dryRun, items);
    }

    private static string ComputePayloadSignature(WireSyncPayload payload) =>
        string.Join("|", payload.Instances.Select(i => $"{i.SiteServerId}:{i.Ip}:{i.Port}:{i.PublishedStatus}:{i.ExternalReachability}:{i.ProcessStarted}:{i.Cs2Ready}"));

    private void AppendHistory(
        PersistedSiteIntegrationRecord site,
        string action,
        bool succeeded,
        int? statusCode,
        string summary,
        int applied,
        int stale,
        int rejected)
    {
        site.History.Insert(0, new SiteSyncHistoryEntryDto(
            timeProvider.GetUtcNow(),
            action,
            succeeded,
            statusCode,
            SensitiveDataSanitizer.SanitizeText(summary),
            applied,
            stale,
            rejected));
        if (site.History.Count > SiteIntegrationStore.MaxHistoryEntriesPerSite)
            site.History.RemoveRange(SiteIntegrationStore.MaxHistoryEntriesPerSite, site.History.Count - SiteIntegrationStore.MaxHistoryEntriesPerSite);
    }

    private static string SanitizeWithToken(string? text, string secret)
    {
        string cleaned = SensitiveDataSanitizer.SanitizeText(text);
        if (!string.IsNullOrWhiteSpace(secret) && cleaned.Contains(secret, StringComparison.Ordinal))
            cleaned = cleaned.Replace(secret, "[credencial-oculta]", StringComparison.Ordinal);
        return cleaned;
    }

    private static string ToWireStatus(SitePublishedInstanceStatus st) => st switch
    {
        SitePublishedInstanceStatus.Online => "online",
        SitePublishedInstanceStatus.Starting => "starting",
        SitePublishedInstanceStatus.Unconfirmed => "unconfirmed",
        _ => "offline"
    };

    private static SitePublishedInstanceStatus ParsePublishedStatus(string st) => st switch
    {
        "online" => SitePublishedInstanceStatus.Online,
        "starting" => SitePublishedInstanceStatus.Starting,
        "unconfirmed" => SitePublishedInstanceStatus.Unconfirmed,
        _ => SitePublishedInstanceStatus.Offline
    };

    private static string ToWireReachability(ExternalReachabilityState st) => st switch
    {
        ExternalReachabilityState.Confirmed => "confirmed",
        ExternalReachabilityState.CgnatLikely => "cgnat_likely",
        ExternalReachabilityState.Unverified => "unverified",
        _ => "unavailable"
    };

    private static ExternalReachabilityState ParseReachability(string st) => st switch
    {
        "confirmed" => ExternalReachabilityState.Confirmed,
        "cgnat_likely" => ExternalReachabilityState.CgnatLikely,
        "unverified" => ExternalReachabilityState.Unverified,
        _ => ExternalReachabilityState.Unavailable
    };

    private static SiteIntegrationDto ToDto(
        PersistedSiteIntegrationRecord record,
        bool hasCredential,
        IReadOnlyDictionary<string, SiteIntegrationInstanceInput> instancesById)
    {
        var mappings = record.Mappings.Select(m =>
        {
            bool hasLive = instancesById.TryGetValue(m.ManagerInstanceId, out var live);
            string name = hasLive ? live!.Name : m.ManagerInstanceId;
            int port = hasLive ? live!.Port : m.LastSentPort;
            bool requiresMigration = m.Enabled && !SiteIntegrationIdValidator.IsValid(m.SiteServerId);
            string endpoint = !string.IsNullOrWhiteSpace(m.LastSentIp) && m.LastSentPort > 0
                ? $"{m.LastSentIp}:{m.LastSentPort}"
                : "—";
            return new SiteInstanceMappingDto(
                m.ManagerInstanceId,
                name,
                m.SiteServerId,
                m.Enabled,
                m.LastSentIp,
                m.LastSentPort,
                endpoint,
                m.LastSentStatus,
                m.LastProcessStarted,
                m.LastCs2Ready,
                m.LastExternalReachability,
                m.LastReason,
                m.LastConfirmedAtUtc,
                m.LastError,
                port,
                requiresMigration,
                m.LastAcceptedSequence,
                m.LastServerObservedAtUtc,
                m.LastStaleReason,
                m.LastErrorCode,
                m.LastTechnicalDetail);
        }).ToArray();

        bool hasPendingIdMigration = mappings.Any(m => m.RequiresIdMigration);
        var effectiveState = record.IsPaused || !record.Enabled
            ? SiteConnectionState.Paused
            : (hasPendingIdMigration && record.ConnectionState == SiteConnectionState.Active
                ? SiteConnectionState.Degraded
                : record.ConnectionState);

        string stateLabel = record.IsPaused || !record.Enabled
            ? "Desativado"
            : hasPendingIdMigration && effectiveState == SiteConnectionState.Degraded
                ? "Ligação degradada"
                : effectiveState switch
                {
                    SiteConnectionState.Active => "Conectado",
                    SiteConnectionState.Degraded => "Ligação degradada",
                    SiteConnectionState.AuthError => "Erro de ligação",
                    SiteConnectionState.Offline => "Erro de ligação",
                    _ => "Desativado"
                };

        return new SiteIntegrationDto(
            record.Id,
            record.Name,
            record.ApiUrl,
            record.InstallationId,
            hasCredential,
            record.Enabled,
            record.IsPaused,
            record.HealthRule,
            record.HeartbeatIntervalSeconds,
            effectiveState,
            stateLabel,
            record.LastSyncAtUtc,
            record.IsPaused || !record.Enabled ? null : record.NextSyncAtUtc,
            record.LastError,
            record.ConsecutiveFailures,
            record.LastSequence,
            mappings.Count(m => m.Enabled && SiteIntegrationIdValidator.IsValid(m.SiteServerId)),
            mappings,
            record.History.ToArray(),
            record.LastSentSequence,
            record.LastAcceptedSequence,
            record.LastConfirmedAtUtc,
            record.LastStaleReason,
            record.LastFailureDetail,
            record.IsBuiltInMixCs2,
            record.LastErrorCode);
    }

    private void EmitIncident(
        PersistedSiteIntegrationRecord site,
        string? instanceId,
        string? instanceName,
        string errorCode,
        string friendlyMessage,
        string? technicalDetail,
        bool isResolved,
        bool isAuthError)
    {
        SyncIncidentChanged?.Invoke(new SiteSyncIncidentEvent(
            site.Id,
            site.Name,
            instanceId,
            instanceName,
            errorCode,
            friendlyMessage,
            technicalDetail,
            isResolved,
            isAuthError));
    }

    private static string NormalizeForUrlCompare(string raw)
    {
        string t = raw.Trim().TrimEnd('/');
        if (t.EndsWith("/sync", StringComparison.OrdinalIgnoreCase)) t = t[..^5];
        else if (t.EndsWith("/health", StringComparison.OrdinalIgnoreCase)) t = t[..^7];
        return t;
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return ValueTask.CompletedTask;

        loopTimer?.Dispose();
        debounceTimer?.Dispose();
        syncOwnerLock?.Dispose();
        syncOwnerLock = null;
        lifetimeCts.Cancel();
        lifetimeCts.Dispose();
        syncGate.Dispose();
        if (ownsHttpClient)
            httpClient.Dispose();
        StateChanged = null;
        AlertRaised = null;
        return ValueTask.CompletedTask;
    }

    private sealed record ParsedSyncResultItem(
        bool Accepted,
        string Status,
        string? Message,
        string? StaleReason,
        long? ServerSequence,
        long? AcceptedSequence,
        DateTimeOffset? ServerObservedAtUtc);

    private sealed record HealthReconcileResult(
        bool AdvancedSequence,
        bool ClockBehind,
        int? StatusCode,
        string Message);

    private sealed record WireSyncInstancePayload(
        int SiteServerId,
        string ManagerInstanceId,
        string? Name,
        string? Ip,
        int Port,
        string LifecycleState,
        bool ProcessStarted,
        bool Cs2Ready,
        string ExternalReachability,
        string PublishedStatus,
        string HealthRule,
        string? Reason,
        int? PlayersOnline,
        int? MaxPlayers,
        string? Map,
        DateTimeOffset ObservedAtUtc);

    private sealed record WireSyncPayload(
        int ContractVersion,
        string InstallationId,
        DateTimeOffset SentAtUtc,
        long Sequence,
        bool DryRun,
        IReadOnlyList<WireSyncInstancePayload> Instances);
}
