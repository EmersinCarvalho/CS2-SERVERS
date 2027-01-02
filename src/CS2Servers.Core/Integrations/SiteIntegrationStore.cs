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
    public string? LastErrorCode { get; set; }
    public string? LastTechnicalDetail { get; set; }
    public long? LastAcceptedSequence { get; set; }
    public DateTimeOffset? LastServerObservedAtUtc { get; set; }
    public string? LastStaleReason { get; set; }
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
    public long LastSentSequence { get; set; }
    public long? LastAcceptedSequence { get; set; }
    public DateTimeOffset? LastConfirmedAtUtc { get; set; }
    public DateTimeOffset? LastServerObservedAtUtc { get; set; }
    public string? LastStaleReason { get; set; }
    public string? LastFailureDetail { get; set; }
    public bool IsBuiltInMixCs2 { get; set; }
    public string? LastErrorCode { get; set; }
    public DateTimeOffset? LastReconciledAtUtc { get; set; }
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
    private readonly string backupConfigPath;
    private readonly string lockPath;
    private readonly string secretsPath;
    private readonly string backupSecretsPath;
    private readonly SemaphoreSlim gate = new(1, 1);

    public SiteIntegrationStore(string profileDirectory)
    {
        string dir = Path.GetFullPath(profileDirectory);
        configPath = Path.Combine(dir, ConfigFileName);
        backupConfigPath = configPath + ".bak";
        lockPath = configPath + ".lock";
        secretsPath = Path.Combine(dir, SecretsFileName);
        backupSecretsPath = secretsPath + ".bak";
    }

    public string ConfigPath => configPath;
    public string BackupConfigPath => backupConfigPath;
    public string SecretsPath => secretsPath;

    public async Task<SiteIntegrationStoreDocument> LoadAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var fileLock = await AcquireFileLockAsync(token).ConfigureAwait(false);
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
            using var fileLock = await AcquireFileLockAsync(token).ConfigureAwait(false);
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
            using var fileLock = await AcquireFileLockAsync(token).ConfigureAwait(false);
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
            using var fileLock = await AcquireFileLockAsync(token).ConfigureAwait(false);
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
            using var fileLock = await AcquireFileLockAsync(token).ConfigureAwait(false);
            var map = await LoadSecretsUnlockedAsync(token).ConfigureAwait(false);
            if (map.Remove(siteId))
                await SaveSecretsUnlockedAsync(map, token).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<FileStream?> AcquireFileLockAsync(CancellationToken token)
    {
        string? dir = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var deadline = Environment.TickCount64 + 5000;
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                await Task.Delay(25, token).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException) when (Environment.TickCount64 < deadline)
            {
                await Task.Delay(25, token).ConfigureAwait(false);
            }
        }
    }

    private async Task<SiteIntegrationStoreDocument> LoadUnlockedAsync(CancellationToken token)
    {
        var primary = await TryReadDocumentAsync(configPath, token).ConfigureAwait(false);
        if (primary is not null)
            return primary;

        var backup = await TryReadDocumentAsync(backupConfigPath, token).ConfigureAwait(false);
        if (backup is not null)
        {
            // Restore valid backup only after verifying primary was unreadable/corrupt.
            try
            {
                byte[] backupBytes = await File.ReadAllBytesAsync(backupConfigPath, token).ConfigureAwait(false);
                await WriteAtomicallyAsync(configPath, backupBytes, backupPath: null, token).ConfigureAwait(false);
            }
            catch (IOException) { }
            return backup;
        }

        return new SiteIntegrationStoreDocument();
    }

    private static async Task<SiteIntegrationStoreDocument?> TryReadDocumentAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            byte[] raw = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            if (raw.Length == 0)
                return null;
            byte[] plain = ProfileProtection.IsProtected(raw) ? ProfileProtection.Decode(raw) : raw;
            return JsonSerializer.Deserialize<SiteIntegrationStoreDocument>(plain, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private async Task SaveUnlockedAsync(SiteIntegrationStoreDocument doc, CancellationToken token)
    {
        string? dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // Protect monotonic sequence across concurrent processes/restarts for the same site and installation.
        var onDisk = await TryReadDocumentAsync(configPath, token).ConfigureAwait(false)
            ?? await TryReadDocumentAsync(backupConfigPath, token).ConfigureAwait(false);
        if (onDisk is not null)
        {
            foreach (var site in doc.Sites)
            {
                var prev = onDisk.Sites.FirstOrDefault(s =>
                    string.Equals(s.Id, site.Id, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.InstallationId, site.InstallationId, StringComparison.OrdinalIgnoreCase));
                if (prev is null) continue;
                if (prev.LastSequence > site.LastSequence)
                    site.LastSequence = prev.LastSequence;
                if (prev.LastSentSequence > site.LastSentSequence)
                    site.LastSentSequence = prev.LastSentSequence;
                if (prev.LastAcceptedSequence.HasValue && (!site.LastAcceptedSequence.HasValue || prev.LastAcceptedSequence.Value > site.LastAcceptedSequence.Value))
                    site.LastAcceptedSequence = prev.LastAcceptedSequence;
            }
        }

        byte[] plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(doc, JsonOptions));
        byte[] encoded = OperatingSystem.IsWindows() ? ProfileProtection.Encode(plain) : plain;
        await WriteAtomicallyAsync(configPath, encoded, backupConfigPath, token).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, string>> LoadSecretsUnlockedAsync(CancellationToken token)
    {
        var primary = await TryReadSecretsAsync(secretsPath, token).ConfigureAwait(false);
        if (primary is not null)
            return primary;

        var backup = await TryReadSecretsAsync(backupSecretsPath, token).ConfigureAwait(false);
        if (backup is not null)
            return backup;

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<Dictionary<string, string>?> TryReadSecretsAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path))
            return null;

        try
        {
            byte[] raw = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            if (raw.Length == 0)
                return null;
            byte[] plain = ProfileProtection.IsProtected(raw) ? ProfileProtection.Decode(raw) : raw;
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(plain, JsonOptions);
            return parsed is null
                ? null
                : new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private async Task SaveSecretsUnlockedAsync(Dictionary<string, string> secrets, CancellationToken token)
    {
        string? dir = Path.GetDirectoryName(secretsPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        byte[] plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(secrets, JsonOptions));
        byte[] encoded = OperatingSystem.IsWindows() ? ProfileProtection.Encode(plain) : plain;
        await WriteAtomicallyAsync(secretsPath, encoded, backupSecretsPath, token).ConfigureAwait(false);
    }

    private static async Task WriteAtomicallyAsync(string destinationPath, byte[] bytes, string? backupPath, CancellationToken token)
    {
        string tempPath = $"{destinationPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await fs.WriteAsync(bytes, token).ConfigureAwait(false);
                await fs.FlushAsync(token).ConfigureAwait(false);
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(destinationPath))
            {
                if (!string.IsNullOrEmpty(backupPath))
                    File.Replace(tempPath, destinationPath, backupPath, ignoreMetadataErrors: true);
                else
                    File.Move(tempPath, destinationPath, overwrite: true);
            }
            else
            {
                File.Move(tempPath, destinationPath, overwrite: true);
                if (!string.IsNullOrEmpty(backupPath))
                {
                    try { File.Copy(destinationPath, backupPath, overwrite: true); } catch (IOException) { }
                }
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (IOException) { }
        }
    }
}
