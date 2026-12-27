using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core.Catalog;

namespace CS2Servers.Core.Integrations;

public sealed class PersistedSiteInstanceState
{
    public string ManagerInstanceId { get; set; } = string.Empty;
    public int SiteServerId { get; set; }
    public bool Enabled { get; set; } = true;
    public string? LastSentIp { get; set; }
    public int LastSentPort { get; set; }
    public SitePublishedInstanceStatus LastSentStatus { get; set; } = SitePublishedInstanceStatus.Offline;
    public bool LastProcessStarted { get; set; }
    public bool LastCs2Ready { get; set; }
    public ExternalReachabilityState LastExternalReachability { get; set; } = ExternalReachabilityState.Unavailable;
    public string? LastReason { get; set; }
    public DateTimeOffset? LastConfirmedAtUtc { get; set; }
    public string? LastError { get; set; }
}

public sealed class PersistedSiteIntegrationRecord
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = "Dotrak";
    public string ApiUrl { get; set; } = string.Empty;
    public string InstallationId { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public bool IsPaused { get; set; }
    public SitePublishHealthRule HealthRule { get; set; } = SitePublishHealthRule.RequireCs2ReadyAndPublicIp;
    public int HeartbeatIntervalSeconds { get; set; } = 60;
    public SiteConnectionState ConnectionState { get; set; } = SiteConnectionState.NotConfigured;
    public DateTimeOffset? LastSyncAtUtc { get; set; }
    public DateTimeOffset? NextSyncAtUtc { get; set; }
    public string? LastError { get; set; }
    public int ConsecutiveFailures { get; set; }
    public long LastSequence { get; set; }
    public List<PersistedSiteInstanceState> Mappings { get; set; } = [];
    public List<SiteSyncHistoryEntryDto> History { get; set; } = [];
}

public sealed class SiteIntegrationStoreDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string? LastValidPublicIp { get; set; }
    public DateTimeOffset? LastPublicIpCheckedAtUtc { get; set; }
    public List<PersistedSiteIntegrationRecord> Sites { get; set; } = [];
}

public sealed class SiteIntegrationStore
{
    public const int MaxHistoryEntriesPerSite = 100;
    public const string ConfigFileName = "site-integrations.json";
    public const string SecretsFileName = "site-integrations.secrets.protected";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string configPath;
    private readonly string secretsPath;
    private readonly SemaphoreSlim gate = new(1, 1);

    public SiteIntegrationStore(string profileDirectory)
    {
        string dir = Path.GetFullPath(profileDirectory);
        configPath = Path.Combine(dir, ConfigFileName);
        secretsPath = Path.Combine(dir, SecretsFileName);
    }

    public string ConfigPath => configPath;
    public string SecretsPath => secretsPath;

    public async Task<SiteIntegrationStoreDocument> LoadAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await LoadUnlockedAsync(token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveAsync(SiteIntegrationStoreDocument doc, CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await SaveUnlockedAsync(doc, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<Dictionary<string, string>> LoadSecretsAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await LoadSecretsUnlockedAsync(token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string?> GetCredentialAsync(string siteId, CancellationToken token = default)
    {
        var map = await LoadSecretsAsync(token).ConfigureAwait(false);
        return map.TryGetValue(siteId, out string? secret) && !string.IsNullOrWhiteSpace(secret) ? secret : null;
    }

    public async Task SetCredentialAsync(string siteId, string secret, CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var map = await LoadSecretsUnlockedAsync(token).ConfigureAwait(false);
            map[siteId] = secret.Trim();
            await SaveSecretsUnlockedAsync(map, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RemoveCredentialAsync(string siteId, CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var map = await LoadSecretsUnlockedAsync(token).ConfigureAwait(false);
            if (map.Remove(siteId))
                await SaveSecretsUnlockedAsync(map, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SiteIntegrationStoreDocument> LoadUnlockedAsync(CancellationToken token)
    {
        if (!File.Exists(configPath))
            return new SiteIntegrationStoreDocument();

        try
        {
            byte[] raw = await File.ReadAllBytesAsync(configPath, token).ConfigureAwait(false);
            byte[] plain = ProfileProtection.IsProtected(raw) ? ProfileProtection.Decode(raw) : raw;
            var doc = JsonSerializer.Deserialize<SiteIntegrationStoreDocument>(plain, JsonOptions);
            return doc ?? new SiteIntegrationStoreDocument();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new SiteIntegrationStoreDocument();
        }
    }

    private async Task SaveUnlockedAsync(SiteIntegrationStoreDocument doc, CancellationToken token)
    {
        string? dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        byte[] plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(doc, JsonOptions));
        byte[] encoded = OperatingSystem.IsWindows() ? ProfileProtection.Encode(plain) : plain;
        await WriteAtomicallyAsync(configPath, encoded, token).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, string>> LoadSecretsUnlockedAsync(CancellationToken token)
    {
        if (!File.Exists(secretsPath))
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            byte[] raw = await File.ReadAllBytesAsync(secretsPath, token).ConfigureAwait(false);
            byte[] plain = ProfileProtection.IsProtected(raw) ? ProfileProtection.Decode(raw) : raw;
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(plain, JsonOptions);
            return parsed is null
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task SaveSecretsUnlockedAsync(Dictionary<string, string> secrets, CancellationToken token)
    {
        string? dir = Path.GetDirectoryName(secretsPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        byte[] plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(secrets, JsonOptions));
        byte[] encoded = OperatingSystem.IsWindows() ? ProfileProtection.Encode(plain) : plain;
        await WriteAtomicallyAsync(secretsPath, encoded, token).ConfigureAwait(false);
    }

    private static async Task WriteAtomicallyAsync(string destinationPath, byte[] bytes, CancellationToken token)
    {
        string tempPath = destinationPath + ".tmp";
        await File.WriteAllBytesAsync(tempPath, bytes, token).ConfigureAwait(false);
        File.Move(tempPath, destinationPath, overwrite: true);
    }
}
