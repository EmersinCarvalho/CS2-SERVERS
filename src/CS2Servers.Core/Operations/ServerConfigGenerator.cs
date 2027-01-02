using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Maps;

namespace CS2Servers.Core.Operations;

public sealed record InstanceLaunchProfile(
    CatalogInstance Instance,
    string Password,
    string CustomOptions);

/// <summary>
/// Ephemeral runtime launch overlay (e.g. Retake vs Casual/MIX profile).
/// Applied exclusively in memory when generating servermaster-&lt;id&gt;.cfg and CLI args,
/// preserving the user's original instances.json untouched.
/// </summary>
public sealed record InstanceRuntimeLaunchOverlay(
    string ProfileLabel,
    string? GameMode = null,
    string? GameAlias = null,
    string? Map = null,
    string? Hostname = null,
    int? MaxPlayers = null,
    string? Password = null,
    string? ExtraCustomOptions = null,
    bool ReplaceCustomOptions = false,
    IReadOnlySet<string>? ExcludePluginNames = null);

public static partial class ServerConfigGenerator
{
    public static InstanceLaunchProfile ApplyOverlay(InstanceLaunchProfile baseProfile, InstanceRuntimeLaunchOverlay? overlay)
    {
        if (overlay is null)
            return baseProfile;

        var inst = baseProfile.Instance with
        {
            GameMode = !string.IsNullOrWhiteSpace(overlay.GameMode) ? overlay.GameMode.Trim() : baseProfile.Instance.GameMode,
            Map = !string.IsNullOrWhiteSpace(overlay.Map) ? overlay.Map.Trim() : baseProfile.Instance.Map,
            Hostname = !string.IsNullOrWhiteSpace(overlay.Hostname) ? overlay.Hostname.Trim() : baseProfile.Instance.Hostname,
            MaxPlayers = overlay.MaxPlayers is >= 2 and <= 64 ? overlay.MaxPlayers.Value : baseProfile.Instance.MaxPlayers
        };

        string password = overlay.Password is not null ? overlay.Password : baseProfile.Password;
        string customOptions = overlay.ReplaceCustomOptions
            ? (overlay.ExtraCustomOptions ?? string.Empty)
            : (string.IsNullOrWhiteSpace(overlay.ExtraCustomOptions)
                ? baseProfile.CustomOptions
                : (string.IsNullOrWhiteSpace(baseProfile.CustomOptions)
                    ? overlay.ExtraCustomOptions!
                    : baseProfile.CustomOptions + "\n" + overlay.ExtraCustomOptions));

        return new InstanceLaunchProfile(inst, password, customOptions);
    }
    [GeneratedRegex(@"^\s*(?:maxplayers|mp_maxplayers|rcon_password|mm_extra_addons|mm_addon_mount_download|css_basepath)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ReservedOptionRegex();

    public static string GetInstanceDirectory(string installationRoot, string instanceId) =>
        Path.Combine(installationRoot, "instances", instanceId);

    public static string GetInstanceLogsDirectory(string installationRoot, string instanceId) =>
        Path.Combine(GetInstanceDirectory(installationRoot, instanceId), "logs");

    public static string GetConfigFileName(string instanceId) => $"servermaster-{instanceId}.cfg";

    public static string GetConfigFilePath(string baseDirectory, string instanceId) =>
        Path.Combine(baseDirectory, "game", "csgo", "cfg", GetConfigFileName(instanceId));

    public static string GetProtectedRconPath(string installationRoot, string instanceId) =>
        Path.Combine(GetInstanceDirectory(installationRoot, instanceId), ".rcon.protected");

    public static InstanceLaunchProfile ExtractLaunchProfile(JsonObject entry, int index = 0)
    {
        var instance = ProfileStore.ToInstance(entry, index);
        var config = entry["config"] as JsonObject;
        string password = config?["password"]?.GetValue<string>() ?? "";
        string customOptions = config?["customOptions"]?.GetValue<string>() ?? "";
        return new InstanceLaunchProfile(instance, password, customOptions);
    }

    public static async Task<string> GetOrCreateRconPasswordAsync(string installationRoot, string instanceId, CancellationToken token = default)
    {
        string path = GetProtectedRconPath(installationRoot, instanceId);
        if (File.Exists(path))
        {
            byte[] stored = await File.ReadAllBytesAsync(path, token);
            byte[] decoded = ProfileProtection.Decode(stored);
            string existing = Encoding.UTF8.GetString(decoded).Trim();
            if (existing.Length == 64 && existing.All(Uri.IsHexDigit))
                return existing;
        }

        string password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] payload = OperatingSystem.IsWindows()
            ? ProfileProtection.Encode(Encoding.UTF8.GetBytes(password))
            : Encoding.UTF8.GetBytes(password);
        string tmp = path + ".tmp";
        await File.WriteAllBytesAsync(tmp, payload, token);
        File.Move(tmp, path, true);
        return password;
    }

    public static string BuildServerCfgContent(InstanceLaunchProfile profile, string? rconPassword = null, InstanceMapRotation? rotation = null)
    {
        var lines = new List<string>
        {
            $"hostname \"{QuoteCfg(profile.Instance.Hostname)}\"",
            $"sv_password \"{QuoteCfg(profile.Password)}\""
        };
        if (!string.IsNullOrEmpty(rconPassword))
            lines.Add($"rcon_password \"{QuoteCfg(rconPassword)}\"");

        lines.Add("sv_cheats 0");
        lines.Add("sv_lan 0");
        lines.Add("sv_hibernate_when_empty 0");
        lines.Add("mp_overtime_enable 1");
        if (rotation is not null)
        {
            lines.Add("");
            lines.AddRange(MapRotationStore.BuildRotationCfgLines(rotation));
        }
        lines.Add("");
        lines.Add("// Opcoes adicionais");

        string normalizedOptions = profile.CustomOptions.Replace("\r\n", "\n").Replace("\0", "");
        foreach (string line in normalizedOptions.Split('\n'))
        {
            if (!ReservedOptionRegex().IsMatch(line))
                lines.Add(line);
        }

        return string.Join('\n', lines) + "\n";
    }

    public static async Task<string> WriteServerCfgAsync(
        string baseDirectory,
        string installationRoot,
        InstanceLaunchProfile profile,
        string? rconPassword,
        CancellationToken token = default,
        InstanceMapRotation? rotation = null)
    {
        Directory.CreateDirectory(GetInstanceLogsDirectory(installationRoot, profile.Instance.Id));
        string cfgPath = GetConfigFilePath(baseDirectory, profile.Instance.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(cfgPath)!);

        string content = BuildServerCfgContent(profile, rconPassword, rotation);
        string tmp = cfgPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, content, new UTF8Encoding(false), token);
            File.Move(tmp, cfgPath, true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }

        string legacyCfg = Path.Combine(GetInstanceDirectory(installationRoot, profile.Instance.Id), "server.cfg");
        if (File.Exists(legacyCfg)) File.Delete(legacyCfg);
        return cfgPath;
    }

    public static IReadOnlyList<string> BuildLaunchArguments(
        CatalogInstance instance,
        string? rconPassword = null,
        InstanceMapRotation? rotation = null,
        string? cssBasePathRelative = null,
        string? gameAliasOverride = null,
        bool preferInstanceMapOverRotation = false)
    {
        string effectiveAlias = !string.IsNullOrWhiteSpace(gameAliasOverride)
            ? gameAliasOverride.Trim().ToLowerInvariant()
            : string.Empty;

        var (gameType, gameMode, skirmishId) = instance.GameMode switch
        {
            "casual" => ("0", "0", "0"),
            "competitive" => ("0", "1", "0"),
            "wingman" => ("0", "2", "0"),
            "deathmatch" => ("1", "2", "0"),
            "retakes" => ("0", "0", "12"),
            _ => ("0", "0", "0")
        };

        // Never pass +rcon_password on the cs2.exe CLI so it is not exposed in process listings or CounterStrikeSharp startup logs;
        // CS2 loads rcon_password securely from +servercfgfile (servermaster-<id>.cfg).
        var args = new List<string>
        {
            "-dedicated",
            "-console",
            "-usercon",
            "-port",
            instance.Port.ToString()
        };

        if (!string.IsNullOrEmpty(effectiveAlias))
        {
            args.Add("+game_alias");
            args.Add(effectiveAlias);
        }
        else
        {
            args.Add("+game_type");
            args.Add(gameType);
            args.Add("+game_mode");
            args.Add(gameMode);
            args.Add("+sv_skirmish_id");
            args.Add(skirmishId);
        }

        args.Add("+sv_hibernate_when_empty");
        args.Add("0");
        args.Add("-maxplayers");
        args.Add(instance.MaxPlayers.ToString());
        args.Add("+servercfgfile");
        args.Add(GetConfigFileName(instance.Id));

        string effectiveInitialMap = !preferInstanceMapOverRotation && rotation is not null && MapCatalogService.IsValidMapOrWorkshopReference(rotation.InitialMap)
            ? rotation.InitialMap.Trim()
            : instance.Map;

        if (MapCatalogService.TryExtractWorkshopId(effectiveInitialMap, out string wsId))
        {
            args.Add("+host_workshop_map");
            args.Add(wsId);
        }
        else
        {
            args.Add("+map");
            args.Add(effectiveInitialMap);
        }

        if (!string.IsNullOrWhiteSpace(rotation?.WorkshopCollectionId))
        {
            args.Add("+host_workshop_collection");
            args.Add(rotation.WorkshopCollectionId);
        }

        if (!string.IsNullOrWhiteSpace(cssBasePathRelative))
        {
            args.Add("+css_basepath");
            args.Add(cssBasePathRelative.Trim());
        }

        return args;
    }

    public static string MaskSensitiveArguments(IReadOnlyList<string> arguments)
    {
        var masked = new List<string>(arguments.Count);
        for (int i = 0; i < arguments.Count; i++)
        {
            if (i > 0 && arguments[i - 1] is "+rcon_password" or "+sv_password")
                masked.Add("[oculto]");
            else
                masked.Add(arguments[i]);
        }
        return string.Join(' ', masked);
    }

    private static string QuoteCfg(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ')
            .Replace("\\", "\\\\").Replace("\"", "\\\"");
}
