using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Extensions;

public sealed partial class FrameworkManagerService
{
    [GeneratedRegex(@"^#define\s+METAMOD_PLAPI_VERSION\s+(\d+)\b", RegexOptions.Multiline)]
    private static partial Regex PluginApiRegex();

    [GeneratedRegex(@"^(\s*)Game_LowViolence\s+csgo_lv\b.*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex LowViolenceLineRegex();

    private const string MetamodRepo = "alliedmodders/metamod-source";
    private const string CssRepo = "roflmuffin/CounterStrikeSharp";
    private const string Cs2FixesRepo = "Source2ZE/CS2Fixes";

    private sealed record InstalledFrameworkRecord(string Version, int? PluginApiVersion, DateTimeOffset InstalledAtUtc);

    private readonly HttpClient http;
    private readonly ExtensionHistoryStore history;
    private readonly SemaphoreSlim operationGate = new(1, 1);

    public FrameworkManagerService(HttpClient? httpClient = null, ExtensionHistoryStore? historyStore = null)
    {
        http = httpClient ?? CreateDefaultHttpClient();
        history = historyStore ?? new ExtensionHistoryStore();
    }

    public static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CS2Servers-V2");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public Task<IReadOnlyList<FrameworkStatus>> InspectAsync(
        Installation? installation,
        IReadOnlyDictionary<FrameworkKind, FrameworkReleaseInfo>? available = null,
        CancellationToken token = default) =>
        InspectAsync(installation, available, null, token);

    public async Task<IReadOnlyList<FrameworkStatus>> InspectAsync(
        Installation? installation,
        IReadOnlyDictionary<FrameworkKind, FrameworkReleaseInfo>? available,
        IReadOnlyDictionary<string, (PluginServerLoadState State, string Detail)>? serverStates,
        CancellationToken token = default)
    {
        var state = installation is not null
            ? await LoadStateAsync(installation.Root, token)
            : new Dictionary<FrameworkKind, InstalledFrameworkRecord>();

        string? csgoDir = installation is not null ? Path.Combine(installation.BaseDirectory, "game", "csgo") : null;
        string? addonsDir = csgoDir is not null ? Path.Combine(csgoDir, "addons") : null;

        // 1. Metamod:Source
        string mmDir = addonsDir is not null ? Path.Combine(addonsDir, "metamod") : "";
        bool mmBin = addonsDir is not null && (
            File.Exists(Path.Combine(mmDir, "bin", "win64", "metamod.2.cs2.dll")) ||
            File.Exists(Path.Combine(mmDir, "bin", "win64", "server.dll")));
        bool mmVdf = addonsDir is not null && (
            File.Exists(Path.Combine(addonsDir, "metamod.vdf")) ||
            File.Exists(Path.Combine(addonsDir, "metamod_x64.vdf")));
        bool gameInfoConfigured = csgoDir is not null && IsGameInfoConfigured(Path.Combine(csgoDir, "gameinfo.gi"));
        bool mmInstalled = mmBin || (Directory.Exists(mmDir) && mmVdf);
        state.TryGetValue(FrameworkKind.MetamodSource, out var mmRec);
        string? mmVer = mmRec?.Version ?? (mmInstalled ? ReadDllVersion(Path.Combine(mmDir, "bin", "win64", "metamod.2.cs2.dll")) : null);
        FrameworkReleaseInfo? mmAvail = available is not null && available.TryGetValue(FrameworkKind.MetamodSource, out var mma) ? mma : null;

        string mmMsg = !mmInstalled
            ? "Metamod:Source não instalado."
            : gameInfoConfigured
                ? "Metamod detetado e registado em gameinfo.gi."
                : "Binários presentes, mas gameinfo.gi sem 'Game csgo/addons/metamod' (atualizações da Valve repõem este ficheiro).";

        // 2. CounterStrikeSharp
        string cssDir = addonsDir is not null ? Path.Combine(addonsDir, "counterstrikesharp") : "";
        string cssDll = Path.Combine(cssDir, "bin", "win64", "counterstrikesharp.dll");
        bool cssInstalled = addonsDir is not null && File.Exists(cssDll);
        state.TryGetValue(FrameworkKind.CounterStrikeSharp, out var cssRec);
        string? cssVer = cssRec?.Version ?? (cssInstalled ? ReadDllVersion(cssDll) : null);
        FrameworkReleaseInfo? cssAvail = available is not null && available.TryGetValue(FrameworkKind.CounterStrikeSharp, out var csa) ? csa : null;

        bool cssWarn = (cssInstalled && !mmInstalled)
            || (cssAvail?.PluginApiVersion is int reqApi && (mmRec?.PluginApiVersion ?? mmAvail?.PluginApiVersion) is int mmApi && reqApi != mmApi);
        string cssMsg = !cssInstalled
            ? (mmInstalled ? "Pronto para instalar (Metamod presente)." : "Requer Metamod:Source instalado primeiro.")
            : !mmInstalled
                ? "Metamod:Source ausente; CounterStrikeSharp não carregará."
                : !gameInfoConfigured
                    ? "Metamod ausente em gameinfo.gi; CSS não carregará."
                    : "Instalado na base partilhada (plugins afetam todas as instâncias).";

        if (cssAvail?.PluginApiVersion is int rApi && mmAvail?.PluginApiVersion is int aApi && rApi != aApi)
            cssMsg += $" Aviso API Metamod: CSS espera {rApi}, Metamod disponível usa {aApi}.";

        // 3. CS2Fixes
        string fixesDir = addonsDir is not null ? Path.Combine(addonsDir, "cs2fixes") : "";
        string fixesDll = Path.Combine(fixesDir, "bin", "win64", "cs2fixes.dll");
        bool fixesInstalled = addonsDir is not null && (File.Exists(fixesDll) || Directory.Exists(fixesDir) && Directory.EnumerateFiles(fixesDir, "*.dll", SearchOption.AllDirectories).Any());
        state.TryGetValue(FrameworkKind.Cs2Fixes, out var fixesRec);
        string? fixesVer = fixesRec?.Version ?? (fixesInstalled ? ReadDllVersion(fixesDll) : null);
        FrameworkReleaseInfo? fixesAvail = available is not null && available.TryGetValue(FrameworkKind.Cs2Fixes, out var fxa) ? fxa : null;

        bool fixesWarn = fixesInstalled && !mmInstalled;
        string fixesMsg = !fixesInstalled
            ? (mmInstalled ? "Extensão opcional — compatibilidade com a build CS2 atual desconhecida até validação em servidor ativo." : "Requer Metamod:Source instalado.")
            : !mmInstalled
                ? "Metamod:Source ausente; CS2Fixes não carregará."
                : "Instalado na base partilhada (compatibilidade confirmada apenas após carga no servidor; cfg em addons/cs2fixes/cfg).";

        bool hasReport = serverStates is { Count: > 0 };
        var (mmLoadState, mmLoadDetail) = ResolveFrameworkServerState("metamod:source", mmInstalled, true, serverStates, hasReport);
        bool mmLoadedOrUnknown = mmLoadState != PluginServerLoadState.FailedToLoad && mmLoadState != PluginServerLoadState.ConfirmedNotLoaded;
        var (cssLoadState, cssLoadDetail) = ResolveFrameworkServerState("counterstrikesharp", cssInstalled, mmLoadedOrUnknown, serverStates, hasReport);
        var (fixesLoadState, fixesLoadDetail) = ResolveFrameworkServerState("cs2fixes", fixesInstalled, mmLoadedOrUnknown, serverStates, hasReport);

        return
        [
            new FrameworkStatus(
                FrameworkKind.MetamodSource, "Metamod:Source",
                $"https://github.com/{MetamodRepo}", MetamodRepo,
                mmInstalled, mmVer, mmAvail?.Version, mmRec?.PluginApiVersion, mmAvail?.PluginApiVersion,
                ["CS2 Base (game/csgo)"], gameInfoConfigured, mmInstalled && !gameInfoConfigured, mmMsg, mmDir,
                mmLoadState, mmLoadDetail),
            new FrameworkStatus(
                FrameworkKind.CounterStrikeSharp, "CounterStrikeSharp",
                $"https://github.com/{CssRepo}", CssRepo,
                cssInstalled, cssVer, cssAvail?.Version, cssRec?.PluginApiVersion, cssAvail?.PluginApiVersion,
                ["Metamod:Source 2.x", "Visual C++ Redistributable x64"], gameInfoConfigured, cssWarn, cssMsg, cssDir,
                cssLoadState, cssLoadDetail),
            new FrameworkStatus(
                FrameworkKind.Cs2Fixes, "CS2Fixes (Opcional)",
                $"https://github.com/{Cs2FixesRepo}", Cs2FixesRepo,
                fixesInstalled, fixesVer, fixesAvail?.Version, null, null,
                ["Metamod:Source 2.x"], gameInfoConfigured, fixesWarn, fixesMsg, fixesDir,
                fixesLoadState, fixesLoadDetail)
        ];
    }

    private static (PluginServerLoadState State, string Detail) ResolveFrameworkServerState(
        string key,
        bool isInstalled,
        bool mmLoadedOrUnknown,
        IReadOnlyDictionary<string, (PluginServerLoadState State, string Detail)>? serverStates,
        bool hasReport)
    {
        if (hasReport && serverStates is not null && serverStates.TryGetValue(key, out var reported))
        {
            if (!isInstalled && reported.State == PluginServerLoadState.FailedToLoad)
                return (PluginServerLoadState.ConfirmedNotLoaded, "Não instalado no disco nem carregado.");
            return reported;
        }

        if (!isInstalled)
            return (PluginServerLoadState.Unknown, "Não instalado no disco.");

        if (hasReport)
        {
            return mmLoadedOrUnknown
                ? (PluginServerLoadState.ConfirmedNotLoaded, "Presente no disco, mas não listado na resposta atual do servidor.")
                : (PluginServerLoadState.ConfirmedNotLoaded, "Não carregado no servidor (Metamod:Source ausente ou falhou ao carregar).");
        }

        return (PluginServerLoadState.Unknown, "Presença no disco não comprova carregamento; consulte um servidor em execução via RCON.");
    }

    public async Task<Dictionary<FrameworkKind, FrameworkReleaseInfo>> FetchLatestReleasesAsync(CancellationToken token = default)
    {
        var result = new Dictionary<FrameworkKind, FrameworkReleaseInfo>();

        var cssRelease = await GetJsonAsync($"https://api.github.com/repos/{CssRepo}/releases/latest", token);
        string cssTag = cssRelease.GetProperty("tag_name").GetString() ?? "";
        var cssAsset = FindWindowsAsset(cssRelease, CssRepo, name =>
            name.StartsWith("counterstrikesharp-with-runtime-windows-", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

        int? cssExpectedApi = null;
        try
        {
            var sub = await GetJsonAsync($"https://api.github.com/repos/{CssRepo}/contents/libraries/metamod-source?ref={Uri.EscapeDataString(cssTag)}", token);
            string? sha = sub.TryGetProperty("sha", out var sEl) ? sEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(sha))
                cssExpectedApi = await FetchMetamodPluginApiAsync(sha, token);
        }
        catch { }

        result[FrameworkKind.CounterStrikeSharp] = new FrameworkReleaseInfo(
            FrameworkKind.CounterStrikeSharp, cssTag, cssAsset.Name, cssAsset.Url, cssAsset.Sha256, cssExpectedApi,
            cssExpectedApi.HasValue ? $"Requer Metamod PLAPI {cssExpectedApi}" : "Release Windows with-runtime");

        var mmReleases = await GetJsonAsync($"https://api.github.com/repos/{MetamodRepo}/releases?per_page=15", token);
        foreach (var rel in mmReleases.EnumerateArray())
        {
            if (rel.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
            string mmTag = rel.GetProperty("tag_name").GetString() ?? "";
            if (!mmTag.StartsWith("2.", StringComparison.Ordinal)) continue;
            if (!TryFindWindowsAsset(rel, MetamodRepo, name =>
                    name.StartsWith("mmsource-2.", StringComparison.OrdinalIgnoreCase) && name.EndsWith("-windows.zip", StringComparison.OrdinalIgnoreCase),
                    out var mmAsset))
                continue;

            int? mmApi = null;
            try { mmApi = await FetchMetamodPluginApiAsync(mmTag, token); } catch { }
            result[FrameworkKind.MetamodSource] = new FrameworkReleaseInfo(
                FrameworkKind.MetamodSource, mmTag, mmAsset.Name, mmAsset.Url, mmAsset.Sha256, mmApi,
                mmApi.HasValue ? $"Metamod PLAPI {mmApi}" : "Build Windows 2.x");
            break;
        }

        try
        {
            var fxRelease = await GetJsonAsync($"https://api.github.com/repos/{Cs2FixesRepo}/releases/latest", token);
            string fxTag = fxRelease.GetProperty("tag_name").GetString() ?? "";
            if (TryFindWindowsAsset(fxRelease, Cs2FixesRepo, name =>
                    name.Contains("windows", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
                    out var fxAsset))
            {
                result[FrameworkKind.Cs2Fixes] = new FrameworkReleaseInfo(
                    FrameworkKind.Cs2Fixes, fxTag, fxAsset.Name, fxAsset.Url, fxAsset.Sha256, null, "Extensão Windows para Metamod");
            }
        }
        catch { }

        return result;
    }

    public async Task InstallOrUpdateAsync(
        Installation installation,
        FrameworkReleaseInfo release,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        if (!await operationGate.WaitAsync(0, token))
            throw new InvalidOperationException("Já existe uma operação de frameworks ou plugins em curso.");

        string display = release.Kind.ToString();
        string? staging = null;
        string? backupDir = null;
        try
        {
            installation.PrepareRoot();
            await using var maintenance = installation.AcquireMaintenance();
            ArchiveSecurity.EnsureNoReparsePoints(installation.BaseDirectory);

            if (release.Kind is FrameworkKind.CounterStrikeSharp or FrameworkKind.Cs2Fixes)
            {
                var current = await InspectAsync(installation, null, token);
                if (!current.First(f => f.Kind == FrameworkKind.MetamodSource).IsInstalled)
                    throw new InvalidOperationException($"Instale o Metamod:Source antes de instalar {display}.");
            }

            progress?.Report($"A transferir {display} {release.Version}…");
            byte[] zipBytes = await ArchiveSecurity.DownloadValidatedBytesAsync(http, release.DownloadUrl, release.Sha256, ArchiveSecurity.DefaultMaxDownloadBytes, token);

            staging = Path.Combine(installation.Root, "extensions-staging", Guid.NewGuid().ToString("N"));
            progress?.Report($"A verificar e extrair {release.AssetName}…");
            using (var ms = new MemoryStream(zipBytes))
                ArchiveSecurity.ExtractZipSafely(ms, staging, ArchiveSecurity.DefaultMaxExtractedBytes, ArchiveSecurity.DefaultMaxEntries, token);

            string stagedAddons = ResolveStagedAddonsRoot(staging, release.Kind);
            string csgoDir = Path.Combine(installation.BaseDirectory, "game", "csgo");
            string addonsDir = Path.Combine(csgoDir, "addons");
            Directory.CreateDirectory(addonsDir);

            backupDir = Path.Combine(installation.Root, "extensions-backups", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + release.Kind);
            CreateBackup(csgoDir, addonsDir, release.Kind, backupDir);

            try
            {
                progress?.Report($"A aplicar ficheiros de {display}…");
                ApplyFrameworkFiles(stagedAddons, addonsDir, release.Kind);
                if (release.Kind == FrameworkKind.MetamodSource)
                    EnsureGameInfoConfigured(Path.Combine(csgoDir, "gameinfo.gi"));

                var state = await LoadStateAsync(installation.Root, CancellationToken.None);
                state[release.Kind] = new InstalledFrameworkRecord(release.Version, release.PluginApiVersion, DateTimeOffset.UtcNow);
                await SaveStateAsync(installation.Root, state, CancellationToken.None);

                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    DateTimeOffset.UtcNow, "Instalação/Atualização", display, "Concluída",
                    $"{display} {release.Version} aplicado com verificação segura."), CancellationToken.None);
                progress?.Report($"{display} {release.Version} instalado.");
            }
            catch (Exception ex)
            {
                RestoreBackup(csgoDir, addonsDir, release.Kind, backupDir);
                string status = ex is OperationCanceledException ? "Cancelada" : "Revertida";
                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    DateTimeOffset.UtcNow, "Rollback", display, status,
                    $"Falha ao aplicar {display}: alterações revertidas a partir do backup ({ex.Message})."), CancellationToken.None);
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                DateTimeOffset.UtcNow, "Instalação/Atualização", display, "Cancelada",
                "Operação cancelada pelo utilizador antes da aplicação."), CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or HttpRequestException or UnauthorizedAccessException)
        {
            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                DateTimeOffset.UtcNow, "Instalação/Atualização", display, "Falha", ex.Message), CancellationToken.None);
            throw;
        }
        finally
        {
            if (staging is not null && Directory.Exists(staging))
                try { Directory.Delete(staging, true); } catch { }
            operationGate.Release();
        }
    }

    public async Task UninstallAsync(Installation installation, FrameworkKind kind, CancellationToken token = default)
    {
        if (!await operationGate.WaitAsync(0, token))
            throw new InvalidOperationException("Já existe uma operação de frameworks ou plugins em curso.");

        string display = kind.ToString();
        try
        {
            installation.PrepareRoot();
            await using var maintenance = installation.AcquireMaintenance();

            if (kind == FrameworkKind.MetamodSource)
            {
                var status = await InspectAsync(installation, null, token);
                if (status.Any(f => f.Kind != FrameworkKind.MetamodSource && f.IsInstalled))
                    throw new InvalidOperationException("Desinstale primeiro CounterStrikeSharp e CS2Fixes antes de remover o Metamod:Source.");
            }

            string csgoDir = Path.Combine(installation.BaseDirectory, "game", "csgo");
            string addonsDir = Path.Combine(csgoDir, "addons");
            string backupDir = Path.Combine(installation.Root, "extensions-backups", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss") + "-uninstall-" + kind);
            CreateBackup(csgoDir, addonsDir, kind, backupDir);

            switch (kind)
            {
                case FrameworkKind.MetamodSource:
                    TryDeleteDirectory(Path.Combine(addonsDir, "metamod"));
                    TryDeleteFile(Path.Combine(addonsDir, "metamod.vdf"));
                    TryDeleteFile(Path.Combine(addonsDir, "metamod_x64.vdf"));
                    RemoveGameInfoEntry(Path.Combine(csgoDir, "gameinfo.gi"));
                    break;
                case FrameworkKind.CounterStrikeSharp:
                    TryDeleteDirectory(Path.Combine(addonsDir, "counterstrikesharp"));
                    break;
                case FrameworkKind.Cs2Fixes:
                    TryDeleteDirectory(Path.Combine(addonsDir, "cs2fixes"));
                    TryDeleteFile(Path.Combine(addonsDir, "metamod", "cs2fixes.vdf"));
                    break;
            }

            var state = await LoadStateAsync(installation.Root, token);
            state.Remove(kind);
            await SaveStateAsync(installation.Root, state, token);

            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                DateTimeOffset.UtcNow, "Remoção", display, "Concluída",
                $"{display} removido com backup guardado em extensions-backups."), token);
        }
        finally
        {
            operationGate.Release();
        }
    }

    public static bool IsGameInfoConfigured(string gameInfoPath)
    {
        if (!File.Exists(gameInfoPath)) return false;
        try
        {
            string text = File.ReadAllText(gameInfoPath);
            return text.Contains("Game csgo/addons/metamod", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Game\tcsgo/addons/metamod", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
    }

    public static void EnsureGameInfoConfigured(string gameInfoPath)
    {
        if (!File.Exists(gameInfoPath)) return;
        ArchiveSecurity.EnsureNoReparsePoints(gameInfoPath);
        string backup = gameInfoPath + ".cs2v2-backup";
        if (!File.Exists(backup))
            File.Copy(gameInfoPath, backup, overwrite: false);

        string content = File.ReadAllText(gameInfoPath);
        if (IsGameInfoConfigured(gameInfoPath)) return;

        string updated;
        var match = LowViolenceLineRegex().Match(content);
        if (match.Success)
        {
            string indent = match.Groups[1].Value;
            updated = LowViolenceLineRegex().Replace(content, m => $"{m.Value}{Environment.NewLine}{indent}Game\tcsgo/addons/metamod", 1);
        }
        else
        {
            int idx = content.IndexOf("SearchPaths", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) throw new InvalidDataException("gameinfo.gi não contém secção SearchPaths.");
            int brace = content.IndexOf('{', idx);
            if (brace < 0) throw new InvalidDataException("Secção SearchPaths inválida em gameinfo.gi.");
            updated = content.Insert(brace + 1, $"{Environment.NewLine}\t\t\tGame\tcsgo/addons/metamod");
        }

        string tmp = gameInfoPath + ".tmp";
        File.WriteAllText(tmp, updated, new UTF8Encoding(false));
        File.Move(tmp, gameInfoPath, true);
    }

    public static void RemoveGameInfoEntry(string gameInfoPath)
    {
        if (!File.Exists(gameInfoPath)) return;
        string[] lines = File.ReadAllLines(gameInfoPath);
        var filtered = lines.Where(l => !l.Contains("csgo/addons/metamod", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (filtered.Length != lines.Length)
        {
            string tmp = gameInfoPath + ".tmp";
            File.WriteAllLines(tmp, filtered, new UTF8Encoding(false));
            File.Move(tmp, gameInfoPath, true);
        }
    }

    private static string ResolveStagedAddonsRoot(string staging, FrameworkKind kind)
    {
        string nested = Path.Combine(staging, "game", "csgo", "addons");
        string direct = Path.Combine(staging, "addons");
        string root = Directory.Exists(nested) ? nested : Directory.Exists(direct) ? direct : staging;

        string expectedFolder = kind switch
        {
            FrameworkKind.MetamodSource => "metamod",
            FrameworkKind.CounterStrikeSharp => "counterstrikesharp",
            FrameworkKind.Cs2Fixes => "cs2fixes",
            _ => ""
        };

        if (!Directory.Exists(Path.Combine(root, expectedFolder)))
            throw new InvalidDataException($"O pacote não contém a pasta esperada 'addons/{expectedFolder}'.");
        return root;
    }

    private static void ApplyFrameworkFiles(string stagedAddons, string targetAddons, FrameworkKind kind)
    {
        switch (kind)
        {
            case FrameworkKind.MetamodSource:
                ArchiveSecurity.CopyDirectorySafely(Path.Combine(stagedAddons, "metamod"), Path.Combine(targetAddons, "metamod"));
                foreach (string vdf in new[] { "metamod.vdf", "metamod_x64.vdf" })
                {
                    string src = Path.Combine(stagedAddons, vdf);
                    if (File.Exists(src)) File.Copy(src, Path.Combine(targetAddons, vdf), overwrite: true);
                }
                break;

            case FrameworkKind.CounterStrikeSharp:
                ArchiveSecurity.CopyDirectorySafely(Path.Combine(stagedAddons, "counterstrikesharp"), Path.Combine(targetAddons, "counterstrikesharp"));
                string metamodVdf = Path.Combine(stagedAddons, "metamod", "counterstrikesharp.vdf");
                if (File.Exists(metamodVdf))
                {
                    Directory.CreateDirectory(Path.Combine(targetAddons, "metamod"));
                    File.Copy(metamodVdf, Path.Combine(targetAddons, "metamod", "counterstrikesharp.vdf"), overwrite: true);
                }
                break;

            case FrameworkKind.Cs2Fixes:
                ArchiveSecurity.CopyDirectorySafely(Path.Combine(stagedAddons, "cs2fixes"), Path.Combine(targetAddons, "cs2fixes"));
                string fxVdf = Path.Combine(stagedAddons, "metamod", "cs2fixes.vdf");
                if (File.Exists(fxVdf))
                {
                    Directory.CreateDirectory(Path.Combine(targetAddons, "metamod"));
                    File.Copy(fxVdf, Path.Combine(targetAddons, "metamod", "cs2fixes.vdf"), overwrite: true);
                }
                break;
        }
    }

    private static void CreateBackup(string csgoDir, string addonsDir, FrameworkKind kind, string backupDir)
    {
        Directory.CreateDirectory(backupDir);
        string gameInfo = Path.Combine(csgoDir, "gameinfo.gi");
        if (kind == FrameworkKind.MetamodSource && File.Exists(gameInfo))
            File.Copy(gameInfo, Path.Combine(backupDir, "gameinfo.gi"), overwrite: true);

        string targetSub = kind switch
        {
            FrameworkKind.MetamodSource => "metamod",
            FrameworkKind.CounterStrikeSharp => "counterstrikesharp",
            FrameworkKind.Cs2Fixes => "cs2fixes",
            _ => ""
        };
        string srcDir = Path.Combine(addonsDir, targetSub);
        if (Directory.Exists(srcDir))
            ArchiveSecurity.CopyDirectorySafely(srcDir, Path.Combine(backupDir, targetSub));
    }

    private static void RestoreBackup(string csgoDir, string addonsDir, FrameworkKind kind, string backupDir)
    {
        try
        {
            if (!Directory.Exists(backupDir)) return;
            string backedGameInfo = Path.Combine(backupDir, "gameinfo.gi");
            if (kind == FrameworkKind.MetamodSource && File.Exists(backedGameInfo))
                File.Copy(backedGameInfo, Path.Combine(csgoDir, "gameinfo.gi"), overwrite: true);

            string targetSub = kind switch
            {
                FrameworkKind.MetamodSource => "metamod",
                FrameworkKind.CounterStrikeSharp => "counterstrikesharp",
                FrameworkKind.Cs2Fixes => "cs2fixes",
                _ => ""
            };
            string dstDir = Path.Combine(addonsDir, targetSub);
            string backedDir = Path.Combine(backupDir, targetSub);
            TryDeleteDirectory(dstDir);
            if (Directory.Exists(backedDir))
                ArchiveSecurity.CopyDirectorySafely(backedDir, dstDir);
        }
        catch { }
    }

    private async Task<int?> FetchMetamodPluginApiAsync(string gitRef, CancellationToken token)
    {
        var file = await GetJsonAsync($"https://api.github.com/repos/{MetamodRepo}/contents/core/ISmmPluginExt.h?ref={Uri.EscapeDataString(gitRef)}", token);
        string contentBase64 = file.GetProperty("content").GetString() ?? "";
        string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(contentBase64.Replace("\n", "")));
        var match = PluginApiRegex().Match(decoded);
        return match.Success && int.TryParse(match.Groups[1].Value, out int api) ? api : null;
    }

    private async Task<JsonElement> GetJsonAsync(string url, CancellationToken token)
    {
        ArchiveSecurity.ValidateOfficialHttpsUri(url);
        using var response = await http.GetAsync(url, token);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return doc.RootElement.Clone();
    }

    private static (string Name, string Url, string? Sha256) FindWindowsAsset(JsonElement release, string repo, Func<string, bool> predicate)
    {
        if (TryFindWindowsAsset(release, repo, predicate, out var asset))
            return asset;
        throw new InvalidDataException($"Pacote Windows compatível não encontrado no release de {repo}.");
    }

    private static bool TryFindWindowsAsset(JsonElement release, string repo, Func<string, bool> predicate, out (string Name, string Url, string? Sha256) result)
    {
        result = default;
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var asset in assets.EnumerateArray())
        {
            string name = asset.GetProperty("name").GetString() ?? "";
            if (!predicate(name)) continue;
            string url = asset.GetProperty("browser_download_url").GetString() ?? "";
            if (!url.StartsWith($"https://github.com/{repo}/releases/download/", StringComparison.OrdinalIgnoreCase))
                continue;
            string? sha = asset.TryGetProperty("digest", out var dEl) ? dEl.GetString() : null;
            result = (name, url, sha);
            return true;
        }
        return false;
    }

    private static string? ReadDllVersion(string dllPath)
    {
        if (!File.Exists(dllPath)) return null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(dllPath);
            return !string.IsNullOrWhiteSpace(info.ProductVersion) ? info.ProductVersion : info.FileVersion;
        }
        catch { return null; }
    }

    private static async Task<Dictionary<FrameworkKind, InstalledFrameworkRecord>> LoadStateAsync(string root, CancellationToken token)
    {
        string path = Path.Combine(root, "extensions-state.json");
        if (!File.Exists(path)) return new();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<FrameworkKind, InstalledFrameworkRecord>>(await File.ReadAllTextAsync(path, token)) ?? new();
        }
        catch { return new(); }
    }

    private static async Task SaveStateAsync(string root, Dictionary<FrameworkKind, InstalledFrameworkRecord> state, CancellationToken token)
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "extensions-state.json");
        string tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false), token);
        File.Move(tmp, path, true);
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
