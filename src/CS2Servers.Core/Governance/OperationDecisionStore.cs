using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Core.Notifications;

namespace CS2Servers.Core.Governance;

public sealed record OperationDecisionRecord(
    string Id,
    string Action,
    string? InstanceId,
    string Reason,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    bool Succeeded,
    string Outcome,
    string Origin);

public sealed record OperationDecisionStoreDocument(
    int SchemaVersion,
    IReadOnlyList<OperationDecisionRecord> Entries);

public sealed class OperationDecisionStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxEntries = 500;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string profileDirectory;
    private readonly string storePath;
    private readonly string backupPath;
    private readonly SemaphoreSlim ioGate = new(1, 1);

    public OperationDecisionStore(string profileDirectory)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        storePath = Path.Combine(this.profileDirectory, "operation-decisions.json");
        backupPath = storePath + ".bak";
    }

    public string StorePath => storePath;

    public async Task<IReadOnlyList<OperationDecisionRecord>> LoadAsync(CancellationToken token = default)
    {
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return (await LoadUnlockedAsync(token).ConfigureAwait(false)).Entries;
        }
        finally
        {
            ioGate.Release();
        }
    }

    public async Task RecordAsync(OperationDecisionRecord record, CancellationToken token = default)
    {
        var sanitized = record with
        {
            Id = string.IsNullOrWhiteSpace(record.Id) ? Guid.NewGuid().ToString("N")[..12] : record.Id,
            Action = SensitiveDataSanitizer.SanitizeText(record.Action),
            InstanceId = string.IsNullOrWhiteSpace(record.InstanceId) ? null : record.InstanceId.Trim(),
            Reason = SensitiveDataSanitizer.SanitizeText(record.Reason),
            Outcome = SensitiveDataSanitizer.SanitizeText(record.Outcome),
            Origin = string.IsNullOrWhiteSpace(record.Origin) ? "Sistema" : record.Origin.Trim()
        };

        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await LoadUnlockedAsync(token).ConfigureAwait(false);
            var list = doc.Entries.ToList();
            list.Add(sanitized);
            if (list.Count > MaxEntries)
                list.RemoveRange(0, list.Count - MaxEntries);

            await SaveUnlockedAsync(new OperationDecisionStoreDocument(CurrentSchemaVersion, list), token).ConfigureAwait(false);
        }
        finally
        {
            ioGate.Release();
        }
    }

    private async Task<OperationDecisionStoreDocument> LoadUnlockedAsync(CancellationToken token)
    {
        foreach (string candidate in new[] { storePath, backupPath })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                string raw = await File.ReadAllTextAsync(candidate, token).ConfigureAwait(false);
                var doc = JsonSerializer.Deserialize<OperationDecisionStoreDocument>(raw, JsonOptions);
                if (doc?.Entries is not null)
                    return doc;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
            }
        }
        return new OperationDecisionStoreDocument(CurrentSchemaVersion, []);
    }

    private async Task SaveUnlockedAsync(OperationDecisionStoreDocument doc, CancellationToken token)
    {
        Directory.CreateDirectory(profileDirectory);
        string tmp = storePath + ".tmp";
        string json = JsonSerializer.Serialize(doc, JsonOptions);
        try
        {
            await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), token).ConfigureAwait(false);
            if (File.Exists(storePath))
                File.Copy(storePath, backupPath, overwrite: true);
            File.Move(tmp, storePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
