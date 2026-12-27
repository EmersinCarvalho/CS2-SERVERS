using System.Net;
using System.Net.Http;
using System.Text.Json;
using CS2Servers.Contracts;

namespace CS2Servers.Core.Integrations;

/// <summary>
/// Controlled public IPv4 discovery for site synchronization.
/// Temporary network failures NEVER erase the last valid known IP.
/// Never claims <see cref="ExternalReachabilityState.Confirmed"/> solely from knowing a public IP.
/// </summary>
public sealed class PublicIpDiscoveryService
{
    private static readonly string[] DefaultProviders =
    [
        "https://api.ipify.org?format=json",
        "https://ifconfig.me/ip",
        "https://ipinfo.io/ip"
    ];

    private static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(5);
    private readonly Func<CancellationToken, Task<string?>> publicIpLoader;
    private readonly Func<CancellationToken, Task<ExternalReachabilityState>>? reachabilityProbe;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan cacheTtl;
    private readonly object sync = new();

    private string? lastValidIp;
    private DateTimeOffset? lastCheckedAtUtc;
    private DateTimeOffset? lastAttemptAtUtc;
    private bool lastAttemptFailed;
    private ExternalReachabilityState lastReachability = ExternalReachabilityState.Unavailable;
    private string statusSummary = "Ainda não verificado.";

    public PublicIpDiscoveryService(
        Func<CancellationToken, Task<string?>>? publicIpLoader = null,
        Func<CancellationToken, Task<ExternalReachabilityState>>? reachabilityProbe = null,
        TimeProvider? timeProvider = null,
        TimeSpan? cacheTtl = null,
        HttpMessageHandler? httpHandler = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.cacheTtl = cacheTtl ?? DefaultCacheTtl;
        this.reachabilityProbe = reachabilityProbe;
        if (publicIpLoader is not null)
        {
            this.publicIpLoader = publicIpLoader;
        }
        else
        {
            var client = httpHandler is null
                ? new HttpClient { Timeout = TimeSpan.FromMilliseconds(3500) }
                : new HttpClient(httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromMilliseconds(3500) };
            this.publicIpLoader = token => FetchPublicIpAsync(client, token);
        }
    }

    public void SeedLastValidIp(string? ip, DateTimeOffset? checkedAtUtc)
    {
        if (!IsPublicIPv4(ip)) return;
        lock (sync)
        {
            lastValidIp ??= ip!.Trim();
            lastCheckedAtUtc ??= checkedAtUtc;
            if (lastReachability == ExternalReachabilityState.Unavailable)
                lastReachability = ExternalReachabilityState.Unverified;
            statusSummary = "IP público restaurado do último registo válido.";
        }
    }

    public PublicIpSnapshotDto GetCurrentSnapshot()
    {
        lock (sync)
        {
            return new PublicIpSnapshotDto(
                CurrentIp: lastAttemptFailed ? null : lastValidIp,
                LastValidIp: lastValidIp,
                Reachability: lastReachability,
                StatusSummary: statusSummary,
                LastCheckedAtUtc: lastCheckedAtUtc,
                IsUsingCachedFallback: lastAttemptFailed && !string.IsNullOrWhiteSpace(lastValidIp));
        }
    }

    public async Task<PublicIpSnapshotDto> ResolveAsync(bool forceRefresh = false, CancellationToken token = default)
    {
        var now = timeProvider.GetUtcNow();
        lock (sync)
        {
            if (!forceRefresh && lastAttemptAtUtc.HasValue && (now - lastAttemptAtUtc.Value) < cacheTtl)
                return GetCurrentSnapshot();
        }

        string? discovered = null;
        try
        {
            discovered = await publicIpLoader(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            discovered = null;
        }

        string? validIp = IsPublicIPv4(discovered) ? discovered!.Trim() : null;
        ExternalReachabilityState reachability;
        if (validIp is null)
        {
            reachability = ExternalReachabilityState.Unavailable;
        }
        else if (reachabilityProbe is not null)
        {
            try { reachability = await reachabilityProbe(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { reachability = ExternalReachabilityState.Unverified; }
        }
        else
        {
            // Knowing a public IP NEVER confirms external reachability (NAT/firewall not probed from outside).
            reachability = ExternalReachabilityState.Unverified;
        }

        lock (sync)
        {
            lastAttemptAtUtc = now;
            if (validIp is not null)
            {
                bool changed = lastValidIp is not null && !string.Equals(lastValidIp, validIp, StringComparison.Ordinal);
                lastValidIp = validIp;
                lastCheckedAtUtc = now;
                lastAttemptFailed = false;
                lastReachability = reachability;
                statusSummary = reachability switch
                {
                    ExternalReachabilityState.Confirmed => changed
                        ? $"IP público atualizado ({validIp}) · acessibilidade externa confirmada."
                        : $"Acessibilidade externa confirmada ({validIp}).",
                    ExternalReachabilityState.CgnatLikely => $"CGNAT/duplo NAT provável ({validIp}).",
                    _ => changed
                        ? $"IP público atualizado ({validIp}) · acesso externo não confirmado."
                        : $"IP público detetado ({validIp}) · acesso externo não confirmado."
                };
            }
            else
            {
                lastAttemptFailed = true;
                lastReachability = ExternalReachabilityState.Unavailable;
                statusSummary = !string.IsNullOrWhiteSpace(lastValidIp)
                    ? $"Falha temporária na consulta do IP público; mantido último IP válido ({lastValidIp})."
                    : "Não foi possível obter o IP público neste momento.";
            }

            return GetCurrentSnapshot();
        }
    }

    public static bool IsPublicIPv4(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        if (!IPAddress.TryParse(trimmed, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        byte[] bytes = ip.GetAddressBytes();
        if (bytes[0] is 0 or 10 or 127) return false;
        if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) return false;
        if (bytes[0] == 169 && bytes[1] == 254) return false;
        if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return false;
        if (bytes[0] == 192 && bytes[1] == 168) return false;
        if (bytes[0] >= 224) return false;
        return true;
    }

    private static async Task<string?> FetchPublicIpAsync(HttpClient client, CancellationToken token)
    {
        foreach (string url in DefaultProviders)
        {
            try
            {
                string body = (await client.GetStringAsync(url, token).ConfigureAwait(false)).Trim();
                if (body.StartsWith('{'))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("ip", out var prop) && prop.ValueKind == JsonValueKind.String)
                    {
                        string? candidate = prop.GetString()?.Trim();
                        if (IsPublicIPv4(candidate)) return candidate;
                    }
                }
                else if (IsPublicIPv4(body))
                {
                    return body;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Try next provider.
            }
        }
        return null;
    }
}
