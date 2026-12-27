using System.Text.RegularExpressions;
using CS2Servers.Core.Backups;

namespace CS2Servers.Core.Notifications;

public static partial class SensitiveDataSanitizer
{
    public static string SanitizeText(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        string cleaned = BackupCrypto.SanitizeLogOrHistoryForPortableExport(input);
        cleaned = DpapiBlobRegex().Replace(cleaned, "CS2V2-DPAPI-1.[oculto]");
        cleaned = GitHubTokenRegex().Replace(cleaned, "[token-oculto]");
        cleaned = BearerTokenRegex().Replace(cleaned, "Bearer [oculto]");
        cleaned = DiscordWebhookRegex().Replace(cleaned, "https://discord.com/api/webhooks/[oculto]");
        cleaned = PrivateKeyBlockRegex().Replace(cleaned, "[chave-privada-oculta]");
        cleaned = GenericSecretAssignmentRegex().Replace(cleaned, m => $"{m.Groups[1].Value}[oculto]");
        return cleaned;
    }

    public static string MaskWebhookUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "Não configurado";
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            return "[URL inválido]";
        return $"{uri.Scheme}://{uri.Host}/***/[webhook-protegido]";
    }

    [GeneratedRegex(@"CS2V2-DPAPI-1\.[A-Za-z0-9+/=_\-]+", RegexOptions.Compiled)]
    private static partial Regex DpapiBlobRegex();

    [GeneratedRegex(@"\b(?:ghp|gho|ghu|ghs|ghr|github_pat)_[A-Za-z0-9_]{10,}\b", RegexOptions.Compiled)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"https?://(?:(?:canary|ptb)\.)?(?:discord|discordapp)\.com/api/webhooks/\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DiscordWebhookRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PrivateKeyBlockRegex();

    [GeneratedRegex(@"((?:rcon_password|steam_token|github_token|webhookurl|passphrase|password|secret|apikey|site_token|sync_token|x-cs2-installation-id)\s*[=:]\s*)([^\s,;""']+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex GenericSecretAssignmentRegex();
}
