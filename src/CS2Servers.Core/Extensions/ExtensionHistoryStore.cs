using System.Text;
using System.Text.Json;

namespace CS2Servers.Core.Extensions;

public sealed class ExtensionHistoryStore
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<IReadOnlyList<ExtensionHistoryEntry>> LoadAsync(string installationRoot, CancellationToken token = default)
    {
        string path = Path.Combine(installationRoot, "extensions-history.json");
        if (!File.Exists(path)) return [];
        await gate.WaitAsync(token);
        try
        {
            return JsonSerializer.Deserialize<List<ExtensionHistoryEntry>>(await File.ReadAllTextAsync(path, token)) ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return [];
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task AppendAsync(string installationRoot, ExtensionHistoryEntry entry, CancellationToken token = default)
    {
        Directory.CreateDirectory(installationRoot);
        string path = Path.Combine(installationRoot, "extensions-history.json");
        await gate.WaitAsync(token);
        try
        {
            List<ExtensionHistoryEntry> existing;
            if (File.Exists(path))
            {
                try { existing = JsonSerializer.Deserialize<List<ExtensionHistoryEntry>>(await File.ReadAllTextAsync(path, token)) ?? []; }
                catch (Exception ex) when (ex is JsonException or IOException) { existing = []; }
            }
            else
            {
                existing = [];
            }

            existing.Add(entry);
            var trimmed = existing.TakeLast(200).ToArray();
            string tmp = path + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(trimmed, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false), token);
            File.Move(tmp, path, true);
        }
        finally
        {
            gate.Release();
        }
    }
}
