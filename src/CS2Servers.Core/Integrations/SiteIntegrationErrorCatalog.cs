namespace CS2Servers.Core.Integrations;

public sealed record FriendlySiteError(
    string Code,
    string UserMessage,
    bool ShowDevPanelAction = false,
    bool IsAuthError = false);

/// <summary>
/// Translates structured MixCS2.pt / Dotrak API error codes into clear, actionable Portuguese messages.
/// Technical details and HTTP status codes remain strictly in diagnostics.
/// </summary>
public static class SiteIntegrationErrorCatalog
{
    public const string ServerArchived = "SERVER_ARCHIVED";
    public const string ServerDisassociated = "SERVER_DISASSOCIATED";
    public const string UnknownServerId = "UNKNOWN_SERVER_ID";
    public const string InvalidServerId = "INVALID_SERVER_ID";
    public const string EndpointConflict = "ENDPOINT_CONFLICT";
    public const string ServerNotAutomatic = "SERVER_NOT_AUTOMATIC";
    public const string InvalidToken = "INVALID_TOKEN";
    public const string InvalidInstallationId = "INVALID_INSTALLATION_ID";
    public const string ServerNotAuthorized = "SERVER_NOT_AUTHORIZED";
    public const string StaleState = "STALE_STATE";

    public static FriendlySiteError Resolve(string? rawCode, int? httpStatusCode = null, string? fallbackMessage = null)
    {
        string code = (rawCode ?? string.Empty).Trim().ToUpperInvariant();

        // Detect known codes embedded in legacy text strings when no structured code was passed.
        if (string.IsNullOrEmpty(code) && !string.IsNullOrWhiteSpace(fallbackMessage))
        {
            foreach (string known in AllKnownCodes)
            {
                if (fallbackMessage.Contains(known, StringComparison.OrdinalIgnoreCase))
                {
                    code = known;
                    break;
                }
            }
        }

        return code switch
        {
            ServerArchived => new FriendlySiteError(
                ServerArchived,
                "Este servidor está arquivado no MixCS2.pt. Desarquiva-o no Painel DEV para voltar a sincronizar.",
                ShowDevPanelAction: true),

            ServerDisassociated => new FriendlySiteError(
                ServerDisassociated,
                "Este ID já não está associado a um servidor ativo."),

            UnknownServerId => new FriendlySiteError(
                UnknownServerId,
                "O ID introduzido não existe no MixCS2.pt."),

            InvalidServerId => new FriendlySiteError(
                InvalidServerId,
                "Introduz um ID válido de quatro dígitos."),

            EndpointConflict => new FriendlySiteError(
                EndpointConflict,
                "Este endereço e porta já estão associados a outro servidor."),

            ServerNotAutomatic => new FriendlySiteError(
                ServerNotAutomatic,
                "Este servidor não está configurado para sincronização automática no site."),

            InvalidToken => new FriendlySiteError(
                InvalidToken,
                "Não foi possível autenticar a integração. Verifica as credenciais nas configurações avançadas.",
                IsAuthError: true),

            InvalidInstallationId => new FriendlySiteError(
                InvalidInstallationId,
                "A identificação desta instalação não é válida.",
                IsAuthError: true),

            ServerNotAuthorized => new FriendlySiteError(
                ServerNotAuthorized,
                "Esta instalação não possui autorização para sincronizar este servidor.",
                IsAuthError: true),

            StaleState => new FriendlySiteError(
                StaleState,
                "A sincronização está a recuperar um estado anterior."),

            _ when httpStatusCode == 401 => new FriendlySiteError(
                InvalidToken,
                "Não foi possível autenticar a integração. Verifica as credenciais nas configurações avançadas.",
                IsAuthError: true),

            _ when httpStatusCode == 403 => new FriendlySiteError(
                ServerNotAuthorized,
                "Esta instalação não possui autorização para sincronizar este servidor.",
                IsAuthError: true),

            _ when httpStatusCode == 404 => new FriendlySiteError(
                UnknownServerId,
                "O ID introduzido não existe no MixCS2.pt."),

            _ when !string.IsNullOrWhiteSpace(fallbackMessage) => new FriendlySiteError(
                string.IsNullOrEmpty(code) ? "SYNC_ERROR" : code,
                fallbackMessage.Trim()),

            _ => new FriendlySiteError(
                httpStatusCode.HasValue ? $"HTTP_{httpStatusCode.Value}" : "NETWORK_ERROR",
                "Não foi possível comunicar com o MixCS2.pt neste momento.")
        };
    }

    public static bool IsArchivedError(string? code, string? message = null) =>
        string.Equals(code?.Trim(), ServerArchived, StringComparison.OrdinalIgnoreCase)
        || (message?.Contains(ServerArchived, StringComparison.OrdinalIgnoreCase) == true)
        || (message?.Contains("arquivado no MixCS2.pt", StringComparison.OrdinalIgnoreCase) == true);

    private static readonly string[] AllKnownCodes =
    [
        ServerArchived,
        ServerDisassociated,
        UnknownServerId,
        InvalidServerId,
        EndpointConflict,
        ServerNotAutomatic,
        InvalidToken,
        InvalidInstallationId,
        ServerNotAuthorized,
        StaleState
    ];
}
