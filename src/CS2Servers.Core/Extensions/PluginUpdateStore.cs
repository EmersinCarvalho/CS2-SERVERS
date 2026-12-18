using System.Text;
using System.Text.Json;
using CS2Servers.Core.Backups;

namespace CS2Servers.Core.Extensions;

public sealed class PluginUpdateStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxHistoryEntries = 200;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly SemaphoreSlim ioGate = new(1, 1);

    public static string GetStorePath(string installationRoot) =>
        Path.Combine(installationRoot, "plugin-updates.json");

    public async Task<PluginUpdateStoreDocument> LoadAsync(string installationRoot, CancellationToken token = default)
    {
        string path = GetStorePath(installationRoot);
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!File.Exists(path))
                return CreateEmpty();

            var doc = await TryDeserializeAsync(path, token).ConfigureAwait(false);
            if (doc is not null)
                return Normalize(doc);

            string bak = path + ".bak";
            if (File.Exists(bak))
            {
                var bakDoc = await TryDeserializeAsync(bak, token).ConfigureAwait(false);
                if (bakDoc is not null)
                    return Normalize(bakDoc);
            }

            return CreateEmpty();
        }
        finally
        {
            ioGate.Release();
        }
    }

    public async Task SaveAsync(string installationRoot, PluginUpdateStoreDocument document, CancellationToken token = default)
    {
        Directory.CreateDirectory(installationRoot);
        string path = GetStorePath(installationRoot);
        string tmp = path + ".tmp";
        string bak = path + ".bak";

        var normalized = Normalize(document);
        string json = JsonSerializer.Serialize(normalized, JsonOptions);

        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), token).ConfigureAwait(false);
            if (File.Exists(path))
                File.Copy(path, bak, overwrite: true);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            ioGate.Release();
        }
    }

    private static PluginUpdateStoreDocument CreateEmpty() =>
        new(CurrentSchemaVersion, new PluginAutoUpdateSettings(), [], [], []);

    private static async Task<PluginUpdateStoreDocument?> TryDeserializeAsync(string path, CancellationToken token)
    {
        try
        {
            string raw = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<PluginUpdateStoreDocument>(raw, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static PluginUpdateStoreDocument Normalize(PluginUpdateStoreDocument doc)
    {
        var settings = (doc.Settings ?? new PluginAutoUpdateSettings()) with
        {
            CheckIntervalMinutes = PluginAutoUpdateSettings.NormalizeInterval(doc.Settings?.CheckIntervalMinutes ?? 60),
            LastCheckSummary = Sanitize(doc.Settings?.LastCheckSummary),
            PriorityAlert = Sanitize(doc.Settings?.PriorityAlert)
        };

        var queue = (doc.Queue ?? [])
            .Select(q => q with
            {
                LastError = Sanitize(q.LastError),
                DeferReason = Sanitize(q.DeferReason)
            })
            .ToArray();

        var quarantine = (doc.Quarantine ?? [])
            .Select(q => q with
            {
                Reason = Sanitize(q.Reason) ?? "Falha de atualização.",
                RollbackResult = Sanitize(q.RollbackResult) ?? ""
            })
            .ToArray();

        var history = (doc.History ?? [])
            .TakeLast(MaxHistoryEntries)
            .Select(h => h with
            {
                Result = Sanitize(h.Result) ?? h.Result,
                FailureReason = Sanitize(h.FailureReason),
                RollbackResult = Sanitize(h.RollbackResult)
            })
            .ToArray();

        return new PluginUpdateStoreDocument(CurrentSchemaVersion, settings, queue, quarantine, history);
    }

    private static string? Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        return BackupCrypto.SanitizeLogOrHistoryForPortableExport(text);
    }
}
