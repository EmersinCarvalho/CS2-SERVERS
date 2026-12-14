using System.Text;
using System.Text.Json;

namespace CS2Servers.Core.Backups;

public sealed class BackupMetadataStore
{
    public const int MaxHistoryEntries = 300;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string ProfileDirectory { get; }
    public string SettingsPath => Path.Combine(ProfileDirectory, "backup-settings.json");
    public string IndexPath => Path.Combine(ProfileDirectory, "backup-index.json");
    public string HistoryPath => Path.Combine(ProfileDirectory, "backup-history.json");

    private readonly SemaphoreSlim gate = new(1, 1);

    public BackupMetadataStore(string profileDirectory)
    {
        ProfileDirectory = Path.GetFullPath(profileDirectory);
    }

    public BackupSettings CreateDefaultSettings() =>
        new(
            Path.Combine(ProfileDirectory, "Backups"),
            BackupComponents.DefaultFull,
            new BackupRetentionPolicy(MaxCount: 10, MaxAgeDays: 30, MaxTotalBytes: null),
            AutoRecoveryPointsEnabled: true);

    public async Task<BackupSettings> LoadSettingsAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            var settings = await ReadJsonAsync<BackupSettings>(SettingsPath, token);
            if (settings is not null && !string.IsNullOrWhiteSpace(settings.StorageDirectory))
                return settings;
            return CreateDefaultSettings();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveSettingsAsync(BackupSettings settings, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try { await WriteJsonAtomicAsync(SettingsPath, settings, token); }
        finally { gate.Release(); }
    }

    public async Task<IReadOnlyList<BackupCatalogEntry>> LoadIndexAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try { return await ReadJsonAsync<List<BackupCatalogEntry>>(IndexPath, token) ?? []; }
        finally { gate.Release(); }
    }

    public async Task SaveIndexAsync(IEnumerable<BackupCatalogEntry> entries, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            var ordered = entries
                .OrderByDescending(e => e.CreatedAtUtc)
                .ToArray();
            await WriteJsonAtomicAsync(IndexPath, ordered, token);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<BackupHistoryEntry>> LoadHistoryAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try { return await ReadJsonAsync<List<BackupHistoryEntry>>(HistoryPath, token) ?? []; }
        finally { gate.Release(); }
    }

    public async Task AppendHistoryAsync(BackupHistoryEntry entry, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            var list = await ReadJsonAsync<List<BackupHistoryEntry>>(HistoryPath, token) ?? [];
            list.Add(entry);
            if (list.Count > MaxHistoryEntries)
                list.RemoveRange(0, list.Count - MaxHistoryEntries);
            await WriteJsonAtomicAsync(HistoryPath, list, token);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<T?> ReadJsonAsync<T>(string path, CancellationToken token)
    {
        if (File.Exists(path))
        {
            try { return JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(path, token)); }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        }
        string bak = path + ".bak";
        if (File.Exists(bak))
        {
            try { return JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(bak, token)); }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        }
        return default;
    }

    private static async Task WriteJsonAtomicAsync<T>(string path, T value, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var lockStream = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        string json = JsonSerializer.Serialize(value, JsonOptions);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), token);
            if (File.Exists(path))
                File.Replace(tmp, path, path + ".bak");
            else
                File.Move(tmp, path);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}
