using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Core.Backups;

namespace CS2Servers.Core.Autonomous;

public enum ServerOperationalIntent
{
    ShouldRun,
    ManuallyStopped,
    InMaintenance,
    TemporarilySuspended,
    Failed,
    RecoveryBlocked
}

public sealed record InstanceIntentRecord(
    string InstanceId,
    ServerOperationalIntent Intent,
    string Reason,
    DateTimeOffset UpdatedAtUtc,
    int? LastKnownPid = null,
    Guid? LastRunId = null,
    bool AuthorizedForRestore = false)
{
    public static InstanceIntentRecord Default(string instanceId) =>
        new(instanceId, ServerOperationalIntent.ManuallyStopped, "Inicialmente parado", DateTimeOffset.UtcNow, AuthorizedForRestore: false);
}

public sealed record OperationalIntentDocument(
    int SchemaVersion,
    IReadOnlyDictionary<string, InstanceIntentRecord> Intents);

public sealed class OperationalIntentStore
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string profileDirectory;
    private readonly SemaphoreSlim ioGate = new(1, 1);

    public OperationalIntentStore(string profileDirectory)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
    }

    public string StorePath => Path.Combine(profileDirectory, "operational-intent.json");

    public async Task<OperationalIntentDocument> LoadAsync(CancellationToken token = default)
    {
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await LoadUnlockedAsync(token).ConfigureAwait(false);
        }
        finally
        {
            ioGate.Release();
        }
    }

    public async Task<InstanceIntentRecord> GetIntentAsync(string instanceId, CancellationToken token = default)
    {
        var doc = await LoadAsync(token).ConfigureAwait(false);
        return doc.Intents.TryGetValue(instanceId, out var rec)
            ? rec
            : InstanceIntentRecord.Default(instanceId);
    }

    public async Task<InstanceIntentRecord> SetIntentAsync(
        string instanceId,
        ServerOperationalIntent intent,
        string reason,
        int? pid = null,
        Guid? runId = null,
        bool? authorizedForRestoreOverride = null,
        CancellationToken token = default)
    {
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var doc = await LoadUnlockedAsync(token).ConfigureAwait(false);
            var map = new Dictionary<string, InstanceIntentRecord>(doc.Intents, StringComparer.Ordinal);
            bool authorized = authorizedForRestoreOverride ?? (intent switch
            {
                ServerOperationalIntent.ShouldRun => true,
                ServerOperationalIntent.InMaintenance => doc.Intents.TryGetValue(instanceId, out var prev) && prev.AuthorizedForRestore,
                ServerOperationalIntent.TemporarilySuspended => doc.Intents.TryGetValue(instanceId, out var prev2) && prev2.AuthorizedForRestore,
                _ => false
            });

            var rec = new InstanceIntentRecord(
                instanceId,
                intent,
                BackupCrypto.SanitizeLogOrHistoryForPortableExport(reason),
                DateTimeOffset.UtcNow,
                pid,
                runId,
                authorized);
            map[instanceId] = rec;

            await SaveUnlockedAsync(new OperationalIntentDocument(CurrentSchemaVersion, new ReadOnlyDictionary<string, InstanceIntentRecord>(map)), token).ConfigureAwait(false);
            return rec;
        }
        finally
        {
            ioGate.Release();
        }
    }

    private async Task<OperationalIntentDocument> LoadUnlockedAsync(CancellationToken token)
    {
        foreach (string candidate in new[] { StorePath, StorePath + ".bak" })
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                string raw = await File.ReadAllTextAsync(candidate, token).ConfigureAwait(false);
                var doc = JsonSerializer.Deserialize<OperationalIntentDocument>(raw, JsonOptions);
                if (doc is not null)
                    return Normalize(doc);
            }
            catch
            {
            }
        }

        return new OperationalIntentDocument(
            CurrentSchemaVersion,
            new ReadOnlyDictionary<string, InstanceIntentRecord>(new Dictionary<string, InstanceIntentRecord>(StringComparer.Ordinal)));
    }

    private async Task SaveUnlockedAsync(OperationalIntentDocument doc, CancellationToken token)
    {
        Directory.CreateDirectory(profileDirectory);
        string tmp = StorePath + ".tmp";
        string bak = StorePath + ".bak";
        string json = JsonSerializer.Serialize(Normalize(doc), JsonOptions);
        try
        {
            await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), token).ConfigureAwait(false);
            if (File.Exists(StorePath))
                File.Copy(StorePath, bak, overwrite: true);
            File.Move(tmp, StorePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static OperationalIntentDocument Normalize(OperationalIntentDocument doc)
    {
        var map = new Dictionary<string, InstanceIntentRecord>(StringComparer.Ordinal);
        if (doc.Intents is not null)
        {
            foreach (var kv in doc.Intents)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null) continue;
                map[kv.Key] = kv.Value with
                {
                    InstanceId = kv.Key,
                    Reason = BackupCrypto.SanitizeLogOrHistoryForPortableExport(kv.Value.Reason ?? "")
                };
            }
        }
        return new OperationalIntentDocument(CurrentSchemaVersion, new ReadOnlyDictionary<string, InstanceIntentRecord>(map));
    }
}
