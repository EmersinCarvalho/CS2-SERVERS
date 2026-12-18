using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;

namespace CS2Servers.Core.SelfUpdate;

public sealed class SelfUpdateSettingsStore
{
    public static readonly int[] AllowedCheckIntervalsHours = [1, 3, 6, 12, 24];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string profileDirectory;
    private readonly SemaphoreSlim ioGate = new(1, 1);

    public SelfUpdateSettingsStore(string profileDirectory)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
    }

    public string SettingsPath => Path.Combine(profileDirectory, "self-update-settings.json");

    public static SelfUpdateSettingsDto CreateDefaults() => new(
        Policy: SelfUpdatePolicy.CheckAndNotify,
        Channel: UpdateChannel.Stable,
        CheckIntervalHours: 6,
        LastCheckUtc: null,
        NextCheckUtc: null,
        CachedETag: null,
        QuarantinedVersions: [],
        History: [],
        ConfiguredChannelUrl: null);

    public async Task<SelfUpdateSettingsDto> LoadAsync(CancellationToken token = default)
    {
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (string path in new[] { SettingsPath, SettingsPath + ".bak" })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var doc = JsonSerializer.Deserialize<SelfUpdateSettingsDto>(
                        await File.ReadAllTextAsync(path, token).ConfigureAwait(false),
                        JsonOptions);
                    if (doc is not null)
                        return Normalize(doc);
                }
                catch { }
            }
            return CreateDefaults();
        }
        finally
        {
            ioGate.Release();
        }
    }

    public async Task<SelfUpdateSettingsDto> SaveAsync(
        SelfUpdateSettingsDto settings,
        bool isProductionChannelAuthenticated,
        CancellationToken token = default)
    {
        if (settings.Policy == SelfUpdatePolicy.Automatic && !isProductionChannelAuthenticated)
            throw new InvalidOperationException("A política Automática só pode ser ativada quando existir um canal oficial autenticado configurado.");

        var normalized = Normalize(settings);
        await SaveCoreAsync(normalized, token).ConfigureAwait(false);
        return normalized;
    }

    public async Task<SelfUpdateSettingsDto> UpdateCheckMetadataAsync(
        DateTimeOffset lastCheckUtc,
        DateTimeOffset nextCheckUtc,
        string? cachedETag,
        CancellationToken token = default)
    {
        var cur = await LoadAsync(token).ConfigureAwait(false);
        var updated = cur with
        {
            LastCheckUtc = lastCheckUtc,
            NextCheckUtc = nextCheckUtc,
            CachedETag = cachedETag ?? cur.CachedETag
        };
        await SaveCoreAsync(updated, token).ConfigureAwait(false);
        return updated;
    }

    public async Task<SelfUpdateSettingsDto> QuarantineVersionAsync(string version, CancellationToken token = default)
    {
        var cur = await LoadAsync(token).ConfigureAwait(false);
        var list = cur.QuarantinedVersions.ToList();
        if (!list.Contains(version, StringComparer.OrdinalIgnoreCase))
            list.Add(version);
        var updated = cur with { QuarantinedVersions = list };
        await SaveCoreAsync(updated, token).ConfigureAwait(false);
        return updated;
    }

    public async Task<SelfUpdateSettingsDto> ClearQuarantineAsync(string? version = null, CancellationToken token = default)
    {
        var cur = await LoadAsync(token).ConfigureAwait(false);
        var list = string.IsNullOrWhiteSpace(version)
            ? new List<string>()
            : cur.QuarantinedVersions.Where(v => !string.Equals(v, version, StringComparison.OrdinalIgnoreCase)).ToList();
        var updated = cur with { QuarantinedVersions = list };
        await SaveCoreAsync(updated, token).ConfigureAwait(false);
        return updated;
    }

    public async Task<SelfUpdateSettingsDto> AppendHistoryAsync(SelfUpdateHistoryEntryDto entry, CancellationToken token = default)
    {
        var cur = await LoadAsync(token).ConfigureAwait(false);
        var list = cur.History.ToList();
        list.Add(entry);
        if (list.Count > 40)
            list.RemoveRange(0, list.Count - 40);
        var updated = cur with { History = list };
        await SaveCoreAsync(updated, token).ConfigureAwait(false);
        return updated;
    }

    private async Task SaveCoreAsync(SelfUpdateSettingsDto doc, CancellationToken token)
    {
        await ioGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(profileDirectory);
            string tmp = SettingsPath + ".tmp";
            string bak = SettingsPath + ".bak";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(doc, JsonOptions), new UTF8Encoding(false), token).ConfigureAwait(false);
            if (File.Exists(SettingsPath))
                File.Copy(SettingsPath, bak, overwrite: true);
            File.Move(tmp, SettingsPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(SettingsPath + ".tmp")) File.Delete(SettingsPath + ".tmp"); } catch { }
            ioGate.Release();
        }
    }

    private static SelfUpdateSettingsDto Normalize(SelfUpdateSettingsDto s)
    {
        int interval = AllowedCheckIntervalsHours.Contains(s.CheckIntervalHours) ? s.CheckIntervalHours : 6;
        return s with
        {
            CheckIntervalHours = interval,
            QuarantinedVersions = (s.QuarantinedVersions ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            History = (s.History ?? []).TakeLast(40).ToArray()
        };
    }
}
