using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Core.Backups;

namespace CS2Servers.Core.Updates;

public sealed class ComponentUpdateStore
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxHistoryEntries = 300;
    public const int MinCheckIntervalMinutes = 5;
    public const int MaxCheckIntervalMinutes = 10_080; // 7 days

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SemaphoreSlim ioGate = new(1, 1);

    public static string GetStorePath(string profileDirectory) =>
        Path.Combine(Path.GetFullPath(profileDirectory), "component-updates.json");

    public async Task<ComponentUpdateStoreDocument> LoadAsync(string profileDirectory, CancellationToken token = default)
    {
        string path = GetStorePath(profileDirectory);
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

    public async Task SaveAsync(string profileDirectory, ComponentUpdateStoreDocument document, CancellationToken token = default)
    {
        string dir = Path.GetFullPath(profileDirectory);
        Directory.CreateDirectory(dir);
        string path = GetStorePath(dir);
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

    public static int NormalizeInterval(ManagedComponentKind kind, int intervalMinutes)
    {
        if (intervalMinutes <= 0)
            return kind.GetDefaultCheckIntervalMinutes();
        return Math.Clamp(intervalMinutes, MinCheckIntervalMinutes, MaxCheckIntervalMinutes);
    }

    public static ComponentUpdateStoreDocument CreateEmpty() =>
        new(
            CurrentSchemaVersion,
            new ReadOnlyDictionary<string, BaseUpdateSettings>(new Dictionary<string, BaseUpdateSettings>(StringComparer.OrdinalIgnoreCase)),
            [],
            []);

    private static async Task<ComponentUpdateStoreDocument?> TryDeserializeAsync(string path, CancellationToken token)
    {
        try
        {
            string raw = await File.ReadAllTextAsync(path, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            return JsonSerializer.Deserialize<ComponentUpdateStoreDocument>(raw, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static ComponentUpdateStoreDocument Normalize(ComponentUpdateStoreDocument doc)
    {
        var baseSettings = new Dictionary<string, BaseUpdateSettings>(StringComparer.OrdinalIgnoreCase);
        if (doc.BaseSettings is not null)
        {
            foreach (var kv in doc.BaseSettings)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value is null)
                    continue;
                baseSettings[kv.Key] = kv.Value with
                {
                    BaseCanonicalKey = kv.Key,
                    PriorityAlertMessage = Sanitize(kv.Value.PriorityAlertMessage)
                };
            }
        }

        var dedupComponents = new Dictionary<string, ComponentUpdateRecord>(StringComparer.OrdinalIgnoreCase);
        if (doc.Components is not null)
        {
            foreach (var raw in doc.Components)
            {
                if (raw is null || string.IsNullOrWhiteSpace(raw.BaseCanonicalKey))
                    continue;

                var policy = raw.ComponentKind.SupportsOptionalPolicy(raw.Policy)
                    ? raw.Policy
                    : ComponentUpdatePolicy.Manual;

                var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (raw.ExtraMetadata is not null)
                {
                    foreach (var kv in raw.ExtraMetadata)
                    {
                        if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                        string? cleaned = Sanitize(kv.Value);
                        if (cleaned is not null)
                            meta[kv.Key] = cleaned;
                    }
                }

                // Clear any transient InProgress state recovered cold after unexpected termination.
                var normalizedState = raw.State is ComponentUpdateState.Checking
                    or ComponentUpdateState.Downloading
                    or ComponentUpdateState.Updating
                    or ComponentUpdateState.Validating
                    ? ComponentUpdateState.Unknown
                    : raw.State;

                string key = $"{raw.BaseCanonicalKey}|{raw.ComponentKind}";
                dedupComponents[key] = raw with
                {
                    DisplayName = string.IsNullOrWhiteSpace(raw.DisplayName) ? raw.ComponentKind.ToDisplayName() : raw.DisplayName,
                    OfficialSource = string.IsNullOrWhiteSpace(raw.OfficialSource) ? raw.ComponentKind.ToOfficialSource() : raw.OfficialSource,
                    Policy = policy,
                    PinnedVersion = policy == ComponentUpdatePolicy.Pinned ? raw.PinnedVersion : null,
                    AutomaticEnabled = policy == ComponentUpdatePolicy.Automatic && raw.AutomaticEnabled,
                    CheckIntervalMinutes = NormalizeInterval(raw.ComponentKind, raw.CheckIntervalMinutes),
                    State = normalizedState,
                    CompatibilityDetail = Sanitize(raw.CompatibilityDetail),
                    LastResultSummary = Sanitize(raw.LastResultSummary),
                    RecoveryState = Sanitize(raw.RecoveryState),
                    ExtraMetadata = new ReadOnlyDictionary<string, string>(meta)
                };
            }
        }

        var history = (doc.RecentHistory ?? [])
            .Where(h => h is not null)
            .TakeLast(MaxHistoryEntries)
            .Select(h => h with
            {
                Summary = Sanitize(h.Summary) ?? ""
            })
            .ToArray();

        return new ComponentUpdateStoreDocument(
            CurrentSchemaVersion,
            new ReadOnlyDictionary<string, BaseUpdateSettings>(baseSettings),
            dedupComponents.Values.OrderBy(c => c.BaseCanonicalKey, StringComparer.OrdinalIgnoreCase).ThenBy(c => (int)c.ComponentKind).ToArray(),
            history);
    }

    private static string? Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        return BackupCrypto.SanitizeLogOrHistoryForPortableExport(text);
    }
}
