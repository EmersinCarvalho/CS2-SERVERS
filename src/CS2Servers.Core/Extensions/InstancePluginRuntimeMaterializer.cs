using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Extensions;

/// <summary>
/// Materializes an isolated CounterStrikeSharp root directory per server instance under
/// &lt;cs2-base&gt;/game/csgo/addons/cs2servers-instances/&lt;instanceId&gt;/counterstrikesharp/
/// so that cs2.exe started with +css_basepath loads ONLY the Global, LegacyShared, and
/// instance-assigned PerInstance plugins while sharing api/bin/dotnet/lang via NTFS junctions.
/// </summary>
public static class InstancePluginRuntimeMaterializer
{
    public const string RuntimeInstancesFolderName = "cs2servers-instances";

    public static string SanitizeInstanceId(string instanceId)
    {
        if (string.IsNullOrWhiteSpace(instanceId))
            throw new ArgumentException("Identificador de instância inválido.", nameof(instanceId));

        string sanitized = string.Concat(instanceId.Trim().Select(c =>
            char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

        if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or "..")
            throw new ArgumentException($"Identificador de instância inválido: '{instanceId}'.", nameof(instanceId));

        return sanitized;
    }

    public static string GetSharedCssRoot(string baseDirectory) =>
        Path.Combine(baseDirectory, "game", "csgo", "addons", "counterstrikesharp");

    public static string GetInstanceStoreRoot(string installationRoot, string instanceId) =>
        Path.Combine(installationRoot, "instances", SanitizeInstanceId(instanceId), "plugins-store");

    public static string GetInstancePluginsDirectory(string installationRoot, string instanceId) =>
        Path.Combine(GetInstanceStoreRoot(installationRoot, instanceId), "plugins");

    public static string GetInstanceConfigsDirectory(string installationRoot, string instanceId) =>
        Path.Combine(GetInstanceStoreRoot(installationRoot, instanceId), "configs", "plugins");

    public static string GetInstanceGameDataDirectory(string installationRoot, string instanceId) =>
        Path.Combine(GetInstanceStoreRoot(installationRoot, instanceId), "gamedata");

    public static string GetInstanceSharedDirectory(string installationRoot, string instanceId) =>
        Path.Combine(GetInstanceStoreRoot(installationRoot, instanceId), "shared");

    public static string GetInstanceRuntimeRoot(string baseDirectory, string instanceId) =>
        Path.Combine(baseDirectory, "game", "csgo", "addons", RuntimeInstancesFolderName, SanitizeInstanceId(instanceId), "counterstrikesharp");

    public static string GetRelativeCssBasePath(string instanceId) =>
        $"/addons/{RuntimeInstancesFolderName}/{SanitizeInstanceId(instanceId)}/counterstrikesharp";

    /// <summary>
    /// Prepares the isolated runtime root for the given instance and returns the relative
    /// +css_basepath value, or null when CounterStrikeSharp is not installed in the shared base.
    /// </summary>
    public static string? MaterializeForInstance(Installation installation, string instanceId)
    {
        string sharedCss = GetSharedCssRoot(installation.BaseDirectory);
        string cssDll = Path.Combine(sharedCss, "bin", "win64", "counterstrikesharp.dll");
        if (!Directory.Exists(sharedCss) || !File.Exists(cssDll))
            return null;

        string safeId = SanitizeInstanceId(instanceId);
        string runtimeRoot = GetInstanceRuntimeRoot(installation.BaseDirectory, safeId);
        string instanceStore = GetInstanceStoreRoot(installation.Root, safeId);

        Directory.CreateDirectory(runtimeRoot);

        // 1. Share heavy read-only framework folders via NTFS Directory Junctions (0 bytes duplicated)
        foreach (string sharedSub in new[] { "api", "bin", "dotnet", "lang" })
        {
            string src = Path.Combine(sharedCss, sharedSub);
            if (!Directory.Exists(src)) continue;
            string dst = Path.Combine(runtimeRoot, sharedSub);
            DirectoryJunctionHelper.CreateJunction(dst, src);
        }

        // 2. Real per-instance logs folder (never shared)
        Directory.CreateDirectory(Path.Combine(runtimeRoot, "logs"));

        // 3. Real per-instance configs folder: copy shared top-level files (core.json, admins*.json, etc.),
        //    and junction configs/plugins/<Name> to each effective plugin's canonical config directory
        //    so runtime edits via IPluginConfig<T> persist directly in the canonical store.
        string runtimeConfigs = Path.Combine(runtimeRoot, "configs");
        string sharedConfigs = Path.Combine(sharedCss, "configs");
        string runtimePluginConfigs = Path.Combine(runtimeConfigs, "plugins");
        string sharedPluginConfigs = Path.Combine(sharedConfigs, "plugins");
        string instancePluginConfigs = Path.Combine(instanceStore, "configs", "plugins");

        EnsureCleanRealDirectory(runtimeConfigs, preserveTopLevelFiles: false);
        if (Directory.Exists(sharedConfigs))
        {
            foreach (string file in Directory.EnumerateFiles(sharedConfigs, "*", SearchOption.TopDirectoryOnly))
            {
                if (DirectoryJunctionHelper.IsReparsePoint(file)) continue;
                string destFile = Path.Combine(runtimeConfigs, Path.GetFileName(file));
                File.Copy(file, destFile, overwrite: true);
            }
        }

        Directory.CreateDirectory(runtimePluginConfigs);
        var linkedConfigNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (Directory.Exists(sharedPluginConfigs))
        {
            foreach (string dir in Directory.EnumerateDirectories(sharedPluginConfigs))
            {
                string name = Path.GetFileName(dir);
                if (string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase)) continue;
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimePluginConfigs, name), dir);
                linkedConfigNames.Add(name);
            }
        }

        // Instance-specific plugin configs override shared configs with the same plugin name
        if (Directory.Exists(instancePluginConfigs))
        {
            foreach (string dir in Directory.EnumerateDirectories(instancePluginConfigs))
            {
                string name = Path.GetFileName(dir);
                if (string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase)) continue;
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimePluginConfigs, name), dir);
                linkedConfigNames.Add(name);
            }
        }

        // 4. Real per-instance gamedata folder: shared base files + instance store overlay
        string runtimeGameData = Path.Combine(runtimeRoot, "gamedata");
        EnsureCleanRealDirectory(runtimeGameData, preserveTopLevelFiles: false);
        string sharedGameData = Path.Combine(sharedCss, "gamedata");
        if (Directory.Exists(sharedGameData))
            CopyDirectorySkippingReparsePoints(sharedGameData, runtimeGameData);
        string instanceGameData = Path.Combine(instanceStore, "gamedata");
        if (Directory.Exists(instanceGameData))
            CopyDirectorySkippingReparsePoints(instanceGameData, runtimeGameData);

        // 5. Real per-instance shared libs folder: junctions to shared + instance overlay
        string runtimeShared = Path.Combine(runtimeRoot, "shared");
        EnsureCleanRealDirectory(runtimeShared, preserveTopLevelFiles: false);
        string sharedLibs = Path.Combine(sharedCss, "shared");
        if (Directory.Exists(sharedLibs))
        {
            foreach (string dir in Directory.EnumerateDirectories(sharedLibs))
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimeShared, Path.GetFileName(dir)), dir);
        }
        string instanceSharedLibs = Path.Combine(instanceStore, "shared");
        if (Directory.Exists(instanceSharedLibs))
        {
            foreach (string dir in Directory.EnumerateDirectories(instanceSharedLibs))
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimeShared, Path.GetFileName(dir)), dir);
        }

        // 6. Real per-instance plugins folder:
        //    Contains ONLY junctions to enabled Global / LegacyShared plugins AND enabled PerInstance plugins for THIS instance.
        string runtimePlugins = Path.Combine(runtimeRoot, "plugins");
        EnsureCleanRealDirectory(runtimePlugins, preserveTopLevelFiles: false);

        string sharedPlugins = Path.Combine(sharedCss, "plugins");
        if (Directory.Exists(sharedPlugins))
        {
            foreach (string dir in Directory.EnumerateDirectories(sharedPlugins))
            {
                string name = Path.GetFileName(dir);
                if (string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase)) continue;
                if (!HasAnyPluginDll(dir, name)) continue;
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimePlugins, name), dir);
            }
        }

        string instancePlugins = Path.Combine(instanceStore, "plugins");
        if (Directory.Exists(instancePlugins))
        {
            foreach (string dir in Directory.EnumerateDirectories(instancePlugins))
            {
                string name = Path.GetFileName(dir);
                if (string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase)) continue;
                if (!HasAnyPluginDll(dir, name)) continue;
                // Instance-assigned copy takes precedence if a directory with the same name somehow exists.
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimePlugins, name), dir);
            }
        }

        // Ensure plugin config junctions exist even for plugins whose config dir was created on demand
        foreach (string pluginDir in Directory.EnumerateDirectories(runtimePlugins))
        {
            string name = Path.GetFileName(pluginDir);
            if (linkedConfigNames.Contains(name)) continue;
            string candidateInstCfg = Path.Combine(instancePluginConfigs, name);
            string candidateSharedCfg = Path.Combine(sharedPluginConfigs, name);
            if (Directory.Exists(candidateInstCfg))
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimePluginConfigs, name), candidateInstCfg);
            else if (Directory.Exists(candidateSharedCfg))
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimePluginConfigs, name), candidateSharedCfg);
        }

        return GetRelativeCssBasePath(safeId);
    }

    public static void CleanupInstanceRuntime(string baseDirectory, string instanceId)
    {
        string safeId = SanitizeInstanceId(instanceId);
        string instanceContainer = Path.Combine(baseDirectory, "game", "csgo", "addons", RuntimeInstancesFolderName, safeId);
        DirectoryJunctionHelper.SafeDeleteDirectoryPreservingJunctionTargets(instanceContainer);
    }

    public static IReadOnlyList<string> ListMaterializedPluginNames(string baseDirectory, string instanceId)
    {
        string pluginsDir = Path.Combine(GetInstanceRuntimeRoot(baseDirectory, instanceId), "plugins");
        if (!Directory.Exists(pluginsDir))
            return [];

        return Directory.EnumerateDirectories(pluginsDir)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Cast<string>()
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool HasAnyPluginDll(string dir, string name) =>
        File.Exists(Path.Combine(dir, name + ".dll"))
        || Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).Any();

    private static void EnsureCleanRealDirectory(string path, bool preserveTopLevelFiles)
    {
        if (Directory.Exists(path))
        {
            if (DirectoryJunctionHelper.IsReparsePoint(path))
            {
                Directory.Delete(path, recursive: false);
                Directory.CreateDirectory(path);
                return;
            }

            foreach (string subDir in Directory.EnumerateDirectories(path))
                DirectoryJunctionHelper.SafeDeleteDirectoryPreservingJunctionTargets(subDir);

            if (!preserveTopLevelFiles)
            {
                foreach (string file in Directory.EnumerateFiles(path))
                    File.Delete(file);
            }
        }
        else
        {
            Directory.CreateDirectory(path);
        }
    }

    private static void CopyDirectorySkippingReparsePoints(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            if (DirectoryJunctionHelper.IsReparsePoint(subDir)) continue;
            string dstSub = Path.Combine(destinationDir, Path.GetFileName(subDir));
            CopyDirectorySkippingReparsePoints(subDir, dstSub);
        }
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            if (DirectoryJunctionHelper.IsReparsePoint(file)) continue;
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        }
    }
}
