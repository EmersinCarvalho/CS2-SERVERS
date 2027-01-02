using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using CS2Servers.Contracts;

namespace CS2Servers.Core.Retake;

public sealed record DotrakServerReservation(
    int IntegrationId,
    int? ServerId,
    int? RoomId,
    bool HasActiveRoom,
    int PlayerCount,
    int MaxPlayers,
    int CaptainCount,
    bool CaptainsSelected,
    string Phase,
    bool MatchActive,
    bool MatchPaused,
    bool MatchInIntermissionOrOvertime,
    bool MatchInRecovery,
    bool StatsProcessingComplete,
    bool ServerReleased,
    DateTimeOffset UpdatedAtUtc);

public sealed record DotrakReservationQueryResult(
    bool Succeeded,
    bool EndpointUnsupported,
    int? StatusCode,
    string? ErrorMessage,
    DateTimeOffset? ServerTimeUtc,
    IReadOnlyDictionary<int, DotrakServerReservation> Reservations);

public interface IDotrakReservationProvider
{
    Task<DotrakReservationQueryResult> QueryReservationsAsync(
        SiteIntegrationDto site,
        string bearerToken,
        IReadOnlyList<int> integrationIds,
        CancellationToken token = default);
}

/// <summary>
/// Authenticated HTTPS client for the Dotrak reservation status endpoint:
/// GET &lt;base&gt;/reservations?integration_ids=1177,4976
/// Strictly refuses to treat any HTTP error, 404, timeout, invalid JSON, stale payload,
/// or missing captain fields as "no active room".
/// </summary>
public sealed class HttpDotrakReservationProvider : IDotrakReservationProvider, IDisposable
{
    public const int MaxAllowedStalenessSeconds = 120;

    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly TimeProvider timeProvider;

    public HttpDotrakReservationProvider(
        HttpMessageHandler? httpHandler = null,
        TimeProvider? timeProvider = null,
        TimeSpan? timeout = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
        httpClient = httpHandler is null
            ? new HttpClient { Timeout = timeout ?? TimeSpan.FromSeconds(10) }
            : new HttpClient(httpHandler, disposeHandler: false) { Timeout = timeout ?? TimeSpan.FromSeconds(10) };
        ownsHttpClient = true;
    }

    public static bool TryBuildReservationsUri(string? apiUrl, IReadOnlyList<int> integrationIds, out Uri? uri, out string? error)
    {
        uri = null;
        error = null;

        if (string.IsNullOrWhiteSpace(apiUrl))
        {
            error = "URL HTTPS da integração Dotrak não configurada.";
            return false;
        }

        string trimmed = apiUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            || !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Apenas URLs HTTPS são permitidas para consultar reservas do Dotrak.";
            return false;
        }

        if (!string.IsNullOrEmpty(parsed.UserInfo))
        {
            error = "A URL da integração não pode conter credenciais embutidas.";
            return false;
        }

        string basePath = trimmed;
        if (basePath.EndsWith("/sync", StringComparison.OrdinalIgnoreCase))
            basePath = basePath[..^5];
        else if (basePath.EndsWith("/health", StringComparison.OrdinalIgnoreCase))
            basePath = basePath[..^7];

        string idsQuery = string.Join(",", integrationIds.Where(id => id is >= 1000 and <= 9999).Distinct().OrderBy(id => id));
        if (string.IsNullOrEmpty(idsQuery))
        {
            error = "Nenhum ID Dotrak válido (1000–9999) informado para consulta.";
            return false;
        }

        uri = new Uri($"{basePath}/reservations?integration_ids={idsQuery}");
        return true;
    }

    public async Task<DotrakReservationQueryResult> QueryReservationsAsync(
        SiteIntegrationDto site,
        string bearerToken,
        IReadOnlyList<int> integrationIds,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(bearerToken))
            return Fail(false, null, "Credencial Bearer ausente para consultar reservas do Dotrak.");

        var allowedIds = integrationIds.Where(id => id is >= 1000 and <= 9999).Distinct().ToArray();
        if (!TryBuildReservationsUri(site.ApiUrl, allowedIds, out var uri, out string? uriErr) || uri is null)
            return Fail(false, null, uriErr ?? "URL inválida.");

        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken.Trim());
        if (!string.IsNullOrWhiteSpace(site.InstallationId))
            req.Headers.TryAddWithoutValidation("X-CS2-Installation-Id", site.InstallationId.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage resp;
        try
        {
            resp = await httpClient.SendAsync(req, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Fail(false, null, "Tempo limite excedido ao consultar reservas no Dotrak.");
        }
        catch (HttpRequestException ex)
        {
            return Fail(false, null, $"Falha de rede/DNS ao consultar reservas no Dotrak: {ex.Message}");
        }

        using (resp)
        {
            int statusCode = (int)resp.StatusCode;
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
            {
                return Fail(
                    endpointUnsupported: true,
                    statusCode,
                    $"Endpoint de reservas ainda não disponível no Dotrak (HTTP {statusCode}). Automação real bloqueada com segurança.");
            }

            if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return Fail(
                    endpointUnsupported: false,
                    statusCode,
                    $"Autenticação rejeitada pelo Dotrak ao consultar reservas (HTTP {statusCode}).");
            }

            if (!resp.IsSuccessStatusCode)
            {
                return Fail(
                    endpointUnsupported: false,
                    statusCode,
                    $"Dotrak respondeu HTTP {statusCode} ao consultar reservas.");
            }

            string body;
            try
            {
                body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                return Fail(false, statusCode, $"Erro ao ler resposta de reservas: {ex.Message}");
            }

            if (string.IsNullOrWhiteSpace(body))
                return Fail(false, statusCode, "Resposta vazia recebida do endpoint de reservas do Dotrak.");

            return ParseResponseJson(body, allowedIds, statusCode, timeProvider.GetUtcNow());
        }
    }

    public static DotrakReservationQueryResult ParseResponseJson(
        string json,
        IReadOnlyCollection<int> allowedIntegrationIds,
        int statusCode,
        DateTimeOffset nowUtc)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return Fail(false, statusCode, "JSON inválido recebido do endpoint de reservas do Dotrak.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Fail(false, statusCode, "Formato de resposta inesperado (objeto JSON esperado).");

            if (!TryGetBool(root, out bool success, "success") || !success)
                return Fail(false, statusCode, "Endpoint de reservas do Dotrak indicou success=false.");

            DateTimeOffset? serverTimeUtc = TryGetDateTimeOffset(root, "server_time_utc", "serverTimeUtc");
            if (!root.TryGetProperty("servers", out var serversEl) || serversEl.ValueKind != JsonValueKind.Array)
                return Fail(false, statusCode, "Resposta de reservas incompleta (campo 'servers' ausente).");

            var allowed = new HashSet<int>(allowedIntegrationIds);
            var map = new Dictionary<int, DotrakServerReservation>();

            foreach (var item in serversEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                if (!TryGetInt(item, out int integrationId, "integrationId", "integration_id"))
                    continue;

                // Strictly reject entries belonging to unauthorized or unrequested servers.
                if (!allowed.Contains(integrationId))
                    continue;

                // Captain confirmation fields are MANDATORY — missing fields must fail safely, never assume free server.
                if (!TryGetInt(item, out int captainCount, "captainCount", "captain_count")
                    || !TryGetBool(item, out bool captainsSelected, "captainsSelected", "captains_selected")
                    || !TryGetBool(item, out bool hasActiveRoom, "hasActiveRoom", "has_active_room"))
                {
                    return Fail(false, statusCode, $"Resposta incompleta para servidor {integrationId}: campos de capitães/sala ausentes.");
                }

                if (!TryGetDateTimeOffsetRequired(item, out var updatedAtUtc, "updatedAt", "updated_at", "updated_at_utc"))
                    return Fail(false, statusCode, $"Resposta incompleta para servidor {integrationId}: campo updatedAt ausente ou inválido.");

                DateTimeOffset referenceNow = serverTimeUtc ?? nowUtc;
                if ((referenceNow - updatedAtUtc).TotalSeconds > MaxAllowedStalenessSeconds)
                    return Fail(false, statusCode, $"Estado de reserva desatualizado para servidor {integrationId} (updatedAt={updatedAtUtc:O}).");

                int? serverId = TryGetNullableInt(item, "serverId", "server_id");
                int? roomId = TryGetNullableInt(item, "roomId", "room_id");
                int playerCount = TryGetInt(item, out int pc, "playerCount", "player_count") ? Math.Max(0, pc) : 0;
                int maxPlayers = TryGetInt(item, out int mp, "maxPlayers", "max_players") && mp > 0 ? mp : 10;
                string phase = TryGetString(item, "phase", "fase") ?? (hasActiveRoom ? "aguardando_jogadores" : "livre");
                bool matchActive = TryGetBool(item, out bool ma, "matchActive", "match_active") && ma;
                bool matchPaused = TryGetBool(item, out bool mpa, "matchPaused", "match_paused") && mpa;
                bool matchIntermissionOrOt = TryGetBool(item, out bool mio, "matchInIntermissionOrOvertime", "match_in_intermission_or_overtime", "overtime", "intermission") && mio;
                bool matchInRecovery = TryGetBool(item, out bool mr, "matchInRecovery", "match_in_recovery") && mr;
                bool statsDone = !TryGetBool(item, out bool spc, "statsProcessingComplete", "stats_processing_complete") || spc;
                bool released = TryGetBool(item, out bool sr, "serverReleased", "server_released") ? sr : !hasActiveRoom && !matchActive;

                // Normalize captain consistency: captainsSelected requires captainCount >= 2.
                bool normalizedCaptainsSelected = captainsSelected && captainCount >= 2;

                map[integrationId] = new DotrakServerReservation(
                    integrationId,
                    serverId,
                    roomId,
                    hasActiveRoom,
                    playerCount,
                    maxPlayers,
                    Math.Max(0, captainCount),
                    normalizedCaptainsSelected,
                    phase,
                    matchActive,
                    matchPaused,
                    matchIntermissionOrOt,
                    matchInRecovery,
                    statsDone,
                    released,
                    updatedAtUtc);
            }

            return new DotrakReservationQueryResult(true, false, statusCode, null, serverTimeUtc ?? nowUtc, map);
        }
    }

    private static DotrakReservationQueryResult Fail(bool endpointUnsupported, int? statusCode, string message) =>
        new(false, endpointUnsupported, statusCode, message, null, new Dictionary<int, DotrakServerReservation>());

    private static bool TryGetBool(JsonElement obj, out bool value, params string[] names)
    {
        foreach (string n in names)
        {
            if (obj.TryGetProperty(n, out var el))
            {
                if (el.ValueKind == JsonValueKind.True) { value = true; return true; }
                if (el.ValueKind == JsonValueKind.False) { value = false; return true; }
            }
        }
        value = false;
        return false;
    }

    private static bool TryGetInt(JsonElement obj, out int value, params string[] names)
    {
        foreach (string n in names)
        {
            if (obj.TryGetProperty(n, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
                return true;
        }
        value = 0;
        return false;
    }

    private static int? TryGetNullableInt(JsonElement obj, params string[] names)
    {
        foreach (string n in names)
        {
            if (obj.TryGetProperty(n, out var el))
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) return v;
                if (el.ValueKind == JsonValueKind.Null) return null;
            }
        }
        return null;
    }

    private static string? TryGetString(JsonElement obj, params string[] names)
    {
        foreach (string n in names)
        {
            if (obj.TryGetProperty(n, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString();
        }
        return null;
    }

    private static DateTimeOffset? TryGetDateTimeOffset(JsonElement obj, params string[] names)
    {
        foreach (string n in names)
        {
            if (obj.TryGetProperty(n, out var el) && el.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(el.GetString(), out var dto))
                return dto.ToUniversalTime();
        }
        return null;
    }

    private static bool TryGetDateTimeOffsetRequired(JsonElement obj, out DateTimeOffset value, params string[] names)
    {
        var parsed = TryGetDateTimeOffset(obj, names);
        if (parsed.HasValue)
        {
            value = parsed.Value;
            return true;
        }
        value = default;
        return false;
    }

    public void Dispose()
    {
        if (ownsHttpClient)
            httpClient.Dispose();
    }
}

/// <summary>
/// Deterministic in-memory provider used for automated tests and isolated CS2 lab validation.
/// </summary>
public sealed class SimulatedDotrakReservationProvider : IDotrakReservationProvider
{
    private readonly ConcurrentDictionary<int, DotrakServerReservation> reservations = new();
    private volatile DotrakReservationQueryResult? forcedFailure;
    private readonly TimeProvider timeProvider;

    public SimulatedDotrakReservationProvider(TimeProvider? timeProvider = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int QueryCount { get; private set; }

    public void SetReservation(DotrakServerReservation reservation)
    {
        forcedFailure = null;
        reservations[reservation.IntegrationId] = reservation;
    }

    public void ClearReservation(int integrationId) => reservations.TryRemove(integrationId, out _);

    public void SetForcedFailure(string errorMessage, int? statusCode = null, bool endpointUnsupported = false) =>
        forcedFailure = new DotrakReservationQueryResult(false, endpointUnsupported, statusCode, errorMessage, null, new Dictionary<int, DotrakServerReservation>());

    public void ClearForcedFailure() => forcedFailure = null;

    public Task<DotrakReservationQueryResult> QueryReservationsAsync(
        SiteIntegrationDto site,
        string bearerToken,
        IReadOnlyList<int> integrationIds,
        CancellationToken token = default)
    {
        QueryCount++;
        if (forcedFailure is { } fail)
            return Task.FromResult(fail);

        var filtered = new Dictionary<int, DotrakServerReservation>();
        foreach (int id in integrationIds)
        {
            if (reservations.TryGetValue(id, out var res))
                filtered[id] = res;
        }

        return Task.FromResult(new DotrakReservationQueryResult(
            true,
            false,
            200,
            null,
            timeProvider.GetUtcNow(),
            filtered));
    }
}
