using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Extensions;

public sealed partial class PluginManagerService
{
    [GeneratedRegex(@"^[a-zA-Z0-9_.-]{1,64}/[a-zA-Z0-9_.-]{1,64}$")]
    private static partial Regex GitHubRepoRegex();

    [GeneratedRegex(@"^[a-zA-Z0-9_.-]{1,100}$")]
    private static partial Regex SafePluginNameRegex();

    [GeneratedRegex(@"\[\s*#?\d+\s*(?::\s*(?<status>[a-zA-Z]+)\s*\]:|\s*(?:\]|:))\s*""?(?<name>[^""(\r\n]+)""?", RegexOptions.IgnoreCase)]
    private static partial Regex LoadedPluginBracketRegex();

    private sealed record StoredPluginMetadata(
        string Id,
        string Name,
        string Framework,
        string Version,
        string Author,
        string Description,
        IReadOnlyList<string> Dependencies,
        PluginSourceKind SourceKind,
        string? SourceReference);

    private readonly HttpClient http;
    private readonly ExtensionHistoryStore history;
    private readonly SemaphoreSlim gate = new(1, 1);

    public PluginManagerService(HttpClient? httpClient = null, ExtensionHistoryStore? historyStore = null)
    {
        http = httpClient ?? FrameworkManagerService.CreateDefaultHttpClient();
        history = historyStore ?? new ExtensionHistoryStore();
    }

    public async Task<IReadOnlyList<InstalledPluginInfo>> ScanPluginsAsync(
        Installation? installation,
        IReadOnlyList<FrameworkStatus> frameworks,
        IReadOnlyList<string>? metaListLines = null,
        IReadOnlyList<string>? cssPluginsLines = null,
        CancellationToken token = default)
    {
        if (installation is null) return [];

        bool mmReady = frameworks.Any(f => f.Kind == FrameworkKind.MetamodSource && f.IsInstalled && f.GameInfoConfigured);
        bool cssReady = frameworks.Any(f => f.Kind == FrameworkKind.CounterStrikeSharp && f.IsInstalled);
        var stored = await LoadMetadataAsync(installation.Root, token);
        var serverStates = ParseServerLoadStates(metaListLines, cssPluginsLines);

        var results = new List<InstalledPluginInfo>();
        string cssPluginsDir = GetCssPluginsDirectory(installation.BaseDirectory);
        if (Directory.Exists(cssPluginsDir))
        {
            ScanCssFolder(cssPluginsDir, enabled: true, mmReady, cssReady, stored, serverStates, results);
            string disabledDir = Path.Combine(cssPluginsDir, "disabled");
            if (Directory.Exists(disabledDir))
                ScanCssFolder(disabledDir, enabled: false, mmReady, cssReady, stored, serverStates, results);
        }

        // Also detect CS2Fixes if present as a Metamod extension
        var fixes = frameworks.FirstOrDefault(f => f.Kind == FrameworkKind.Cs2Fixes && f.IsInstalled);
        if (fixes is not null)
        {
            var (loadState, loadDetail) = ResolveServerState("cs2fixes", serverStates, metaListLines is not null || cssPluginsLines is not null);
            results.Add(new InstalledPluginInfo(
                "metamod:cs2fixes",
                "CS2Fixes",
                "Metamod",
                fixes.InstalledVersion ?? "Desconhecida",
                "Source2ZE",
                "Extensão nativa Metamod para CS2.",
                ["Metamod:Source"],
                PluginSourceKind.SharedBase,
                fixes.OfficialUrl,
                true,
                fixes.InstallPath,
                !mmReady,
                mmReady ? null : "Requer Metamod:Source instalado e registado em gameinfo.gi.",
                loadState,
                loadDetail));
        }

        return results
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<InstalledPluginInfo> ImportFromZipAsync(
        Installation installation,
        string zipFilePath,
        PluginSourceKind sourceKind = PluginSourceKind.LocalZip,
        string? sourceReference = null,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(zipFilePath) || !File.Exists(zipFilePath))
            throw new FileNotFoundException("Arquivo ZIP do plugin não encontrado.");

        ArchiveSecurity.EnsureNoReparsePoints(zipFilePath);
        long len = new FileInfo(zipFilePath).Length;
        if (len > ArchiveSecurity.DefaultMaxDownloadBytes)
            throw new InvalidDataException($"O arquivo ZIP excede o limite de {ArchiveSecurity.DefaultMaxDownloadBytes / (1024 * 1024)} MiB.");

        byte[] bytes = await File.ReadAllBytesAsync(zipFilePath, token);
        return await InstallFromZipBytesAsync(installation, bytes, sourceKind, sourceReference ?? Path.GetFileName(zipFilePath), token);
    }

    public async Task<InstalledPluginInfo> ImportFromGitHubReleaseAsync(
        Installation installation,
        string repository,
        CancellationToken token = default)
    {
        string repo = (repository ?? "").Trim();
        if (!GitHubRepoRegex().IsMatch(repo))
            throw new ArgumentException("Indique um repositório GitHub válido no formato 'autor/repositorio'.");

        string apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";
        ArchiveSecurity.ValidateOfficialHttpsUri(apiUrl);
        using var resp = await http.GetAsync(apiUrl, token);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token));
        var root = doc.RootElement;
        string tag = root.TryGetProperty("tag_name", out var tEl) ? (tEl.GetString() ?? "desconhecida") : "desconhecida";
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"O release {tag} de {repo} não contém pacotes ZIP.");

        string? downloadUrl = null;
        string? sha256 = null;
        string? assetName = null;

        foreach (var asset in assets.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            string url = asset.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? "") : "";
            if (!url.StartsWith($"https://github.com/{repo}/releases/download/", StringComparison.OrdinalIgnoreCase))
                continue;

            downloadUrl = url;
            assetName = name;
            sha256 = asset.TryGetProperty("digest", out var dEl) ? dEl.GetString() : null;
            if (name.Contains("win", StringComparison.OrdinalIgnoreCase)) break;
        }

        if (downloadUrl is null)
            throw new InvalidDataException($"Nenhum asset .zip oficial encontrado no release {tag} de {repo}.");

        byte[] zipBytes = await ArchiveSecurity.DownloadValidatedBytesAsync(http, downloadUrl, sha256, ArchiveSecurity.DefaultMaxDownloadBytes, token);
        return await InstallFromZipBytesAsync(installation, zipBytes, PluginSourceKind.GitHubRelease, $"{repo}@{tag} ({assetName})", token, versionOverride: tag);
    }

    public async Task SetPluginEnabledAsync(Installation installation, InstalledPluginInfo plugin, bool enable, CancellationToken token = default)
    {
        if (!string.Equals(plugin.Framework, "CounterStrikeSharp", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Ativação/desativação por pasta é suportada apenas para plugins CounterStrikeSharp.");

        if (plugin.IsEnabled == enable) return;

        await gate.WaitAsync(token);
        try
        {
            installation.PrepareRoot();
            await using var maintenance = installation.AcquireMaintenance();

            string pluginsRoot = GetCssPluginsDirectory(installation.BaseDirectory);
            string disabledRoot = Path.Combine(pluginsRoot, "disabled");
            string src = plugin.DirectoryPath;
            string dst = enable
                ? Path.Combine(pluginsRoot, plugin.Name)
                : Path.Combine(disabledRoot, plugin.Name);

            ArchiveSecurity.EnsureNoReparsePoints(pluginsRoot);
            if (!Directory.Exists(src))
                throw new DirectoryNotFoundException($"Diretório do plugin '{plugin.Name}' não encontrado.");
            if (Directory.Exists(dst))
                throw new IOException($"Já existe uma pasta de destino para '{plugin.Name}'.");

            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            Directory.Move(src, dst);

            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                DateTimeOffset.UtcNow, enable ? "Ativação" : "Desativação", plugin.Name, "Concluída",
                $"{plugin.Name} {(enable ? "ativado" : "desativado")} na base partilhada."), token);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RemovePluginAsync(Installation installation, InstalledPluginInfo plugin, CancellationToken token = default)
    {
        if (!string.Equals(plugin.Framework, "CounterStrikeSharp", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Extensões de framework devem ser removidas na aba Frameworks.");

        await gate.WaitAsync(token);
        try
        {
            installation.PrepareRoot();
            await using var maintenance = installation.AcquireMaintenance();

            string cssPluginsRoot = Path.GetFullPath(GetCssPluginsDirectory(installation.BaseDirectory)) + Path.DirectorySeparatorChar;
            string target = Path.GetFullPath(plugin.DirectoryPath);
            if (!target.StartsWith(cssPluginsRoot, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Caminho de remoção fora da pasta de plugins da base V2.");

            if (Directory.Exists(target))
            {
                string backupDir = Path.Combine(installation.Root, "extensions-backups", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-remove-" + plugin.Name);
                ArchiveSecurity.CopyDirectorySafely(target, backupDir);
                Directory.Delete(target, true);
            }

            var stored = await LoadMetadataAsync(installation.Root, token);
            stored.Remove(plugin.Id);
            await SaveMetadataAsync(installation.Root, stored, token);

            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                DateTimeOffset.UtcNow, "Remoção", plugin.Name, "Concluída",
                $"Plugin {plugin.Name} removido com backup preservado."), token);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<InstalledPluginInfo> InstallFromZipBytesAsync(
        Installation installation,
        byte[] zipBytes,
        PluginSourceKind sourceKind,
        string sourceReference,
        CancellationToken token,
        string? versionOverride = null)
    {
        await gate.WaitAsync(token);
        string? staging = null;
        string? backupDir = null;
        string targetName = "plugin";
        try
        {
            installation.PrepareRoot();
            await using var maintenance = installation.AcquireMaintenance();
            ArchiveSecurity.EnsureNoReparsePoints(installation.BaseDirectory);

            staging = Path.Combine(installation.Root, "extensions-staging", "plugin-" + Guid.NewGuid().ToString("N"));
            using (var ms = new MemoryStream(zipBytes))
                ArchiveSecurity.ExtractZipSafely(ms, staging, ArchiveSecurity.DefaultMaxExtractedBytes, ArchiveSecurity.DefaultMaxEntries, token);

            var (pluginName, sourcePluginDir, sourceConfigDir) = LocatePluginPayload(staging);
            targetName = pluginName;

            string cssRoot = Path.Combine(installation.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp");
            string destPluginDir = Path.Combine(cssRoot, "plugins", pluginName);
            string destConfigDir = Path.Combine(cssRoot, "configs", "plugins", pluginName);

            if (Directory.Exists(destPluginDir))
            {
                backupDir = Path.Combine(installation.Root, "extensions-backups", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-plugin-" + pluginName);
                ArchiveSecurity.CopyDirectorySafely(destPluginDir, backupDir);
            }

            try
            {
                if (Directory.Exists(destPluginDir))
                    Directory.Delete(destPluginDir, true);
                ArchiveSecurity.CopyDirectorySafely(sourcePluginDir, destPluginDir);
                if (sourceConfigDir is not null && !Directory.Exists(destConfigDir))
                    ArchiveSecurity.CopyDirectorySafely(sourceConfigDir, destConfigDir);

                var (ver, author, desc, deps) = ReadLocalManifestOrDll(destPluginDir, pluginName);
                if (!string.IsNullOrWhiteSpace(versionOverride) && ver == "Desconhecida")
                    ver = versionOverride;

                string id = $"css:{pluginName.ToLowerInvariant()}";
                var stored = await LoadMetadataAsync(installation.Root, CancellationToken.None);
                stored[id] = new StoredPluginMetadata(id, pluginName, "CounterStrikeSharp", ver, author, desc, deps, sourceKind, sourceReference);
                await SaveMetadataAsync(installation.Root, stored, CancellationToken.None);

                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    DateTimeOffset.UtcNow, "Instalação/Atualização", pluginName, "Concluída",
                    $"{pluginName} ({ver}) importado de {sourceReference}."), CancellationToken.None);

                return new InstalledPluginInfo(
                    id, pluginName, "CounterStrikeSharp", ver, author, desc, deps, sourceKind, sourceReference,
                    true, destPluginDir, false, null, PluginServerLoadState.Unknown, "Instalado; reinicie e consulte no servidor.");
            }
            catch (Exception ex)
            {
                if (backupDir is not null && Directory.Exists(backupDir))
                {
                    try
                    {
                        if (Directory.Exists(destPluginDir)) Directory.Delete(destPluginDir, true);
                        ArchiveSecurity.CopyDirectorySafely(backupDir, destPluginDir);
                    }
                    catch { }
                }
                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    DateTimeOffset.UtcNow, "Rollback", targetName, "Revertida",
                    $"Falha ao instalar {targetName}: revertido ({ex.Message})."), CancellationToken.None);
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                DateTimeOffset.UtcNow, "Instalação/Atualização", targetName, "Cancelada",
                "Importação cancelada pelo utilizador."), CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                DateTimeOffset.UtcNow, "Instalação/Atualização", targetName, "Falha", ex.Message), CancellationToken.None);
            throw;
        }
        finally
        {
            if (staging is not null && Directory.Exists(staging))
                try { Directory.Delete(staging, true); } catch { }
            gate.Release();
        }
    }

    private static (string PluginName, string PluginDir, string? ConfigDir) LocatePluginPayload(string staging)
    {
        // Case A: addons/counterstrikesharp/plugins/<Name>/<Name>.dll (or nested under game/csgo/)
        string cssPlugins = Path.Combine(staging, "game", "csgo", "addons", "counterstrikesharp", "plugins");
        string cssConfigs = Path.Combine(staging, "game", "csgo", "addons", "counterstrikesharp", "configs", "plugins");
        if (!Directory.Exists(cssPlugins))
        {
            cssPlugins = Path.Combine(staging, "addons", "counterstrikesharp", "plugins");
            cssConfigs = Path.Combine(staging, "addons", "counterstrikesharp", "configs", "plugins");
        }

        if (Directory.Exists(cssPlugins))
        {
            foreach (string dir in Directory.EnumerateDirectories(cssPlugins))
            {
                string name = Path.GetFileName(dir);
                if (string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase)) continue;
                if (SafePluginNameRegex().IsMatch(name) && File.Exists(Path.Combine(dir, name + ".dll")))
                {
                    string cfg = Path.Combine(cssConfigs, name);
                    return (name, dir, Directory.Exists(cfg) ? cfg : null);
                }
            }
        }

        // Case B: <Name>/<Name>.dll directly at ZIP root
        foreach (string dir in Directory.EnumerateDirectories(staging))
        {
            string name = Path.GetFileName(dir);
            if (SafePluginNameRegex().IsMatch(name) && File.Exists(Path.Combine(dir, name + ".dll")))
                return (name, dir, null);
        }

        // Case C: single DLL directly in staging root
        var rootDlls = Directory.EnumerateFiles(staging, "*.dll", SearchOption.TopDirectoryOnly).ToArray();
        if (rootDlls.Length == 1)
        {
            string name = Path.GetFileNameWithoutExtension(rootDlls[0]);
            if (SafePluginNameRegex().IsMatch(name))
                return (name, staging, null);
        }

        throw new InvalidDataException("Estrutura de plugin CounterStrikeSharp inválida: esperado '<Nome>/<Nome>.dll' ou 'addons/counterstrikesharp/plugins/<Nome>/<Nome>.dll'.");
    }

    private static void ScanCssFolder(
        string folder,
        bool enabled,
        bool mmReady,
        bool cssReady,
        Dictionary<string, StoredPluginMetadata> stored,
        Dictionary<string, (PluginServerLoadState State, string Detail)> serverStates,
        List<InstalledPluginInfo> results)
    {
        foreach (string dir in Directory.EnumerateDirectories(folder))
        {
            string name = Path.GetFileName(dir);
            if (enabled && string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(Path.Combine(dir, name + ".dll")) && !Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).Any())
                continue;

            string id = $"css:{name.ToLowerInvariant()}";
            stored.TryGetValue(id, out var meta);
            var (dllVer, dllAuthor, dllDesc, dllDeps) = ReadLocalManifestOrDll(dir, name);

            string version = meta?.Version ?? dllVer;
            string author = meta?.Author ?? dllAuthor;
            string desc = meta?.Description ?? dllDesc;
            var deps = meta?.Dependencies.Count > 0 ? meta.Dependencies : dllDeps;
            bool missingDep = !mmReady || !cssReady;
            string? warn = !mmReady
                ? "Metamod:Source ausente ou não registado em gameinfo.gi."
                : (!cssReady ? "CounterStrikeSharp ausente na base partilhada." : null);

            bool hasServerReport = serverStates.Count > 0;
            var (loadState, loadDetail) = ResolveServerState(name, serverStates, hasServerReport);

            results.Add(new InstalledPluginInfo(
                id, name, "CounterStrikeSharp", version, author, desc, deps,
                meta?.SourceKind ?? PluginSourceKind.SharedBase,
                meta?.SourceReference,
                enabled, dir, missingDep, warn, loadState, loadDetail));
        }
    }

    public static Dictionary<string, (PluginServerLoadState State, string Detail)> ParseServerLoadStates(
        IReadOnlyList<string>? metaListLines,
        IReadOnlyList<string>? cssPluginsLines) =>
        ParseServerLoadStates(null, metaListLines, cssPluginsLines);

    public static Dictionary<string, (PluginServerLoadState State, string Detail)> ParseServerLoadStates(
        IReadOnlyList<string>? metaVersionLines,
        IReadOnlyList<string>? metaListLines,
        IReadOnlyList<string>? cssPluginsLines)
    {
        var map = new Dictionary<string, (PluginServerLoadState, string)>(StringComparer.OrdinalIgnoreCase);

        if (metaVersionLines is not null)
        {
            foreach (string line in metaVersionLines)
            {
                if (line.Contains("Metamod:Source", StringComparison.OrdinalIgnoreCase))
                {
                    map["metamod:source"] = (PluginServerLoadState.ConfirmedLoaded, line.Trim());
                    break;
                }
                if (line.Contains("Unknown command", StringComparison.OrdinalIgnoreCase))
                {
                    map["metamod:source"] = (PluginServerLoadState.FailedToLoad, line.Trim());
                }
            }
        }

        if (metaListLines is not null)
        {
            foreach (string line in metaListLines)
            {
                if (!map.ContainsKey("metamod:source"))
                {
                    if (line.Contains("Unknown command", StringComparison.OrdinalIgnoreCase))
                    {
                        map["metamod:source"] = (PluginServerLoadState.FailedToLoad, line.Trim());
                    }
                    else if (line.Contains("Listing", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("No plugins loaded", StringComparison.OrdinalIgnoreCase)
                        || LoadedPluginBracketRegex().IsMatch(line))
                    {
                        map["metamod:source"] = (PluginServerLoadState.ConfirmedLoaded, "Metamod:Source ativo (respondeu a meta list).");
                    }
                }

                if (line.Contains("CounterStrikeSharp", StringComparison.OrdinalIgnoreCase))
                {
                    bool failed = line.Contains("FAILED", StringComparison.OrdinalIgnoreCase) || line.Contains("Error", StringComparison.OrdinalIgnoreCase);
                    map["counterstrikesharp"] = failed
                        ? (PluginServerLoadState.FailedToLoad, line.Trim())
                        : (PluginServerLoadState.ConfirmedLoaded, line.Trim());
                }

                if (line.Contains("CS2Fixes", StringComparison.OrdinalIgnoreCase))
                {
                    bool failed = line.Contains("FAILED", StringComparison.OrdinalIgnoreCase) || line.Contains("Error", StringComparison.OrdinalIgnoreCase);
                    map["cs2fixes"] = failed
                        ? (PluginServerLoadState.FailedToLoad, line.Trim())
                        : (PluginServerLoadState.ConfirmedLoaded, line.Trim());
                }
            }
        }

        if (cssPluginsLines is not null)
        {
            foreach (string line in cssPluginsLines)
            {
                if (!map.ContainsKey("counterstrikesharp") &&
                    (line.Contains("Listing", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("No plugins", StringComparison.OrdinalIgnoreCase)
                    || LoadedPluginBracketRegex().IsMatch(line)))
                {
                    map["counterstrikesharp"] = (PluginServerLoadState.ConfirmedLoaded, "CounterStrikeSharp ativo (respondeu a css_plugins list).");
                }

                var m = LoadedPluginBracketRegex().Match(line);
                if (m.Success)
                {
                    string name = m.Groups["name"].Value.Trim();
                    string bracketStatus = m.Groups["status"].Value.Trim();
                    bool failed = bracketStatus.Equals("FAILED", StringComparison.OrdinalIgnoreCase)
                        || bracketStatus.Equals("ERROR", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("FAILED", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("Error", StringComparison.OrdinalIgnoreCase);
                    bool unloaded = bracketStatus.Equals("UNLOADED", StringComparison.OrdinalIgnoreCase);
                    map[name] = failed
                        ? (PluginServerLoadState.FailedToLoad, line.Trim())
                        : unloaded
                            ? (PluginServerLoadState.ConfirmedNotLoaded, line.Trim())
                            : (PluginServerLoadState.ConfirmedLoaded, line.Trim());
                }
            }
        }

        return map;
    }

    private static (PluginServerLoadState State, string Detail) ResolveServerState(
        string pluginName,
        Dictionary<string, (PluginServerLoadState State, string Detail)> serverStates,
        bool hasServerReport)
    {
        if (serverStates.TryGetValue(pluginName, out var found))
            return found;
        if (hasServerReport)
            return (PluginServerLoadState.ConfirmedNotLoaded, "Não listado na resposta atual do servidor.");
        return (PluginServerLoadState.Unknown, "Não confirmado (consulte o servidor em execução).");
    }

    private static (string Version, string Author, string Description, IReadOnlyList<string> Deps) ReadLocalManifestOrDll(string dir, string name)
    {
        string version = "Desconhecida";
        string author = "Desconhecido";
        string desc = "Sem descrição.";
        var deps = new List<string> { "CounterStrikeSharp", "Metamod:Source" };

        string manifestPath = Path.Combine(dir, "plugin.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var r = doc.RootElement;
                if (TryGetStringCaseInsensitive(r, "version", out var v)) version = v;
                if (TryGetStringCaseInsensitive(r, "author", out var a)) author = a;
                if (TryGetStringCaseInsensitive(r, "description", out var d)) desc = d;
            }
            catch { }
        }

        string dll = Path.Combine(dir, name + ".dll");
        if (File.Exists(dll))
        {
            try
            {
                var fvi = FileVersionInfo.GetVersionInfo(dll);
                if (version == "Desconhecida" && !string.IsNullOrWhiteSpace(fvi.ProductVersion)) version = fvi.ProductVersion;
                if (author == "Desconhecido" && !string.IsNullOrWhiteSpace(fvi.CompanyName)) author = fvi.CompanyName;
                if (desc == "Sem descrição." && !string.IsNullOrWhiteSpace(fvi.FileDescription)) desc = fvi.FileDescription;
            }
            catch { }
        }

        return (version, author, desc, deps);
    }

    private static bool TryGetStringCaseInsensitive(JsonElement obj, string propertyName, out string value)
    {
        value = "";
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
            {
                string? s = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                {
                    value = s.Trim();
                    return true;
                }
            }
        }
        return false;
    }

    public static string GetCssPluginsDirectory(string baseDirectory) =>
        Path.Combine(baseDirectory, "game", "csgo", "addons", "counterstrikesharp", "plugins");

    private static async Task<Dictionary<string, StoredPluginMetadata>> LoadMetadataAsync(string root, CancellationToken token)
    {
        string path = Path.Combine(root, "plugins-metadata.json");
        if (!File.Exists(path)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var list = JsonSerializer.Deserialize<List<StoredPluginMetadata>>(await File.ReadAllTextAsync(path, token)) ?? [];
            return list.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        }
        catch { return new(StringComparer.OrdinalIgnoreCase); }
    }

    private static async Task SaveMetadataAsync(string root, Dictionary<string, StoredPluginMetadata> data, CancellationToken token)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "plugins-metadata.json");
        string tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(data.Values.ToArray(), new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false), token);
        File.Move(tmp, path, true);
    }
}
