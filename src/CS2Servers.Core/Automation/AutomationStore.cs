using System.Text;
using System.Text.Json;

namespace CS2Servers.Core.Automation;

public sealed class AutomationStore
{
    public const int MaxHistoryEntries = 300;
    public string FilePath { get; }
    public string BackupPath => FilePath + ".bak";
    private readonly SemaphoreSlim gate = new(1, 1);

    public AutomationStore(string profileDirectory)
    {
        FilePath = Path.Combine(Path.GetFullPath(profileDirectory), "automations.json");
    }

    public async Task<AutomationStoreDocument> LoadAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            return await ReadInternalAsync(token);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveAsync(AutomationStoreDocument document, CancellationToken token = default)
    {
        var normalized = document with
        {
            SchemaVersion = 1,
            History = document.History.TakeLast(MaxHistoryEntries).ToArray()
        };

        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        await gate.WaitAsync(token);
        try
        {
            await using var fileLock = new FileStream(FilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            string json = JsonSerializer.Serialize(normalized, new JsonSerializerOptions { WriteIndented = true });
            string tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), token);
                if (File.Exists(FilePath))
                    File.Replace(tmp, FilePath, BackupPath);
                else
                    File.Move(tmp, FilePath);
            }
            finally
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<AutomationStoreDocument> ReadInternalAsync(CancellationToken token)
    {
        if (File.Exists(FilePath))
        {
            try
            {
                var doc = JsonSerializer.Deserialize<AutomationStoreDocument>(await File.ReadAllTextAsync(FilePath, token));
                if (doc is not null && doc.SchemaVersion == 1)
                    return doc;
            }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        }

        if (File.Exists(BackupPath))
        {
            try
            {
                var backup = JsonSerializer.Deserialize<AutomationStoreDocument>(await File.ReadAllTextAsync(BackupPath, token));
                if (backup is not null && backup.SchemaVersion == 1)
                    return backup;
            }
            catch (Exception ex) when (ex is JsonException or IOException) { }
        }

        return new AutomationStoreDocument(1, [], [], []);
    }
}
