using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CS2Servers.Contracts;

namespace CS2Servers.Core.Notifications;

public sealed record ExternalAlertSendResult(
    bool Succeeded,
    string Summary,
    int? StatusCode = null,
    bool RateLimited = false,
    bool FilteredOut = false);

public interface IExternalAlertChannel : IDisposable
{
    string ChannelName { get; }

    Task<ExternalAlertSendResult> SendAsync(
        NotificationItemDto notification,
        ExternalAlertSettingsDto settings,
        string? decryptedWebhookUrl,
        CancellationToken token = default);

    Task<ExternalAlertSendResult> SendTestAsync(
        ExternalAlertSettingsDto settings,
        string? decryptedWebhookUrl,
        CancellationToken token = default);
}

public sealed class DiscordWebhookAlertChannel : IExternalAlertChannel
{
    private static readonly string[] AllowedHosts =
    [
        "discord.com",
        "discordapp.com",
        "canary.discord.com",
        "ptb.discord.com"
    ];

    private readonly HttpClient httpClient;
    private readonly bool ownsClient;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan retryDelayOverride;
    private readonly SemaphoreSlim rateGate = new(1, 1);
    private DateTimeOffset? lastSentUtc;
    private int disposed;

    public DiscordWebhookAlertChannel(
        HttpMessageHandler? messageHandler = null,
        TimeProvider? timeProvider = null,
        TimeSpan? retryDelayOverride = null)
    {
        if (messageHandler is null)
        {
            httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            ownsClient = true;
        }
        else
        {
            httpClient = new HttpClient(messageHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };
            ownsClient = true;
        }
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.retryDelayOverride = retryDelayOverride ?? TimeSpan.FromMilliseconds(400);
    }

    public string ChannelName => "DiscordWebhook";

    public static bool TryValidateWebhookUrl(string? url, out Uri? validatedUri, out string? error)
    {
        validatedUri = null;
        error = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            error = "Webhook Discord não configurado.";
            return false;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            error = "URL de webhook inválido.";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "Apenas HTTPS é permitido para webhooks Discord.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo) || uri.HostNameType != UriHostNameType.Dns || !uri.IsDefaultPort)
        {
            error = "Destino webhook rejeitado pela política anti-SSRF.";
            return false;
        }

        bool allowedHost = AllowedHosts.Any(h => string.Equals(uri.Host, h, StringComparison.OrdinalIgnoreCase));
        if (!allowedHost || !uri.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.OrdinalIgnoreCase))
        {
            error = "Apenas endpoints oficiais Discord (/api/webhooks/...) são permitidos.";
            return false;
        }

        validatedUri = uri;
        return true;
    }

    public static bool ShouldDispatch(NotificationItemDto item, ExternalAlertSettingsDto settings)
    {
        if (!settings.Enabled)
            return false;

        if (settings.NotifyCriticalAlerts && item.Category == NotificationCategory.Critical)
            return true;

        if (settings.NotifyServerFailures &&
            item.Source == NotificationSource.Cs2Server &&
            item.Category is NotificationCategory.Error or NotificationCategory.Critical)
            return true;

        if (settings.NotifyRecoveries &&
            item.Source == NotificationSource.AutoRecovery &&
            item.Category is NotificationCategory.Success or NotificationCategory.Warning or NotificationCategory.Error)
            return true;

        if (settings.NotifyRollbacks &&
            (item.Title.Contains("revert", StringComparison.OrdinalIgnoreCase) ||
             item.Title.Contains("rollback", StringComparison.OrdinalIgnoreCase) ||
             item.DeduplicationKey.Contains("rollback", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (settings.NotifyBackupFailures &&
            item.Source == NotificationSource.Backups &&
            item.Category is NotificationCategory.Error or NotificationCategory.Critical)
            return true;

        if (settings.NotifyUpdatesCompleted &&
            item.Source is NotificationSource.Cs2Base or NotificationSource.SteamCmd or NotificationSource.Frameworks or NotificationSource.Plugins or NotificationSource.Workshop or NotificationSource.Updater &&
            item.Category is NotificationCategory.Success or NotificationCategory.Error)
            return true;

        return false;
    }

    public async Task<ExternalAlertSendResult> SendAsync(
        NotificationItemDto notification,
        ExternalAlertSettingsDto settings,
        string? decryptedWebhookUrl,
        CancellationToken token = default)
    {
        if (Volatile.Read(ref disposed) != 0)
            return new ExternalAlertSendResult(false, "Canal externo encerrado.");

        if (!ShouldDispatch(notification, settings))
            return new ExternalAlertSendResult(true, "Notificação filtrada pelas preferências do canal.", FilteredOut: true);

        if (!TryValidateWebhookUrl(decryptedWebhookUrl, out var uri, out var validationError))
            return new ExternalAlertSendResult(false, validationError!);

        int minInterval = Math.Clamp(settings.MinIntervalSeconds, 5, 3600);
        await rateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var now = timeProvider.GetUtcNow();
            if (lastSentUtc is DateTimeOffset prev && (now - prev) < TimeSpan.FromSeconds(minInterval))
                return new ExternalAlertSendResult(false, $"Limite de frequência ativo (aguarde {minInterval}s).", RateLimited: true);

            lastSentUtc = now;
        }
        finally
        {
            rateGate.Release();
        }

        string safeTitle = SensitiveDataSanitizer.SanitizeText(notification.Title);
        string safeDesc = SensitiveDataSanitizer.SanitizeText(notification.Description);
        string safeComp = SensitiveDataSanitizer.SanitizeText(notification.InstanceOrComponentId ?? "Sistema");
        string safeCorr = SensitiveDataSanitizer.SanitizeText(notification.CorrelationId);

        string payloadJson = JsonSerializer.Serialize(new
        {
            username = "CS2 Servers V2",
            content = $"[{notification.Category}] **{safeTitle}**",
            embeds = new[]
            {
                new
                {
                    title = safeTitle,
                    description = safeDesc,
                    color = notification.Category switch
                    {
                        NotificationCategory.Critical or NotificationCategory.Error => 15158332,
                        NotificationCategory.Warning => 16760576,
                        NotificationCategory.Success => 3066993,
                        _ => 3447003
                    },
                    fields = new[]
                    {
                        new { name = "Origem", value = notification.Source.ToString(), inline = true },
                        new { name = "Alvo", value = safeComp, inline = true },
                        new { name = "Correlação", value = safeCorr, inline = true }
                    },
                    timestamp = notification.LastOccurrenceUtc.ToString("O")
                }
            }
        });

        return await PostWithBoundedRetryAsync(uri!, payloadJson, token).ConfigureAwait(false);
    }

    public async Task<ExternalAlertSendResult> SendTestAsync(
        ExternalAlertSettingsDto settings,
        string? decryptedWebhookUrl,
        CancellationToken token = default)
    {
        if (Volatile.Read(ref disposed) != 0)
            return new ExternalAlertSendResult(false, "Canal externo encerrado.");

        if (!TryValidateWebhookUrl(decryptedWebhookUrl, out var uri, out var validationError))
            return new ExternalAlertSendResult(false, validationError!);

        string payloadJson = JsonSerializer.Serialize(new
        {
            username = "CS2 Servers V2",
            content = "[Teste] Ligação ao canal externo Discord validada com sucesso (CS2 Servers V2)."
        });

        return await PostWithBoundedRetryAsync(uri!, payloadJson, token).ConfigureAwait(false);
    }

    private async Task<ExternalAlertSendResult> PostWithBoundedRetryAsync(Uri uri, string payloadJson, CancellationToken token)
    {
        const int maxAttempts = 2;
        int? lastCode = null;
        string lastError = "Erro desconhecido ao contactar Discord.";

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
                using var resp = await httpClient.PostAsync(uri, content, token).ConfigureAwait(false);
                lastCode = (int)resp.StatusCode;

                if (resp.IsSuccessStatusCode)
                    return new ExternalAlertSendResult(true, $"Alerta externo enviado (HTTP {lastCode}).", lastCode);

                bool transient = resp.StatusCode == HttpStatusCode.TooManyRequests || (int)resp.StatusCode >= 500;
                lastError = $"Discord devolveu HTTP {lastCode}.";
                if (!transient || attempt == maxAttempts)
                    return new ExternalAlertSendResult(false, lastError, lastCode, RateLimited: resp.StatusCode == HttpStatusCode.TooManyRequests);

                TimeSpan wait = retryDelayOverride;
                if (resp.Headers.RetryAfter?.Delta is TimeSpan delta && delta > TimeSpan.Zero)
                    wait = delta <= TimeSpan.FromSeconds(5) ? delta : TimeSpan.FromSeconds(5);

                await Task.Delay(wait, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new ExternalAlertSendResult(false, "Envio de alerta externo cancelado.", lastCode);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                lastError = SensitiveDataSanitizer.SanitizeText(ex.Message);
                if (attempt < maxAttempts)
                {
                    try { await Task.Delay(retryDelayOverride, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return new ExternalAlertSendResult(false, "Envio de alerta externo cancelado."); }
                }
            }
        }

        return new ExternalAlertSendResult(false, lastError, lastCode);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        if (ownsClient)
            httpClient.Dispose();
        rateGate.Dispose();
    }
}
