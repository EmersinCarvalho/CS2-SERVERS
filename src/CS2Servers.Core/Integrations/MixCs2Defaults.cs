namespace CS2Servers.Core.Integrations;

/// <summary>
/// Predefined public defaults for the native MixCS2.pt integration.
/// Never stores secret tokens or credentials.
/// </summary>
public static class MixCs2Defaults
{
    public const string SiteId = "site-mixcs2";
    public const string Name = "MixCS2.pt";
    public const string ApiUrl = "https://api.mixcs2.pt/api/integrations/cs2-servers";
    public const string InstallationId = "instalacao-principal";
    public const string DevPanelUrl = "https://mixcs2.pt/dev";
    public const int HeartbeatIntervalSeconds = 60;
    public const int HeartbeatTimeoutSeconds = 180;
    public const int RequestTimeoutSeconds = 12;

    public static bool IsMixCs2Record(string? name, string? apiUrl)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            string n = name.Trim();
            if (string.Equals(n, Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "MixCS2", StringComparison.OrdinalIgnoreCase)
                || string.Equals(n, "Dotrak", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(apiUrl))
        {
            if (Uri.TryCreate(apiUrl.Trim(), UriKind.Absolute, out var uri))
            {
                string host = uri.Host;
                if (host.EndsWith("mixcs2.pt", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            if (apiUrl.Contains("mixcs2.pt", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
