using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CS2Servers.Core.Observation;

public sealed record LocalConnectionInfo(
    string LocalIp,
    int Port,
    string Endpoint,
    string ConsoleCommand,
    string SteamUrl,
    bool IsLoopbackFallback);

public enum ExternalDiagnosticStatus
{
    NotChecked,
    InsufficientData,
    CgnatLikely,
    DirectNatUnverified
}

public sealed record ExternalConnectionDiagnostic(
    ExternalDiagnosticStatus Status,
    string? PublicIp,
    string? WanIp,
    int Port,
    string? PublicConsoleCommand,
    bool HasSufficientData,
    string Summary,
    string Detail,
    DateTimeOffset? CheckedAtUtc);

public sealed partial class ConnectionDiagnosticsService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromMilliseconds(3500);
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = RequestTimeout
    };

    [GeneratedRegex(@"^location:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex UpnpLocationRegex();

    [GeneratedRegex(@"<service>[\s\S]*?</service>", RegexOptions.IgnoreCase)]
    private static partial Regex UpnpServiceBlockRegex();

    [GeneratedRegex(@"<controlURL>([^<]+)</controlURL>", RegexOptions.IgnoreCase)]
    private static partial Regex UpnpControlUrlRegex();

    [GeneratedRegex(@"<serviceType>([^<]+)</serviceType>", RegexOptions.IgnoreCase)]
    private static partial Regex UpnpServiceTypeRegex();

    [GeneratedRegex(@"<NewExternalIPAddress>([^<]+)</NewExternalIPAddress>", RegexOptions.IgnoreCase)]
    private static partial Regex UpnpExternalIpRegex();

    private readonly Func<string?> localIpProvider;
    private readonly Func<CancellationToken, Task<string?>> publicIpProvider;
    private readonly Func<CancellationToken, Task<string?>> wanIpProvider;
    private readonly object cacheLock = new();

    private (string? Ip, DateTimeOffset At)? cachedPublicIp;
    private (string? Ip, DateTimeOffset At)? cachedWanIp;

    public ConnectionDiagnosticsService(
        Func<string?>? localIpProvider = null,
        Func<CancellationToken, Task<string?>>? publicIpProvider = null,
        Func<CancellationToken, Task<string?>>? wanIpProvider = null)
    {
        this.localIpProvider = localIpProvider ?? DetectLocalIPv4;
        this.publicIpProvider = publicIpProvider ?? FetchPublicIpAsync;
        this.wanIpProvider = wanIpProvider ?? FetchWanIpViaUpnpAsync;
    }

    public LocalConnectionInfo GetLocalConnection(int port)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        string? detected = localIpProvider();
        bool fallback = string.IsNullOrWhiteSpace(detected) || detected == "127.0.0.1";
        string ip = fallback ? "127.0.0.1" : detected!;
        string endpoint = $"{ip}:{port}";
        return new LocalConnectionInfo(
            ip,
            port,
            endpoint,
            $"connect {endpoint}",
            $"steam://connect/{endpoint}",
            fallback);
    }

    public async Task<ExternalConnectionDiagnostic> DiagnoseExternalAsync(int port, bool isServerRunning, CancellationToken token = default)
    {
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port));

        string? publicIp = await GetCachedAsync(() => cachedPublicIp, v => cachedPublicIp = v, publicIpProvider, token);
        string? wanIp = await GetCachedAsync(() => cachedWanIp, v => cachedWanIp = v, wanIpProvider, token);
        var now = DateTimeOffset.UtcNow;

        if (string.IsNullOrWhiteSpace(publicIp))
        {
            return new ExternalConnectionDiagnostic(
                ExternalDiagnosticStatus.InsufficientData,
                null,
                wanIp,
                port,
                null,
                false,
                "Dados insuficientes",
                "IP público indisponível (sem ligação à Internet ou falha de consulta). A ligação local continua utilizável.",
                now);
        }

        string publicCommand = $"connect {publicIp}:{port}";

        if (string.IsNullOrWhiteSpace(wanIp))
        {
            return new ExternalConnectionDiagnostic(
                ExternalDiagnosticStatus.InsufficientData,
                publicIp,
                null,
                port,
                publicCommand,
                false,
                "Dados insuficientes (IP WAN desconhecido)",
                $"IP público observado: {publicIp}, mas o IP WAN do router não respondeu por UPnP. Não há dados suficientes para confirmar NAT direto ou encaminhamento externo.",
                now);
        }

        if (IsPrivateOrCgnatIPv4(wanIp) || !string.Equals(publicIp, wanIp, StringComparison.Ordinal))
        {
            return new ExternalConnectionDiagnostic(
                ExternalDiagnosticStatus.CgnatLikely,
                publicIp,
                wanIp,
                port,
                publicCommand,
                true,
                "CGNAT / duplo NAT provável (inferido)",
                $"IP público ({publicIp}) difere do IP WAN do router ({wanIp}) ou WAN está em gama privada/CGNAT. Ligação externa direta improvável sem IPv4 público dedicado.",
                now);
        }

        string runningNote = isServerRunning
            ? $"Instância ativa na porta {port}."
            : $"Instância parada; iniciar antes de testar.";
        return new ExternalConnectionDiagnostic(
            ExternalDiagnosticStatus.DirectNatUnverified,
            publicIp,
            wanIp,
            port,
            publicCommand,
            true,
            "IP público direto (acesso externo não validado)",
            $"IP público e IP WAN coincidem ({publicIp}). {runningNote} O encaminhamento da porta {port} UDP/TCP no router e firewall não foi testado a partir do exterior.",
            now);
    }

    private async Task<string?> GetCachedAsync(
        Func<(string? Ip, DateTimeOffset At)?> getter,
        Action<(string? Ip, DateTimeOffset At)> setter,
        Func<CancellationToken, Task<string?>> loader,
        CancellationToken token)
    {
        lock (cacheLock)
        {
            var cached = getter();
            if (cached is not null && DateTimeOffset.UtcNow - cached.Value.At < CacheTtl)
                return cached.Value.Ip;
        }

        string? loaded = null;
        try { loaded = await loader(token); }
        catch (OperationCanceledException) { throw; }
        catch { }

        lock (cacheLock) setter((loaded, DateTimeOffset.UtcNow));
        return loaded;
    }

    private static string? DetectLocalIPv4()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(addr.Address))
                        return addr.Address.ToString();
                }
            }
        }
        catch { }
        return null;
    }

    private static async Task<string?> FetchPublicIpAsync(CancellationToken token)
    {
        foreach (string url in new[] { "https://api.ipify.org?format=json", "https://ifconfig.me/ip", "https://ipinfo.io/ip" })
        {
            try
            {
                string body = (await SharedHttp.GetStringAsync(url, token)).Trim();
                if (body.StartsWith('{'))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("ip", out var prop) && prop.ValueKind == JsonValueKind.String)
                    {
                        string? ip = prop.GetString()?.Trim();
                        if (IsValidIPv4(ip)) return ip;
                    }
                }
                else if (IsValidIPv4(body))
                {
                    return body;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }
        return null;
    }

    private static async Task<string?> FetchWanIpViaUpnpAsync(CancellationToken token)
    {
        try
        {
            string? location = await DiscoverUpnpLocationAsync(token);
            if (string.IsNullOrWhiteSpace(location)) return null;

            string description = await SharedHttp.GetStringAsync(location, token);
            string? serviceBlock = UpnpServiceBlockRegex().Matches(description)
                .Select(m => m.Value)
                .FirstOrDefault(s => s.Contains("WANIPConnection", StringComparison.OrdinalIgnoreCase)
                                  || s.Contains("WANPPPConnection", StringComparison.OrdinalIgnoreCase));
            if (serviceBlock is null) return null;

            string? controlRel = UpnpControlUrlRegex().Match(serviceBlock) is { Success: true } cm ? cm.Groups[1].Value.Trim() : null;
            string? serviceType = UpnpServiceTypeRegex().Match(serviceBlock) is { Success: true } sm ? sm.Groups[1].Value.Trim() : null;
            if (string.IsNullOrEmpty(controlRel) || string.IsNullOrEmpty(serviceType)) return null;

            Uri controlUri = new(new Uri(location), controlRel);
            string soap =
                $"""
                <?xml version="1.0"?>
                <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/">
                  <s:Body><u:GetExternalIPAddress xmlns:u="{serviceType}"></u:GetExternalIPAddress></s:Body>
                </s:Envelope>
                """;
            using var req = new HttpRequestMessage(HttpMethod.Post, controlUri)
            {
                Content = new StringContent(soap, Encoding.UTF8, "text/xml")
            };
            req.Headers.Add("SOAPAction", $"\"{serviceType}#GetExternalIPAddress\"");
            using var resp = await SharedHttp.SendAsync(req, token);
            string respText = await resp.Content.ReadAsStringAsync(token);
            var ipMatch = UpnpExternalIpRegex().Match(respText);
            string? wanIp = ipMatch.Success ? ipMatch.Groups[1].Value.Trim() : null;
            return IsValidIPv4(wanIp) ? wanIp : null;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static async Task<string?> DiscoverUpnpLocationAsync(CancellationToken token)
    {
        using var udp = new UdpClient();
        udp.EnableBroadcast = true;
        string msg =
            "M-SEARCH * HTTP/1.1\r\n" +
            "HOST: 239.255.255.250:1900\r\n" +
            "MAN: \"ssdp:discover\"\r\n" +
            "MX: 2\r\n" +
            "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n";
        byte[] payload = Encoding.ASCII.GetBytes(msg);
        await udp.SendAsync(payload, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900), token);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(2500);
        try
        {
            var result = await udp.ReceiveAsync(cts.Token);
            string text = Encoding.UTF8.GetString(result.Buffer);
            var match = UpnpLocationRegex().Match(text);
            return match.Success ? match.Groups[1].Value.Trim() : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    public static bool IsValidIPv4(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var parts = value.Split('.');
        if (parts.Length != 4) return false;
        return parts.All(p => int.TryParse(p, out int n) && n >= 0 && n <= 255 && n.ToString() == p);
    }

    public static bool IsPrivateOrCgnatIPv4(string ip)
    {
        if (!IPAddress.TryParse(ip, out var addr) || addr.AddressFamily != AddressFamily.InterNetwork)
            return false;
        byte[] b = addr.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);
    }
}
