using System.Text.Json;
using System.Text.RegularExpressions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Maps;

public sealed partial class MapCatalogService
{
    [GeneratedRegex(@"loaded\s+spawngroup\(\s*1\)\s*:\s*(?:SV:\s*)?\[1:\s*([a-zA-Z0-9_/-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex StatusSpawngroupBracketRegex();

    [GeneratedRegex(@"^(?:loaded\s+spawngroup\([^)]+\)\s*:\s*|map\s*:\s*)([a-zA-Z0-9_/-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex StatusMapRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9_/-]{1,128}$")]
    private static partial Regex SafeMapIdRegex();

    private static readonly HashSet<string> OfficialMaps = new(StringComparer.OrdinalIgnoreCase)
    {
        "ar_baggage", "ar_pool_day", "ar_shoots", "ar_shoots_night",
        "cs_agency", "cs_italy", "cs_office",
        "de_ancient", "de_ancient_night", "de_anubis", "de_basalt", "de_brewery",
        "de_cache", "de_cbble", "de_debris", "de_dogtown", "de_dust2", "de_edin",
        "de_eldorado", "de_grail", "de_inferno", "de_jura", "de_mills", "de_mirage",
        "de_nuke", "de_overpass", "de_palais", "de_poseidon", "de_thera",
        "de_train", "de_vertigo", "de_whistle", "rush_001"
    };

    private static readonly string[] IgnoredPrefixes = ["graphics_settings", "lobby_mapveto", "workshop_preview_"];

    public static bool IsOfficialMap(string mapId) => OfficialMaps.Contains(mapId);

    public static bool IsValidMapIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        return SafeMapIdRegex().IsMatch(trimmed) && !trimmed.Contains("..", StringComparison.Ordinal);
    }

    public static bool TryExtractWorkshopId(string? value, out string workshopId)
    {
        workshopId = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        if (!trimmed.StartsWith("workshop:", StringComparison.OrdinalIgnoreCase)) return false;
        string candidate = trimmed["workshop:".Length..].Trim();
        if (!SteamWorkshopService.IsValidWorkshopId(candidate)) return false;
        workshopId = candidate;
        return true;
    }

    public static bool IsWorkshopMapReference(string? value) => TryExtractWorkshopId(value, out _);

    public static bool IsValidMapOrWorkshopReference(string? value) =>
        IsValidMapIdentifier(value) || IsWorkshopMapReference(value);

    public static bool IsPlayableVpkName(string fileNameWithoutExtension)
    {
        if (string.IsNullOrWhiteSpace(fileNameWithoutExtension)) return false;
        if (fileNameWithoutExtension.EndsWith("_vanity", StringComparison.OrdinalIgnoreCase)) return false;
        return !IgnoredPrefixes.Any(p => fileNameWithoutExtension.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<Cs2MapEntry> ScanMaps(
        Installation? installation,
        IReadOnlyDictionary<string, WorkshopItemMetadata>? workshopLibrary = null,
        IReadOnlySet<string>? activeDownloads = null)
    {
        var results = new List<Cs2MapEntry>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (installation is not null)
        {
            string mapsDir = GetOfficialAndCustomMapsDirectory(installation.BaseDirectory);
            if (Directory.Exists(mapsDir))
            {
                foreach (string file in Directory.EnumerateFiles(mapsDir, "*.vpk", SearchOption.TopDirectoryOnly))
                {
                    string mapId = Path.GetFileNameWithoutExtension(file);
                    if (!IsPlayableVpkName(mapId) || !seenIds.Add(mapId)) continue;

                    long size = SafeFileLength(file);
                    MapOrigin origin = IsOfficialMap(mapId) ? MapOrigin.Official : MapOrigin.Custom;
                    results.Add(new Cs2MapEntry(
                        mapId,
                        mapId,
                        Path.GetFileName(file),
                        Path.GetFullPath(file),
                        origin,
                        MapAvailability.Available,
                        size,
                        null,
                        origin == MapOrigin.Official ? "Valve" : null,
                        null));
                }
            }

            // Scan Workshop content directories (SteamCMD downloads + native cs2.exe runtime downloads)
            ScanWorkshopContentDirectory(GetWorkshopContentDirectory(installation.BaseDirectory), workshopLibrary, activeDownloads, seenIds, results);
            ScanWorkshopContentDirectory(GetCs2RuntimeWorkshopContentDirectory(installation.BaseDirectory), workshopLibrary, activeDownloads, seenIds, results);
        }

        // Also include known Workshop library items not yet downloaded to disk
        if (workshopLibrary is not null)
        {
            foreach (var (workshopId, meta) in workshopLibrary)
            {
                if (meta.IsCollection) continue;
                string id = $"workshop:{workshopId}";
                if (!seenIds.Add(id)) continue;
                bool downloading = activeDownloads?.Contains(workshopId) == true;

                results.Add(new Cs2MapEntry(
                    id,
                    meta.Title,
                    $"{workshopId}.vpk",
                    null,
                    MapOrigin.Workshop,
                    downloading ? MapAvailability.Downloading : MapAvailability.PendingDownload,
                    meta.FileSizeBytes,
                    workshopId,
                    meta.Author,
                    meta.ThumbnailUrl));
            }
        }

        return results
            .OrderBy(m => m.Origin)
            .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void ScanWorkshopContentDirectory(
        string workshopContentDir,
        IReadOnlyDictionary<string, WorkshopItemMetadata>? workshopLibrary,
        IReadOnlySet<string>? activeDownloads,
        HashSet<string> seenIds,
        List<Cs2MapEntry> results)
    {
        if (!Directory.Exists(workshopContentDir)) return;

        foreach (string itemDir in Directory.EnumerateDirectories(workshopContentDir))
        {
            string workshopId = Path.GetFileName(itemDir);
            if (!SteamWorkshopService.IsValidWorkshopId(workshopId)) continue;

            string? vpk = FindFirstWorkshopVpk(itemDir);
            if (vpk is null && seenIds.Contains($"workshop:{workshopId}")) continue;

            long size = vpk is not null ? SafeFileLength(vpk) : 0;
            bool downloading = activeDownloads?.Contains(workshopId) == true;
            var meta = workshopLibrary is not null && workshopLibrary.TryGetValue(workshopId, out var m) ? m : null;

            string id = $"workshop:{workshopId}";
            if (!seenIds.Add(id)) continue;

            results.Add(new Cs2MapEntry(
                id,
                meta?.Title ?? (vpk is not null ? Path.GetFileNameWithoutExtension(vpk) : $"Workshop {workshopId}"),
                vpk is not null ? Path.GetFileName(vpk) : $"{workshopId}.vpk",
                vpk is not null ? Path.GetFullPath(vpk) : Path.GetFullPath(itemDir),
                MapOrigin.Workshop,
                downloading ? MapAvailability.Downloading : (vpk is not null ? MapAvailability.Available : MapAvailability.PendingDownload),
                size > 0 ? size : (meta?.FileSizeBytes ?? 0),
                workshopId,
                meta?.Author,
                meta?.ThumbnailUrl));
        }
    }

    public static bool IsWorkshopItemInstalled(Installation? installation, string workshopId)
    {
        if (installation is null || !SteamWorkshopService.IsValidWorkshopId(workshopId)) return false;
        return FindFirstWorkshopVpk(Path.Combine(GetWorkshopContentDirectory(installation.BaseDirectory), workshopId)) is not null
            || FindFirstWorkshopVpk(Path.Combine(GetCs2RuntimeWorkshopContentDirectory(installation.BaseDirectory), workshopId)) is not null;
    }

    private static string? FindFirstWorkshopVpk(string itemDir)
    {
        if (!Directory.Exists(itemDir)) return null;
        return Directory.EnumerateFiles(itemDir, "*.vpk", SearchOption.AllDirectories).FirstOrDefault();
    }

    public static IReadOnlyList<Cs2MapEntry> FilterMaps(
        IReadOnlyList<Cs2MapEntry> all,
        string? searchQuery,
        MapOrigin? originFilter = null)
    {
        string term = searchQuery?.Trim() ?? "";
        return all.Where(m =>
            (!originFilter.HasValue || m.Origin == originFilter.Value) &&
            (term.Length == 0
                || m.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || m.Id.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (m.WorkshopId?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)
                || (m.Author?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)))
            .ToArray();
    }

    public static string? TryParseConfirmedMapFromStatus(IReadOnlyList<string> statusLines)
    {
        if (statusLines.Count == 0) return null;
        string joined = string.Join('\n', statusLines).Trim();
        if (joined.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(joined);
                if (doc.RootElement.TryGetProperty("server", out var srv) && srv.ValueKind == JsonValueKind.Object)
                {
                    if (srv.TryGetProperty("addon", out var addonEl) && addonEl.ValueKind == JsonValueKind.String)
                    {
                        string? addon = addonEl.GetString()?.Trim();
                        if (SteamWorkshopService.IsValidWorkshopId(addon))
                            return $"workshop:{addon}";
                    }
                    if (srv.TryGetProperty("map", out var mapEl) && mapEl.ValueKind == JsonValueKind.String)
                    {
                        string? m = mapEl.GetString()?.Trim();
                        if (IsValidMapIdentifier(m)) return m;
                    }
                }
                if (doc.RootElement.TryGetProperty("map", out var topMap) && topMap.ValueKind == JsonValueKind.String)
                {
                    string? m = topMap.GetString()?.Trim();
                    if (IsValidMapIdentifier(m)) return m;
                }
            }
            catch (JsonException) { }
        }

        foreach (string line in statusLines)
        {
            string trimmed = line.Trim();
            var bracketMatch = StatusSpawngroupBracketRegex().Match(trimmed);
            if (bracketMatch.Success && IsValidMapIdentifier(bracketMatch.Groups[1].Value))
                return bracketMatch.Groups[1].Value;

            var match = StatusMapRegex().Match(trimmed);
            if (match.Success &&
                !string.Equals(match.Groups[1].Value, "SV", StringComparison.OrdinalIgnoreCase) &&
                IsValidMapIdentifier(match.Groups[1].Value))
                return match.Groups[1].Value;
        }
        return null;
    }

    public static IReadOnlyList<string> FindRotationReferences(
        Cs2MapEntry map,
        IReadOnlyDictionary<string, InstanceMapRotation> rotations)
    {
        var refs = new List<string>();
        foreach (var (instanceId, rot) in rotations)
        {
            if (MatchesMapEntry(rot.InitialMap, map) || rot.Maps.Any(m => MatchesMapEntry(m, map)))
                refs.Add(instanceId);
        }
        return refs;
    }

    private static bool MatchesMapEntry(string? reference, Cs2MapEntry map)
    {
        if (string.IsNullOrWhiteSpace(reference)) return false;
        string trimmed = reference.Trim();
        if (string.Equals(trimmed, map.Id, StringComparison.OrdinalIgnoreCase)) return true;
        if (map.WorkshopId is not null &&
            (string.Equals(trimmed, map.WorkshopId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(trimmed, $"workshop:{map.WorkshopId}", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    public static void RemoveCustomOrWorkshopMap(
        Installation installation,
        Cs2MapEntry map,
        IReadOnlySet<string> activeInstanceMaps)
    {
        if (map.Origin == MapOrigin.Official)
            throw new InvalidOperationException("Mapas oficiais da base CS2 não podem ser removidos.");

        string? vpkBaseName = !string.IsNullOrWhiteSpace(map.FileName)
            ? Path.GetFileNameWithoutExtension(map.FileName)
            : null;
        if (activeInstanceMaps.Contains(map.Id) ||
            (map.WorkshopId is not null &&
                (activeInstanceMaps.Contains(map.WorkshopId) || activeInstanceMaps.Contains($"workshop:{map.WorkshopId}"))) ||
            (!string.IsNullOrWhiteSpace(vpkBaseName) && activeInstanceMaps.Contains(vpkBaseName)))
        {
            throw new InvalidOperationException($"O mapa '{map.Name}' está em utilização por uma instância ativa. Pare a instância antes de remover.");
        }

        if (map.Origin == MapOrigin.Custom)
        {
            if (string.IsNullOrWhiteSpace(map.FullPath))
                throw new IOException("Caminho do ficheiro do mapa não encontrado.");

            string mapsRoot = Path.GetFullPath(GetOfficialAndCustomMapsDirectory(installation.BaseDirectory)) + Path.DirectorySeparatorChar;
            string target = Path.GetFullPath(map.FullPath);
            if (!target.StartsWith(mapsRoot, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Operação bloqueada: caminho fora do diretório de mapas da base V2.");

            if (File.Exists(target))
            {
                if (File.GetAttributes(target).HasFlag(FileAttributes.ReparsePoint))
                    throw new UnauthorizedAccessException("Operação bloqueada: reparse point não permitido.");
                File.Delete(target);
            }
            return;
        }

        if (map.Origin == MapOrigin.Workshop && !string.IsNullOrWhiteSpace(map.WorkshopId))
        {
            DeleteWorkshopDirectoryIfUnderRoot(GetWorkshopContentDirectory(installation.BaseDirectory), map.WorkshopId);
            DeleteWorkshopDirectoryIfUnderRoot(GetCs2RuntimeWorkshopContentDirectory(installation.BaseDirectory), map.WorkshopId);
        }
    }

    private static void DeleteWorkshopDirectoryIfUnderRoot(string workshopBaseDir, string workshopId)
    {
        if (!SteamWorkshopService.IsValidWorkshopId(workshopId))
            throw new UnauthorizedAccessException("ID Workshop inválido.");

        string workshopRoot = Path.GetFullPath(workshopBaseDir) + Path.DirectorySeparatorChar;
        string itemDir = Path.GetFullPath(Path.Combine(workshopRoot, workshopId));
        if (!itemDir.StartsWith(workshopRoot, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Operação bloqueada: caminho fora do diretório Workshop da base V2.");

        if (Directory.Exists(itemDir))
        {
            var attrs = File.GetAttributes(itemDir);
            if (attrs.HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException("Operação bloqueada: reparse point não permitido.");
            Directory.Delete(itemDir, true);
        }
    }

    public static string GetOfficialAndCustomMapsDirectory(string baseDirectory) =>
        Path.Combine(baseDirectory, "game", "csgo", "maps");

    public static string GetWorkshopContentDirectory(string baseDirectory) =>
        Path.Combine(baseDirectory, "steamapps", "workshop", "content", "730");

    public static string GetCs2RuntimeWorkshopContentDirectory(string baseDirectory) =>
        Path.Combine(baseDirectory, "game", "bin", "win64", "steamapps", "workshop", "content", "730");

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (IOException) { return 0; }
    }
}
