using System.Text;
using System.Text.Json;
using CS2Servers.Core.Backups;

namespace CS2Servers.Core.Maintenance;

public sealed class MaintenanceQueueStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxHistoryEntries = 250;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly SemaphoreSlim ioGate = new(1, 1);

    public static string GetStorePath(string profileDirectory) =>
        Path.Combine(Path.GetFullPath(profileDirectory), "maintenance-queue.json");

    public async Task<MaintenanceStoreDocument> LoadAsync(string profileDirectory, CancellationToken token = default)
    {
        string path = GetStorePath(profileDirectory);
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
                return CreateEmpty();

            var doc = await TryDeserializeAsync(path, token).ConfigureAwait(false);
            if (doc is not null)
                return NormalizeAndMigrate(doc);

            string bak = path + ".bak";
            if (File.Exists(bak))
            {
                var bakDoc = await TryDeserializeAsync(bak, token).ConfigureAwait(false);
                if (bakDoc is not null)
                    return NormalizeAndMigrate(bakDoc);
            }

            return CreateEmpty();
        }
        finally
        {
            ioGate.Release();
        }
    }

    public async Task SaveAsync(string profileDirectory, MaintenanceStoreDocument document, CancellationToken token = default)
    {
        string fullDir = Path.GetFullPath(profileDirectory);
        Directory.CreateDirectory(fullDir);
        string path = GetStorePath(fullDir);
        string tmp = path + ".tmp";
        string bak = path + ".bak";

        var normalized = NormalizeAndMigrate(document);
        string json = JsonSerializer.Serialize(normalized, JsonOptions);

        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), token).ConfigureAwait(false);
            if (File.Exists(path))
                File.Copy(path, bak, overwrite: true);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(tmp, path, overwrite: true);
                    break;
                }
                catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(25 * attempt, token).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            ioGate.Release();
        }
    }

    private static MaintenanceStoreDocument CreateEmpty() =>
        new(
            CurrentSchemaVersion,
            new MaintenancePolicy(),
            [],
            [],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

    private static async Task<MaintenanceStoreDocument?> TryDeserializeAsync(string path, CancellationToken token)
    {
        try
        {
            string raw = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<MaintenanceStoreDocument>(raw, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static MaintenanceStoreDocument NormalizeAndMigrate(MaintenanceStoreDocument doc)
    {
        // Forward/backward compatible defaults for SchemaVersion <= CurrentSchemaVersion
        var policy = doc.Policy ?? new MaintenancePolicy();
        var normPolicy = policy with
        {
            MaxAttempts = Math.Clamp(policy.MaxAttempts, 1, 20),
            BaseBackoffMinutes = Math.Clamp(policy.BaseBackoffMinutes, 1, 240),
            MaxBackoffMinutes = Math.Clamp(policy.MaxBackoffMinutes, 5, 1440),
            AntiStarvationAgeBoostMinutes = Math.Clamp(policy.AntiStarvationAgeBoostMinutes, 5, 1440),
            NotifyBeforeStopSeconds = Math.Clamp(policy.NotifyBeforeStopSeconds, 0, 600),
            AllowedDaysOfWeek = policy.AllowedDaysOfWeek?.Distinct().ToArray() ?? []
        };

        var queue = (doc.Queue ?? [])
            .Select(SanitizeRecord)
            .ToArray();

        var history = (doc.History ?? [])
            .TakeLast(MaxHistoryEntries)
            .Select(SanitizeRecord)
            .ToArray();

        var blocked = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (doc.BlockedBasesRequiringRecovery is not null)
        {
            foreach (var kv in doc.BlockedBasesRequiringRecovery)
                blocked[kv.Key] = Sanitize(kv.Value) ?? "Recuperação manual necessária.";
        }

        return new MaintenanceStoreDocument(CurrentSchemaVersion, normPolicy, queue, history, blocked);
    }

    private static MaintenanceOperationRecord SanitizeRecord(MaintenanceOperationRecord rec) =>
        rec with
        {
            ResultSummary = Sanitize(rec.ResultSummary),
            FailureReason = Sanitize(rec.FailureReason),
            DeferReason = Sanitize(rec.DeferReason),
            PayloadJson = Sanitize(rec.PayloadJson),
            Progress = rec.Progress is null
                ? new MaintenanceProgressInfo(rec.State.ToDisplayLabel(), null, null)
                : rec.Progress with
                {
                    Detail = Sanitize(rec.Progress.Detail)
                }
        };

    private static string? Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        return BackupCrypto.SanitizeLogOrHistoryForPortableExport(text);
    }
}
