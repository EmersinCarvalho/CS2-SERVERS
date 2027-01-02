using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Extensions;

public enum PluginLayoutIssueKind
{
    InvalidInstallation,
    MissingCs2Base,
    MissingFrameworks,
    RedirectionGuardBlocked,
    BrokenJunction,
    StaleRuntimeJunctions,
    UnreadablePluginFolder,
    InconsistentScopeMetadata
}

public sealed record PluginLayoutIssue(
    PluginLayoutIssueKind Kind,
    string Path,
    string Message,
    bool CanAutoRepair);

public sealed record PluginLayoutDiagnosticReport(
    bool IsHealthy,
    bool CanAutoRepair,
    IReadOnlyList<PluginLayoutIssue> Issues,
    string Summary);

public sealed record PluginLayoutRepairResult(
    int RemovedBrokenJunctions,
    int RematerializedInstances,
    IReadOnlyList<string> Warnings,
    string Summary);

public sealed record PluginMaterializationFilter(
    IReadOnlySet<string>? ExcludePluginNames = null);

public sealed record PluginIsolationCheckResult(
    bool CanIsolateSafely,
    bool ExistsInInstanceStore,
    bool ExistsInSharedStore,
    bool CounterStrikeSharpInstalled,
    bool RedirectionGuardActive,
    string Reason);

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
    public static string? MaterializeForInstance(Installation installation, string instanceId) =>
        MaterializeForInstance(installation, instanceId, filter: null);

    /// <summary>
    /// Prepares the isolated runtime root for the given instance with an optional plugin exclusion filter.
    /// Excluded plugins are omitted from runtime NTFS junctions only — physical files and other instances are never altered.
    /// </summary>
    public static string? MaterializeForInstance(
        Installation installation,
        string instanceId,
        PluginMaterializationFilter? filter)
    {
        var excluded = filter?.ExcludePluginNames;
        bool IsExcluded(string name) => excluded is not null && excluded.Count > 0 && excluded.Contains(name);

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

        // 3. Real per-instance configs folder: rescue any plugin configs created directly inside the runtime
        //    directory before cleaning it, copy shared top-level files (core.json, admins*.json, etc.),
        //    and junction configs/plugins/<Name> to each effective plugin's canonical config directory
        //    so runtime edits via IPluginConfig<T> persist directly in the canonical store.
        string runtimeConfigs = Path.Combine(runtimeRoot, "configs");
        string sharedConfigs = Path.Combine(sharedCss, "configs");
        string runtimePluginConfigs = Path.Combine(runtimeConfigs, "plugins");
        string sharedPluginConfigs = Path.Combine(sharedConfigs, "plugins");
        string instancePluginConfigs = Path.Combine(instanceStore, "configs", "plugins");
        string instancePlugins = Path.Combine(instanceStore, "plugins");

        RescueRuntimePluginConfigs(runtimePluginConfigs, instancePlugins, instancePluginConfigs, sharedPluginConfigs);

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
                if (DirectoryJunctionHelper.IsBrokenJunction(dir)) continue;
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
                if (DirectoryJunctionHelper.IsBrokenJunction(dir)) continue;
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
            {
                if (DirectoryJunctionHelper.IsBrokenJunction(dir)) continue;
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimeShared, Path.GetFileName(dir)), dir);
            }
        }
        string instanceSharedLibs = Path.Combine(instanceStore, "shared");
        if (Directory.Exists(instanceSharedLibs))
        {
            foreach (string dir in Directory.EnumerateDirectories(instanceSharedLibs))
            {
                if (DirectoryJunctionHelper.IsBrokenJunction(dir)) continue;
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimeShared, Path.GetFileName(dir)), dir);
            }
        }

        // 6. Real per-instance plugins folder:
        //    Contains ONLY junctions to enabled Global / LegacyShared plugins AND enabled PerInstance plugins for THIS instance.
        string runtimePlugins = Path.Combine(runtimeRoot, "plugins");
        EnsureCleanRealDirectory(runtimePlugins, preserveTopLevelFiles: false);

        var instancePluginNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string sharedPlugins = Path.Combine(sharedCss, "plugins");
        if (Directory.Exists(sharedPlugins))
        {
            foreach (string dir in Directory.EnumerateDirectories(sharedPlugins))
            {
                string name = Path.GetFileName(dir);
                if (string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsExcluded(name)) continue;
                if (DirectoryJunctionHelper.IsBrokenJunction(dir)) continue;
                if (!SafeHasAnyPluginDll(dir, name)) continue;
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimePlugins, name), dir);
            }
        }

        if (Directory.Exists(instancePlugins))
        {
            foreach (string dir in Directory.EnumerateDirectories(instancePlugins))
            {
                string name = Path.GetFileName(dir);
                if (string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase)) continue;
                if (IsExcluded(name)) continue;
                if (DirectoryJunctionHelper.IsBrokenJunction(dir)) continue;
                if (!SafeHasAnyPluginDll(dir, name)) continue;
                // Instance-assigned copy takes precedence if a directory with the same name somehow exists.
                DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimePlugins, name), dir);
                instancePluginNames.Add(name);
            }
        }

        // Ensure canonical config directories + junctions exist for ALL materialized plugins so configs
        // generated on first run via IPluginConfig<T> persist in the canonical store and are discoverable.
        foreach (string pluginDir in Directory.EnumerateDirectories(runtimePlugins))
        {
            string name = Path.GetFileName(pluginDir);
            if (linkedConfigNames.Contains(name)) continue;

            string canonicalCfg = instancePluginNames.Contains(name)
                ? Path.Combine(instancePluginConfigs, name)
                : Path.Combine(sharedPluginConfigs, name);
            Directory.CreateDirectory(canonicalCfg);
            DirectoryJunctionHelper.CreateJunction(Path.Combine(runtimePluginConfigs, name), canonicalCfg);
            linkedConfigNames.Add(name);
        }

        return GetRelativeCssBasePath(safeId);
    }

    public static PluginLayoutDiagnosticReport InspectHealth(
        Installation? installation,
        IReadOnlyList<string>? knownInstanceIds = null)
    {
        var issues = new List<PluginLayoutIssue>();
        if (installation is null)
        {
            issues.Add(new PluginLayoutIssue(
                PluginLayoutIssueKind.InvalidInstallation,
                string.Empty,
                "A instalação V2 não está configurada ou o caminho selecionado é inválido.",
                CanAutoRepair: false));
            return new PluginLayoutDiagnosticReport(false, false, issues, issues[0].Message);
        }

        if (!Directory.Exists(installation.BaseDirectory))
        {
            bool looksLikeDirectBase = File.Exists(Path.Combine(installation.Root, "steamapps", "appmanifest_730.acf"))
                || Directory.Exists(Path.Combine(installation.Root, "game", "csgo"))
                || string.Equals(Path.GetFileName(installation.Root), "cs2-base", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(installation.Root), "csgo", StringComparison.OrdinalIgnoreCase);

            issues.Add(new PluginLayoutIssue(
                looksLikeDirectBase ? PluginLayoutIssueKind.InvalidInstallation : PluginLayoutIssueKind.MissingCs2Base,
                installation.BaseDirectory,
                looksLikeDirectBase
                    ? $"O caminho configurado ('{installation.Root}') parece apontar diretamente para a pasta da base CS2/csgo. Selecione a pasta raiz V2 que contém 'cs2-base'."
                    : $"Pasta da base CS2 não encontrada: '{installation.BaseDirectory}'.",
                CanAutoRepair: false));
            return new PluginLayoutDiagnosticReport(false, false, issues, issues[0].Message);
        }

        string sharedCss = GetSharedCssRoot(installation.BaseDirectory);
        string cssDll = Path.Combine(sharedCss, "bin", "win64", "counterstrikesharp.dll");
        string runtimeContainer = Path.Combine(installation.BaseDirectory, "game", "csgo", "addons", RuntimeInstancesFolderName);
        if (DirectoryJunctionHelper.IsRedirectionGuardActive() && (Directory.Exists(runtimeContainer) || File.Exists(cssDll)))
        {
            issues.Add(new PluginLayoutIssue(
                PluginLayoutIssueKind.RedirectionGuardBlocked,
                runtimeContainer,
                "O processo atual foi iniciado com Windows RedirectionGuard ativo (normalmente herdado de um instalador anterior), o que bloqueia junções NTFS de plugins e impede o CounterStrikeSharp de inicializar o runtime .NET no CS2. Feche completamente o CS2 Servers V2 (incluindo o Worker) e abra-o diretamente pelo Menu Iniciar ou atalho.",
                CanAutoRepair: false));
        }
        if (!Directory.Exists(sharedCss) || !File.Exists(cssDll))
        {
            issues.Add(new PluginLayoutIssue(
                PluginLayoutIssueKind.MissingFrameworks,
                sharedCss,
                "CounterStrikeSharp não foi encontrado na base CS2 partilhada.",
                CanAutoRepair: false));
        }

        // Check shared plugin folders for broken junctions / unreadable dirs
        InspectPluginDirectoryHealth(Path.Combine(sharedCss, "plugins"), issues);
        InspectPluginDirectoryHealth(Path.Combine(sharedCss, "plugins", "disabled"), issues);

        // Check per-instance plugin stores
        string instancesRoot = Path.Combine(installation.Root, "instances");
        if (Directory.Exists(instancesRoot))
        {
            try
            {
                foreach (string instDir in Directory.EnumerateDirectories(instancesRoot))
                {
                    InspectPluginDirectoryHealth(Path.Combine(instDir, "plugins-store", "plugins"), issues);
                    InspectPluginDirectoryHealth(Path.Combine(instDir, "plugins-store", "plugins", "disabled"), issues);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add(new PluginLayoutIssue(
                    PluginLayoutIssueKind.UnreadablePluginFolder,
                    instancesRoot,
                    $"Não foi possível enumerar as pastas de plugins por instância: {ex.Message}",
                    CanAutoRepair: false));
            }
        }

        // Check materialized runtime junctions
        var checkedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(runtimeContainer))
        {
            try
            {
                foreach (string instRuntimeContainer in Directory.EnumerateDirectories(runtimeContainer))
                {
                    string safeId = Path.GetFileName(instRuntimeContainer);
                    checkedIds.Add(safeId);
                    string runtimeRoot = Path.Combine(instRuntimeContainer, "counterstrikesharp");
                    InspectSingleRuntimeHealth(installation, safeId, runtimeRoot, sharedCss, issues);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add(new PluginLayoutIssue(
                    PluginLayoutIssueKind.UnreadablePluginFolder,
                    runtimeContainer,
                    $"Não foi possível inspecionar os diretórios de runtime das instâncias: {ex.Message}",
                    CanAutoRepair: false));
            }
        }

        if (knownInstanceIds is not null)
        {
            foreach (string rawId in knownInstanceIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                string safeId;
                try { safeId = SanitizeInstanceId(rawId); }
                catch { continue; }
                if (!checkedIds.Add(safeId)) continue;
                string runtimeRoot = GetInstanceRuntimeRoot(installation.BaseDirectory, safeId);
                if (Directory.Exists(runtimeRoot))
                    InspectSingleRuntimeHealth(installation, safeId, runtimeRoot, sharedCss, issues);
            }
        }

        bool healthy = issues.Count == 0;
        bool canAutoRepair = issues.Any(i => i.CanAutoRepair);
        string summary = healthy
            ? "Estrutura de plugins e junções NTFS saudável."
            : $"{issues.Count} problema(s) detetado(s) na estrutura de plugins/junções.";
        return new PluginLayoutDiagnosticReport(healthy, canAutoRepair, issues, summary);
    }

    public static PluginLayoutRepairResult RepairRuntimeJunctions(
        Installation installation,
        IReadOnlyList<string> knownInstanceIds,
        IReadOnlySet<string>? activeInstanceIds = null)
    {
        int removed = 0;
        int rematerialized = 0;
        var warnings = new List<string>();
        var activeSet = activeInstanceIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string sharedCss = GetSharedCssRoot(installation.BaseDirectory);
        removed += RemoveBrokenJunctionsInFolder(Path.Combine(sharedCss, "plugins"));
        removed += RemoveBrokenJunctionsInFolder(Path.Combine(sharedCss, "plugins", "disabled"));

        string instancesRoot = Path.Combine(installation.Root, "instances");
        if (Directory.Exists(instancesRoot))
        {
            foreach (string instDir in SafeEnumerateDirectories(instancesRoot))
            {
                removed += RemoveBrokenJunctionsInFolder(Path.Combine(instDir, "plugins-store", "plugins"));
                removed += RemoveBrokenJunctionsInFolder(Path.Combine(instDir, "plugins-store", "plugins", "disabled"));
            }
        }

        string runtimeContainer = Path.Combine(installation.BaseDirectory, "game", "csgo", "addons", RuntimeInstancesFolderName);
        if (Directory.Exists(runtimeContainer))
        {
            foreach (string instContainer in SafeEnumerateDirectories(runtimeContainer))
            {
                string safeId = Path.GetFileName(instContainer);
                if (activeSet.Contains(safeId))
                    continue;
                string runtimeRoot = Path.Combine(instContainer, "counterstrikesharp");
                foreach (string sub in new[] { "api", "bin", "dotnet", "lang" })
                {
                    string p = Path.Combine(runtimeRoot, sub);
                    if (DirectoryJunctionHelper.IsBrokenJunction(p) && DirectoryJunctionHelper.TryDeleteJunctionOnly(p))
                        removed++;
                }
                removed += RemoveBrokenJunctionsInFolder(Path.Combine(runtimeRoot, "plugins"));
                removed += RemoveBrokenJunctionsInFolder(Path.Combine(runtimeRoot, "configs", "plugins"));
                removed += RemoveBrokenJunctionsInFolder(Path.Combine(runtimeRoot, "shared"));
            }
        }

        foreach (string rawId in knownInstanceIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(rawId)) continue;
            if (activeSet.Contains(rawId))
            {
                warnings.Add($"A instância '{rawId}' está em execução; pare e reinicie para aplicar a reparação das junções.");
                continue;
            }
            try
            {
                string? rel = MaterializeForInstance(installation, rawId);
                if (!string.IsNullOrWhiteSpace(rel))
                    rematerialized++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                warnings.Add($"Falha ao re-materializar '{rawId}': {ex.Message}");
            }
        }

        string summary = $"Reparação concluída: {removed} junção(ões) partida(s) removida(s), {rematerialized} instância(s) re-materializada(s).";
        if (warnings.Count > 0)
            summary += $" ({warnings.Count} aviso(s)).";
        return new PluginLayoutRepairResult(removed, rematerialized, warnings, summary);
    }

    public static void TryRefreshAllIdleExistingRuntimes(Installation installation)
    {
        string runtimeContainer = Path.Combine(installation.BaseDirectory, "game", "csgo", "addons", RuntimeInstancesFolderName);
        if (!Directory.Exists(runtimeContainer))
            return;

        var ids = SafeEnumerateDirectories(runtimeContainer)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Cast<string>()
            .ToArray();

        if (ids.Length > 0)
            TryRefreshIdleInstanceRuntimes(installation, ids);
    }

    public static void TryRefreshIdleInstanceRuntimes(Installation installation, IEnumerable<string> instanceIds)
    {
        foreach (string rawId in instanceIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(rawId)) continue;
            string safeId;
            try { safeId = SanitizeInstanceId(rawId); }
            catch { continue; }

            string runtimeRoot = GetInstanceRuntimeRoot(installation.BaseDirectory, safeId);
            if (!Directory.Exists(runtimeRoot))
                continue;

            FileStream? instLock = null;
            try
            {
                instLock = installation.AcquireInstanceMaintenance(safeId);
            }
            catch (IOException)
            {
                // Instance is currently running (runtime lock held) or otherwise locked; never disturb it.
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            try
            {
                foreach (string sub in new[] { "api", "bin", "dotnet", "lang" })
                {
                    string p = Path.Combine(runtimeRoot, sub);
                    if (DirectoryJunctionHelper.IsBrokenJunction(p))
                        DirectoryJunctionHelper.TryDeleteJunctionOnly(p);
                }
                RemoveBrokenJunctionsInFolder(Path.Combine(runtimeRoot, "plugins"));
                RemoveBrokenJunctionsInFolder(Path.Combine(runtimeRoot, "configs", "plugins"));
                RemoveBrokenJunctionsInFolder(Path.Combine(runtimeRoot, "shared"));

                _ = MaterializeForInstance(installation, safeId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Best-effort refresh must never fail the caller's completed plugin operation.
            }
            finally
            {
                instLock.Dispose();
            }
        }
    }

    public static PluginIsolationCheckResult InspectPluginIsolation(
        Installation installation,
        string instanceId,
        string pluginName)
    {
        if (string.IsNullOrWhiteSpace(pluginName))
        {
            return new PluginIsolationCheckResult(false, false, false, false, false, "Nome do plugin inválido.");
        }

        bool rgActive = DirectoryJunctionHelper.IsRedirectionGuardActive();
        string sharedCss = GetSharedCssRoot(installation.BaseDirectory);
        string cssDll = Path.Combine(sharedCss, "bin", "win64", "counterstrikesharp.dll");
        bool cssInstalled = Directory.Exists(sharedCss) && File.Exists(cssDll);

        string safeId = SanitizeInstanceId(instanceId);
        string instPluginDir = Path.Combine(GetInstancePluginsDirectory(installation.Root, safeId), pluginName.Trim());
        string sharedPluginDir = Path.Combine(sharedCss, "plugins", pluginName.Trim());
        bool inInstance = Directory.Exists(instPluginDir) && !DirectoryJunctionHelper.IsBrokenJunction(instPluginDir) && SafeHasAnyPluginDll(instPluginDir, pluginName.Trim());
        bool inShared = Directory.Exists(sharedPluginDir) && !DirectoryJunctionHelper.IsBrokenJunction(sharedPluginDir) && SafeHasAnyPluginDll(sharedPluginDir, pluginName.Trim());

        if (rgActive)
        {
            return new PluginIsolationCheckResult(
                false, inInstance, inShared, cssInstalled, true,
                "Windows RedirectionGuard está ativo neste processo e bloqueia o isolamento via junções NTFS (+css_basepath). Feche o gestor e o Worker e abra-o pelo Menu Iniciar.");
        }

        if (!cssInstalled)
        {
            return new PluginIsolationCheckResult(
                false, inInstance, inShared, false, false,
                "CounterStrikeSharp não está instalado na base CS2 partilhada.");
        }

        if (!inInstance && !inShared)
        {
            return new PluginIsolationCheckResult(
                false, false, false, true, false,
                $"Plugin '{pluginName}' não foi encontrado nem na instância '{safeId}' nem na base partilhada.");
        }

        string scopeInfo = inInstance
            ? $"Plugin '{pluginName}' isolado no store da instância '{safeId}' (+css_basepath)."
            : $"Plugin '{pluginName}' está na base partilhada/legada, mas será isolado em runtime via junções NTFS (+css_basepath) sem alterar outras instâncias nem mover ficheiros físicos.";
        return new PluginIsolationCheckResult(true, inInstance, inShared, true, false, scopeInfo);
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

        return SafeEnumerateDirectories(pluginsDir)
            .Where(d => !DirectoryJunctionHelper.IsBrokenJunction(d))
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Cast<string>()
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void InspectPluginDirectoryHealth(string folder, List<PluginLayoutIssue> issues)
    {
        if (!Directory.Exists(folder))
            return;

        foreach (string dir in SafeEnumerateDirectories(folder))
        {
            string name = Path.GetFileName(dir);
            if (string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase))
                continue;

            if (DirectoryJunctionHelper.IsBrokenJunction(dir))
            {
                issues.Add(new PluginLayoutIssue(
                    PluginLayoutIssueKind.BrokenJunction,
                    dir,
                    $"Junção NTFS partida na pasta de plugin '{name}': '{dir}'.",
                    CanAutoRepair: true));
                continue;
            }

            try
            {
                _ = HasAnyPluginDll(dir, name);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add(new PluginLayoutIssue(
                    PluginLayoutIssueKind.UnreadablePluginFolder,
                    dir,
                    $"Não foi possível ler a pasta do plugin '{name}': {ex.Message}",
                    CanAutoRepair: false));
            }
        }
    }

    private static void InspectSingleRuntimeHealth(
        Installation installation,
        string safeId,
        string runtimeRoot,
        string sharedCss,
        List<PluginLayoutIssue> issues)
    {
        if (!Directory.Exists(runtimeRoot))
            return;

        foreach (string sub in new[] { "api", "bin", "dotnet", "lang" })
        {
            string p = Path.Combine(runtimeRoot, sub);
            if (DirectoryJunctionHelper.IsBrokenJunction(p))
            {
                issues.Add(new PluginLayoutIssue(
                    PluginLayoutIssueKind.BrokenJunction,
                    p,
                    $"Junção NTFS partida do framework ('{sub}') na instância '{safeId}'.",
                    CanAutoRepair: true));
            }
        }

        foreach (string sub in new[] { "plugins", Path.Combine("configs", "plugins"), "shared" })
        {
            string subPath = Path.Combine(runtimeRoot, sub);
            if (!Directory.Exists(subPath)) continue;
            foreach (string child in SafeEnumerateDirectories(subPath))
            {
                if (DirectoryJunctionHelper.IsBrokenJunction(child))
                {
                    issues.Add(new PluginLayoutIssue(
                        PluginLayoutIssueKind.BrokenJunction,
                        child,
                        $"Junção NTFS partida ('{Path.GetFileName(child)}') em '{sub}' na instância '{safeId}'.",
                        CanAutoRepair: true));
                }
            }
        }

        var expectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddValidPluginNames(Path.Combine(sharedCss, "plugins"), expectedNames);
        AddValidPluginNames(GetInstancePluginsDirectory(installation.Root, safeId), expectedNames);

        string runtimePluginsDir = Path.Combine(runtimeRoot, "plugins");
        var actualNames = new HashSet<string>(
            SafeEnumerateDirectories(runtimePluginsDir)
                .Where(d => !DirectoryJunctionHelper.IsBrokenJunction(d))
                .Select(Path.GetFileName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Cast<string>(),
            StringComparer.OrdinalIgnoreCase);

        if (!expectedNames.SetEquals(actualNames))
        {
            issues.Add(new PluginLayoutIssue(
                PluginLayoutIssueKind.StaleRuntimeJunctions,
                runtimePluginsDir,
                $"Junções de runtime da instância '{safeId}' desatualizadas (esperado: {expectedNames.Count}, materializado: {actualNames.Count}).",
                CanAutoRepair: true));
        }
    }

    private static void AddValidPluginNames(string folder, HashSet<string> target)
    {
        if (!Directory.Exists(folder))
            return;
        foreach (string dir in SafeEnumerateDirectories(folder))
        {
            string name = Path.GetFileName(dir);
            if (string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase)) continue;
            if (DirectoryJunctionHelper.IsBrokenJunction(dir)) continue;
            if (SafeHasAnyPluginDll(dir, name))
                target.Add(name);
        }
    }

    private static int RemoveBrokenJunctionsInFolder(string folder)
    {
        if (!Directory.Exists(folder))
            return 0;
        int removed = 0;
        foreach (string dir in SafeEnumerateDirectories(folder))
        {
            if (DirectoryJunctionHelper.IsBrokenJunction(dir) && DirectoryJunctionHelper.TryDeleteJunctionOnly(dir))
                removed++;
        }
        return removed;
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string path)
    {
        if (!Directory.Exists(path))
            return [];
        try
        {
            return Directory.EnumerateDirectories(path).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static void RescueRuntimePluginConfigs(
        string runtimePluginConfigs,
        string instancePlugins,
        string instancePluginConfigs,
        string sharedPluginConfigs)
    {
        if (!Directory.Exists(runtimePluginConfigs) || DirectoryJunctionHelper.IsReparsePoint(runtimePluginConfigs))
            return;

        foreach (string dir in SafeEnumerateDirectories(runtimePluginConfigs))
        {
            // Only rescue real directories created by plugins at runtime; junctions already write directly to the canonical store.
            if (DirectoryJunctionHelper.IsReparsePoint(dir))
                continue;

            string name = Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(name) || string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            string canonicalTarget = Directory.Exists(Path.Combine(instancePlugins, name))
                ? Path.Combine(instancePluginConfigs, name)
                : Path.Combine(sharedPluginConfigs, name);

            CopyMissingOrNewerFiles(dir, canonicalTarget);
        }
    }

    private static void CopyMissingOrNewerFiles(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (string subDir in SafeEnumerateDirectories(sourceDir))
        {
            if (DirectoryJunctionHelper.IsReparsePoint(subDir)) continue;
            CopyMissingOrNewerFiles(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
        }

        string[] files;
        try
        {
            files = Directory.EnumerateFiles(sourceDir).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (string srcFile in files)
        {
            if (DirectoryJunctionHelper.IsReparsePoint(srcFile)) continue;
            string dstFile = Path.Combine(destinationDir, Path.GetFileName(srcFile));
            try
            {
                if (!File.Exists(dstFile) || File.GetLastWriteTimeUtc(srcFile) > File.GetLastWriteTimeUtc(dstFile))
                    File.Copy(srcFile, dstFile, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Preserve best-effort rescue without failing instance startup.
            }
        }
    }

    private static bool SafeHasAnyPluginDll(string dir, string name)
    {
        try
        {
            return HasAnyPluginDll(dir, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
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
