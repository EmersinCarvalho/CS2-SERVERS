using System.Text;
using System.Text.Json;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Maps;

public sealed class MapRotationStore
{
    public string RotationsFilePath { get; }

    public MapRotationStore(string profileDirectory)
    {
        RotationsFilePath = Path.Combine(Path.GetFullPath(profileDirectory), "rotations.json");
    }

    public async Task<InstanceMapRotation> GetRotationAsync(string instanceId, string fallbackInitialMap, CancellationToken token = default)
    {
        var all = await LoadAllAsync(token);
        if (all.TryGetValue(instanceId, out var existing))
            return existing;

        string initial = MapCatalogService.IsValidMapOrWorkshopReference(fallbackInitialMap) ? fallbackInitialMap.Trim() : "de_mirage";
        return new InstanceMapRotation(instanceId, initial, [initial], null, true);
    }

    public async Task<IReadOnlyDictionary<string, InstanceMapRotation>> GetAllRotationsAsync(CancellationToken token = default) =>
        await LoadAllAsync(token);

    public async Task<InstanceMapRotation> SaveRotationAsync(
        InstanceMapRotation rotation,
        IReadOnlyCollection<string>? availableMapIds = null,
        CancellationToken token = default)
    {
        var validated = ValidateRotation(rotation, availableMapIds);

        Directory.CreateDirectory(Path.GetDirectoryName(RotationsFilePath)!);
        await using var gate = new FileStream(RotationsFilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var all = await ReadAllInternalAsync(token);
        all[validated.InstanceId] = validated;

        string json = JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true });
        string tmp = RotationsFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, json, new UTF8Encoding(false), token);
            File.Move(tmp, RotationsFilePath, true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }

        return validated;
    }

    public static InstanceMapRotation ValidateRotation(
        InstanceMapRotation rotation,
        IReadOnlyCollection<string>? availableMapIds = null)
    {
        if (string.IsNullOrWhiteSpace(rotation.InstanceId))
            throw new ArgumentException("ID da instância inválido.");

        if (!MapCatalogService.IsValidMapOrWorkshopReference(rotation.InitialMap))
            throw new InvalidDataException($"Mapa inicial '{rotation.InitialMap}' inválido.");

        var cleanedMaps = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string map in rotation.Maps)
        {
            string trimmed = map.Trim();
            if (!MapCatalogService.IsValidMapOrWorkshopReference(trimmed))
                throw new InvalidDataException($"Identificador de mapa inválido na rotação: '{map}'.");
            if (availableMapIds is not null && !availableMapIds.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"O mapa '{trimmed}' não está disponível na instalação.");
            if (seen.Add(trimmed))
                cleanedMaps.Add(trimmed);
        }

        if (availableMapIds is not null && !availableMapIds.Contains(rotation.InitialMap, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException($"O mapa inicial '{rotation.InitialMap}' não está disponível na instalação.");

        string? collectionId = string.IsNullOrWhiteSpace(rotation.WorkshopCollectionId) ? null : rotation.WorkshopCollectionId.Trim();
        if (collectionId is not null && !SteamWorkshopService.IsValidWorkshopId(collectionId))
            throw new InvalidDataException("ID da coleção Steam Workshop inválido.");

        return rotation with
        {
            InitialMap = rotation.InitialMap.Trim(),
            Maps = cleanedMaps,
            WorkshopCollectionId = collectionId
        };
    }

    public static string? GetNextMap(InstanceMapRotation rotation, string currentMap)
    {
        if (rotation.Maps.Count == 0) return null;
        int idx = -1;
        for (int i = 0; i < rotation.Maps.Count; i++)
        {
            if (string.Equals(rotation.Maps[i], currentMap, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        if (idx < 0) return rotation.Maps[0];
        return rotation.Maps[(idx + 1) % rotation.Maps.Count];
    }

    public static IReadOnlyList<string> BuildRotationCfgLines(InstanceMapRotation rotation)
    {
        var lines = new List<string>
        {
            "// Rotacao de mapas (Etapa 09)",
            $"mp_match_end_changelevel {(rotation.AutoAdvance ? 1 : 0)}",
            $"mp_endmatch_votenextmap {(rotation.AutoAdvance ? 0 : 1)}"
        };
        string? next = GetNextMap(rotation, rotation.InitialMap);
        if (!string.IsNullOrWhiteSpace(next) && MapCatalogService.IsValidMapIdentifier(next))
            lines.Add($"nextlevel \"{next}\"");

        return lines;
    }

    private async Task<Dictionary<string, InstanceMapRotation>> LoadAllAsync(CancellationToken token)
    {
        if (!File.Exists(RotationsFilePath)) return new(StringComparer.Ordinal);
        try { return await ReadAllInternalAsync(token); }
        catch (Exception ex) when (ex is JsonException or IOException) { return new(StringComparer.Ordinal); }
    }

    private async Task<Dictionary<string, InstanceMapRotation>> ReadAllInternalAsync(CancellationToken token)
    {
        if (!File.Exists(RotationsFilePath)) return new(StringComparer.Ordinal);
        string text = await File.ReadAllTextAsync(RotationsFilePath, token);
        return JsonSerializer.Deserialize<Dictionary<string, InstanceMapRotation>>(text)
            ?? new Dictionary<string, InstanceMapRotation>(StringComparer.Ordinal);
    }
}
