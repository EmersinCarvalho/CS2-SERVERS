using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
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

    public const string VerificationStateFileName = "extensions-verification-state.json";

    private sealed record InstalledFrameworkRecord(string Version, int? PluginApiVersion, DateTimeOffset InstalledAtUtc);
    private sealed record CachedJsonResponse(string? ETag, string JsonBody);

    private readonly HttpClient http;
    private readonly ExtensionHistoryStore history;
    private readonly Func<bool>? systemDotNetRuntimeDetector;
    private readonly TimeProvider timeProvider;
    private readonly SemaphoreSlim operationGate = new(1, 1);
    private readonly ConcurrentDictionary<string, CachedJsonResponse> jsonCache = new(StringComparer.Ordinal);
    private sealed record CachedVerificationMap(DateTime LastWriteUtc, Dictionary<FrameworkKind, FrameworkVerificationRecord> Records);
    private readonly ConcurrentDictionary<string, CachedVerificationMap> verificationCache = new(StringComparer.OrdinalIgnoreCase);
    private long requestsSent;
    private long cacheHits304;
    private long rateLimitHits;

    public FrameworkManagerService(
        HttpClient? httpClient = null,
        ExtensionHistoryStore? historyStore = null,
        Func<bool>? systemDotNetRuntimeDetector = null,
        TimeProvider? timeProvider = null)
    {
        http = httpClient ?? CreateDefaultHttpClient();
        history = historyStore ?? new ExtensionHistoryStore();
        this.systemDotNetRuntimeDetector = systemDotNetRuntimeDetector;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public HttpCacheStats GetHttpStats() =>
        new(Interlocked.Read(ref requestsSent), Interlocked.Read(ref cacheHits304), Interlocked.Read(ref rateLimitHits));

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
        var storedChecks = installation is not null
            ? await LoadVerificationRecordsAsync(installation.Root, token)
            : new Dictionary<FrameworkKind, FrameworkVerificationRecord>();
        string normalizedRoot = installation is not null ? NormalizeRoot(installation.Root) : "";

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
        var mmCheck = ResolveEffectiveVerification(FrameworkKind.MetamodSource, normalizedRoot, mmInstalled, mmVer, mmAvail, storedChecks);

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
        var cssCheck = ResolveEffectiveVerification(FrameworkKind.CounterStrikeSharp, normalizedRoot, cssInstalled, cssVer, cssAvail, storedChecks);

        bool cssWarn = (cssInstalled && !mmInstalled)
            || (cssCheck.AvailablePluginApi is int reqApi && (mmRec?.PluginApiVersion ?? mmCheck.AvailablePluginApi) is int mmApi && reqApi != mmApi);
        string cssMsg = !cssInstalled
            ? (mmInstalled ? "Pronto para instalar (Metamod presente)." : "Requer Metamod:Source instalado primeiro.")
            : !mmInstalled
                ? "Metamod:Source ausente; CounterStrikeSharp não carregará."
                : !gameInfoConfigured
                    ? "Metamod ausente em gameinfo.gi; CSS não carregará."
                    : "Instalado na base partilhada (plugins afetam todas as instâncias).";

        if (cssCheck.AvailablePluginApi is int rApi && mmCheck.AvailablePluginApi is int aApi && rApi != aApi)
            cssMsg += $" Aviso API Metamod: CSS espera {rApi}, Metamod disponível usa {aApi}.";

        // 3. CS2Fixes
        string fixesDir = addonsDir is not null ? Path.Combine(addonsDir, "cs2fixes") : "";
        string fixesDll = Path.Combine(fixesDir, "bin", "win64", "cs2fixes.dll");
        bool fixesInstalled = addonsDir is not null && (File.Exists(fixesDll) || Directory.Exists(fixesDir) && Directory.EnumerateFiles(fixesDir, "*.dll", SearchOption.AllDirectories).Any());
        state.TryGetValue(FrameworkKind.Cs2Fixes, out var fixesRec);
        string? fixesVer = fixesRec?.Version ?? (fixesInstalled ? ReadDllVersion(fixesDll) : null);
        FrameworkReleaseInfo? fixesAvail = available is not null && available.TryGetValue(FrameworkKind.Cs2Fixes, out var fxa) ? fxa : null;
        var fixesCheck = ResolveEffectiveVerification(FrameworkKind.Cs2Fixes, normalizedRoot, fixesInstalled, fixesVer, fixesAvail, storedChecks);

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
                mmInstalled, mmVer, mmCheck.AvailableVersion, mmRec?.PluginApiVersion, mmCheck.AvailablePluginApi,
                ["CS2 Base (game/csgo)"], gameInfoConfigured, mmInstalled && !gameInfoConfigured, mmMsg, mmDir,
                mmLoadState, mmLoadDetail, mmCheck.CheckedAtUtc, mmCheck.Outcome, mmCheck.ErrorMessage),
            new FrameworkStatus(
                FrameworkKind.CounterStrikeSharp, "CounterStrikeSharp",
                $"https://github.com/{CssRepo}", CssRepo,
                cssInstalled, cssVer, cssCheck.AvailableVersion, cssRec?.PluginApiVersion, cssCheck.AvailablePluginApi,
                ["Metamod:Source 2.x", "Visual C++ Redistributable x64"], gameInfoConfigured, cssWarn, cssMsg, cssDir,
                cssLoadState, cssLoadDetail, cssCheck.CheckedAtUtc, cssCheck.Outcome, cssCheck.ErrorMessage),
            new FrameworkStatus(
                FrameworkKind.Cs2Fixes, "CS2Fixes (Opcional)",
                $"https://github.com/{Cs2FixesRepo}", Cs2FixesRepo,
                fixesInstalled, fixesVer, fixesCheck.AvailableVersion, null, null,
                ["Metamod:Source 2.x"], gameInfoConfigured, fixesWarn, fixesMsg, fixesDir,
                fixesLoadState, fixesLoadDetail, fixesCheck.CheckedAtUtc, fixesCheck.Outcome, fixesCheck.ErrorMessage)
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

    public async Task<Dictionary<FrameworkKind, FrameworkReleaseInfo>> CheckAndPersistReleasesAsync(
        Installation? installation,
        bool includePrereleases = false,
        CancellationToken token = default)
    {
        var result = new Dictionary<FrameworkKind, FrameworkReleaseInfo>();
        var currentStatuses = installation is not null
            ? (await InspectAsync(installation, available: null, serverStates: null, token).ConfigureAwait(false))
                .ToDictionary(s => s.Kind)
            : new Dictionary<FrameworkKind, FrameworkStatus>();
        string normalizedRoot = installation is not null ? NormalizeRoot(installation.Root) : "";
        var stored = installation is not null
            ? await LoadVerificationRecordsAsync(installation.Root, token).ConfigureAwait(false)
            : new Dictionary<FrameworkKind, FrameworkVerificationRecord>();
        var now = timeProvider.GetUtcNow();

        await CheckSingleFrameworkAsync(
            FrameworkKind.CounterStrikeSharp,
            () => FetchLatestCounterStrikeSharpAsync(installation, includePrereleases, token),
            result, currentStatuses, stored, normalizedRoot, now, token).ConfigureAwait(false);

        await CheckSingleFrameworkAsync(
            FrameworkKind.MetamodSource,
            () => FetchLatestMetamodAsync(token),
            result, currentStatuses, stored, normalizedRoot, now, token).ConfigureAwait(false);

        await CheckSingleFrameworkAsync(
            FrameworkKind.Cs2Fixes,
            () => FetchLatestCs2FixesAsync(includePrereleases, token),
            result, currentStatuses, stored, normalizedRoot, now, token).ConfigureAwait(false);

        if (installation is not null)
            await SaveVerificationRecordsAsync(installation.Root, stored, token).ConfigureAwait(false);

        return result;
    }

    public async Task<FrameworkReleaseInfo?> GetCachedReleaseAsync(
        Installation installation,
        FrameworkKind kind,
        CancellationToken token = default)
    {
        var stored = await LoadVerificationRecordsAsync(installation.Root, token).ConfigureAwait(false);
        if (!stored.TryGetValue(kind, out var rec) || rec.ReleaseInfo is null)
            return null;

        var statuses = await InspectAsync(installation, available: null, serverStates: null, token).ConfigureAwait(false);
        var current = statuses.FirstOrDefault(s => s.Kind == kind);
        if (current is null)
            return null;

        return IsVerificationRecordValid(rec, NormalizeRoot(installation.Root), current.IsInstalled, current.InstalledVersion)
            ? rec.ReleaseInfo
            : null;
    }

    public async Task InvalidateVerificationAsync(
        string installationRoot,
        FrameworkKind? kind = null,
        CancellationToken token = default)
    {
        string normalizedRoot = NormalizeRoot(installationRoot);
        var stored = await LoadVerificationRecordsAsync(normalizedRoot, token).ConfigureAwait(false);
        bool changed = false;
        if (kind is FrameworkKind k)
            changed = stored.Remove(k);
        else if (stored.Count > 0)
        {
            stored.Clear();
            changed = true;
        }

        if (changed)
            await SaveVerificationRecordsAsync(normalizedRoot, stored, token).ConfigureAwait(false);
    }

    public static bool IsVerificationRecordValid(
        FrameworkVerificationRecord record,
        string normalizedBaseRoot,
        bool isInstalled,
        string? installedVersion)
    {
        if (string.IsNullOrWhiteSpace(record.BaseRoot) ||
            !string.Equals(NormalizeRoot(record.BaseRoot), normalizedBaseRoot, StringComparison.OrdinalIgnoreCase))
            return false;

        if (record.WasInstalled != isInstalled)
            return false;

        if (isInstalled)
        {
            string storedVer = record.InstalledVersionAtCheck?.Trim() ?? "";
            string currentVer = installedVersion?.Trim() ?? "";
            if (!string.Equals(storedVer, currentVer, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private async Task CheckSingleFrameworkAsync(
        FrameworkKind kind,
        Func<Task<FrameworkReleaseInfo?>> fetcher,
        Dictionary<FrameworkKind, FrameworkReleaseInfo> outReleases,
        Dictionary<FrameworkKind, FrameworkStatus> currentStatuses,
        Dictionary<FrameworkKind, FrameworkVerificationRecord> stored,
        string normalizedRoot,
        DateTimeOffset now,
        CancellationToken token)
    {
        currentStatuses.TryGetValue(kind, out var status);
        bool installed = status?.IsInstalled ?? false;
        string? installedVer = status?.InstalledVersion;
        try
        {
            var rel = await fetcher().ConfigureAwait(false);
            if (rel is null)
            {
                stored[kind] = new FrameworkVerificationRecord(
                    kind, normalizedRoot, installed, installedVer,
                    AvailableVersion: null, AvailablePluginApi: null,
                    Outcome: ExtensionCheckOutcome.Failed,
                    CheckedAtUtc: now,
                    ErrorMessage: "Nenhum pacote Windows compatível encontrado na origem oficial.",
                    ReleaseInfo: null);
                return;
            }

            outReleases[kind] = rel;
            bool hasUpdate = installed
                && !string.IsNullOrWhiteSpace(installedVer)
                && !string.Equals(installedVer.Trim(), rel.Version.Trim(), StringComparison.OrdinalIgnoreCase);

            stored[kind] = new FrameworkVerificationRecord(
                kind, normalizedRoot, installed, installedVer,
                AvailableVersion: rel.Version,
                AvailablePluginApi: rel.PluginApiVersion,
                Outcome: hasUpdate ? ExtensionCheckOutcome.UpdateAvailable : ExtensionCheckOutcome.UpToDate,
                CheckedAtUtc: now,
                ErrorMessage: null,
                ReleaseInfo: rel);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or TaskCanceledException)
        {
            stored[kind] = new FrameworkVerificationRecord(
                kind, normalizedRoot, installed, installedVer,
                AvailableVersion: null, AvailablePluginApi: null,
                Outcome: ExtensionCheckOutcome.Failed,
                CheckedAtUtc: now,
                ErrorMessage: $"Falha ao verificar atualizações: {ex.Message}",
                ReleaseInfo: null);
        }
    }

    private async Task<FrameworkReleaseInfo?> FetchLatestCounterStrikeSharpAsync(
        Installation? installation,
        bool includePrereleases,
        CancellationToken token)
    {
        var preferredCssVariant = ResolvePreferredCssRuntimeVariant(installation);
        var cssRelease = await SelectGitHubReleaseAsync(CssRepo, includePrereleases, targetTag: null, token).ConfigureAwait(false);
        if (cssRelease is not { } cssRel)
            return null;

        string cssTag = cssRel.GetProperty("tag_name").GetString() ?? "";
        if (!TrySelectCssAsset(cssRel, preferredCssVariant, out var cssAsset, out var actualVariant))
            throw new InvalidDataException($"Pacote Windows compatível não encontrado no release de {CssRepo}.");

        int? cssExpectedApi = null;
        try
        {
            var sub = await GetJsonAsync($"https://api.github.com/repos/{CssRepo}/contents/libraries/metamod-source?ref={Uri.EscapeDataString(cssTag)}", token);
            string? sha = sub.TryGetProperty("sha", out var sEl) ? sEl.GetString() : null;
            if (!string.IsNullOrWhiteSpace(sha))
                cssExpectedApi = await FetchMetamodPluginApiAsync(sha, token);
        }
        catch { }

        string variantLabel = actualVariant == CssRuntimeVariant.WithoutRuntime ? "without-runtime" : "with-runtime";
        return new FrameworkReleaseInfo(
            FrameworkKind.CounterStrikeSharp, cssTag, cssAsset.Name, cssAsset.Url, cssAsset.Sha256, cssExpectedApi,
            cssExpectedApi.HasValue ? $"Requer Metamod PLAPI {cssExpectedApi} ({variantLabel})" : $"Release Windows {variantLabel}",
            actualVariant);
    }

    private async Task<FrameworkReleaseInfo?> FetchLatestMetamodAsync(CancellationToken token)
    {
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
            return new FrameworkReleaseInfo(
                FrameworkKind.MetamodSource, mmTag, mmAsset.Name, mmAsset.Url, mmAsset.Sha256, mmApi,
                mmApi.HasValue ? $"Metamod PLAPI {mmApi}" : "Build Windows 2.x");
        }
        return null;
    }

    private async Task<FrameworkReleaseInfo?> FetchLatestCs2FixesAsync(bool includePrereleases, CancellationToken token)
    {
        var fxRelease = await SelectGitHubReleaseAsync(Cs2FixesRepo, includePrereleases, targetTag: null, token).ConfigureAwait(false);
        if (fxRelease is not { } fxRel)
            return null;

        string fxTag = fxRel.GetProperty("tag_name").GetString() ?? "";
        if (!TryFindWindowsAsset(fxRel, Cs2FixesRepo, name =>
                name.Contains("windows", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
                out var fxAsset))
            return null;

        return new FrameworkReleaseInfo(
            FrameworkKind.Cs2Fixes, fxTag, fxAsset.Name, fxAsset.Url, fxAsset.Sha256, null, "Extensão Windows para Metamod");
    }

    public Task<Dictionary<FrameworkKind, FrameworkReleaseInfo>> FetchLatestReleasesAsync(CancellationToken token = default) =>
        FetchLatestReleasesAsync(installation: null, includePrereleases: false, token);

    public async Task<Dictionary<FrameworkKind, FrameworkReleaseInfo>> FetchLatestReleasesAsync(
        Installation? installation,
        bool includePrereleases = false,
        CancellationToken token = default)
    {
        var result = new Dictionary<FrameworkKind, FrameworkReleaseInfo>();
        if (await FetchLatestCounterStrikeSharpAsync(installation, includePrereleases, token).ConfigureAwait(false) is { } css)
            result[FrameworkKind.CounterStrikeSharp] = css;
        if (await FetchLatestMetamodAsync(token).ConfigureAwait(false) is { } mm)
            result[FrameworkKind.MetamodSource] = mm;
        try
        {
            if (await FetchLatestCs2FixesAsync(includePrereleases, token).ConfigureAwait(false) is { } fx)
                result[FrameworkKind.Cs2Fixes] = fx;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { }

        return result;
    }

    public async Task<FrameworkReleaseInfo?> FetchSpecificReleaseAsync(
        FrameworkKind kind,
        string versionTag,
        Installation? installation = null,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(versionTag))
            return null;

        string repo = kind switch
        {
            FrameworkKind.MetamodSource => MetamodRepo,
            FrameworkKind.CounterStrikeSharp => CssRepo,
            FrameworkKind.Cs2Fixes => Cs2FixesRepo,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        var rel = await SelectGitHubReleaseAsync(repo, includePrereleases: true, targetTag: versionTag.Trim(), token).ConfigureAwait(false);
        if (rel is not { } releaseEl)
            return null;

        string tag = releaseEl.GetProperty("tag_name").GetString() ?? versionTag.Trim();
        switch (kind)
        {
            case FrameworkKind.MetamodSource:
                if (!TryFindWindowsAsset(releaseEl, MetamodRepo, name =>
                        name.StartsWith("mmsource-2.", StringComparison.OrdinalIgnoreCase) && name.EndsWith("-windows.zip", StringComparison.OrdinalIgnoreCase),
                        out var mmAsset))
                    return null;
                int? mmApi = null;
                try { mmApi = await FetchMetamodPluginApiAsync(tag, token); } catch { }
                return new FrameworkReleaseInfo(kind, tag, mmAsset.Name, mmAsset.Url, mmAsset.Sha256, mmApi, mmApi.HasValue ? $"Metamod PLAPI {mmApi}" : "Release fixada");

            case FrameworkKind.CounterStrikeSharp:
                var pref = ResolvePreferredCssRuntimeVariant(installation);
                if (!TrySelectCssAsset(releaseEl, pref, out var cssAsset, out var actualVariant))
                    return null;
                int? cssApi = null;
                try
                {
                    var sub = await GetJsonAsync($"https://api.github.com/repos/{CssRepo}/contents/libraries/metamod-source?ref={Uri.EscapeDataString(tag)}", token);
                    string? sha = sub.TryGetProperty("sha", out var sEl) ? sEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(sha))
                        cssApi = await FetchMetamodPluginApiAsync(sha, token);
                }
                catch { }
                return new FrameworkReleaseInfo(kind, tag, cssAsset.Name, cssAsset.Url, cssAsset.Sha256, cssApi, "Release fixada", actualVariant);

            case FrameworkKind.Cs2Fixes:
                if (!TryFindWindowsAsset(releaseEl, Cs2FixesRepo, name =>
                        name.Contains("windows", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase),
                        out var fxAsset))
                    return null;
                return new FrameworkReleaseInfo(kind, tag, fxAsset.Name, fxAsset.Url, fxAsset.Sha256, null, "Release fixada");

            default:
                return null;
        }
    }

    public CssRuntimeVariant DetectCssRuntimeVariant(Installation? installation)
    {
        if (installation is null)
            return CssRuntimeVariant.Unknown;

        string cssDir = Path.Combine(installation.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp");
        if (!File.Exists(Path.Combine(cssDir, "bin", "win64", "counterstrikesharp.dll")))
            return CssRuntimeVariant.Unknown;

        string dotnetDir = Path.Combine(cssDir, "dotnet");
        bool hasBundledRuntime = Directory.Exists(Path.Combine(dotnetDir, "host", "fxr")) ||
                                 File.Exists(Path.Combine(dotnetDir, "dotnet.exe"));
        return hasBundledRuntime ? CssRuntimeVariant.WithRuntime : CssRuntimeVariant.WithoutRuntime;
    }

    public CssRuntimeVariant ResolvePreferredCssRuntimeVariant(Installation? installation)
    {
        var current = DetectCssRuntimeVariant(installation);
        if (current == CssRuntimeVariant.WithoutRuntime)
        {
            bool hostRuntimePresent = systemDotNetRuntimeDetector?.Invoke() ?? IsSystemDotNetRuntimePresent();
            return hostRuntimePresent ? CssRuntimeVariant.WithoutRuntime : CssRuntimeVariant.WithRuntime;
        }
        return CssRuntimeVariant.WithRuntime;
    }

    private static bool IsSystemDotNetRuntimePresent()
    {
        try
        {
            string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (!string.IsNullOrWhiteSpace(dotnetRoot) &&
                Directory.Exists(Path.Combine(dotnetRoot, "shared", "Microsoft.NETCore.App")))
                return true;
            string progFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "shared", "Microsoft.NETCore.App");
            return Directory.Exists(progFiles) && Directory.EnumerateDirectories(progFiles).Any();
        }
        catch { return false; }
    }

    private static bool TrySelectCssAsset(
        JsonElement release,
        CssRuntimeVariant preferredVariant,
        out (string Name, string Url, string? Sha256) asset,
        out CssRuntimeVariant selectedVariant)
    {
        if (preferredVariant == CssRuntimeVariant.WithoutRuntime &&
            TryFindWindowsAsset(release, CssRepo, name =>
                name.StartsWith("counterstrikesharp-windows-", StringComparison.OrdinalIgnoreCase) &&
                !name.Contains("with-runtime", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase), out asset))
        {
            selectedVariant = CssRuntimeVariant.WithoutRuntime;
            return true;
        }

        if (TryFindWindowsAsset(release, CssRepo, name =>
                name.StartsWith("counterstrikesharp-with-runtime-windows-", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase), out asset))
        {
            selectedVariant = CssRuntimeVariant.WithRuntime;
            return true;
        }

        selectedVariant = CssRuntimeVariant.Unknown;
        return false;
    }

    private async Task<JsonElement?> SelectGitHubReleaseAsync(
        string repo,
        bool includePrereleases,
        string? targetTag,
        CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(targetTag))
        {
            var list = await GetJsonAsync($"https://api.github.com/repos/{repo}/releases?per_page=30", token).ConfigureAwait(false);
            foreach (var rel in list.EnumerateArray())
            {
                if (rel.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
                string tag = rel.GetProperty("tag_name").GetString() ?? "";
                if (string.Equals(tag.TrimStart('v', 'V'), targetTag.TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase))
                    return rel.Clone();
            }
            return null;
        }

        if (!includePrereleases)
        {
            try
            {
                return await GetJsonAsync($"https://api.github.com/repos/{repo}/releases/latest", token).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // Fall back to releases list below.
            }
        }

        var releases = await GetJsonAsync($"https://api.github.com/repos/{repo}/releases?per_page=15", token).ConfigureAwait(false);
        foreach (var rel in releases.EnumerateArray())
        {
            if (rel.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
            if (!includePrereleases && rel.TryGetProperty("prerelease", out var p) && p.GetBoolean()) continue;
            return rel.Clone();
        }
        return null;
    }

    public Task InstallOrUpdateAsync(
        Installation installation,
        FrameworkReleaseInfo release,
        IProgress<string>? progress = null,
        CancellationToken token = default) =>
        InstallOrUpdateAsync(installation, release, progress, token, acquireMaintenanceLock: true);

    public async Task InstallOrUpdateAsync(
        Installation installation,
        FrameworkReleaseInfo release,
        IProgress<string>? progress,
        CancellationToken token,
        bool acquireMaintenanceLock)
    {
        if (!await operationGate.WaitAsync(0, token))
            throw new InvalidOperationException("Já existe uma operação de frameworks ou plugins em curso.");

        string display = release.Kind.ToString();
        string? staging = null;
        string? backupDir = null;
        try
        {
            installation.PrepareRoot();
            using var maintenance = acquireMaintenanceLock ? installation.AcquireMaintenance() : null;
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
                await InvalidateVerificationAsync(installation.Root, release.Kind, CancellationToken.None);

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
            await InvalidateVerificationAsync(installation.Root, kind, token);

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
                ApplyCssPreservingUserContent(Path.Combine(stagedAddons, "counterstrikesharp"), Path.Combine(targetAddons, "counterstrikesharp"));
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
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (jsonCache.TryGetValue(url, out var cached) && !string.IsNullOrWhiteSpace(cached.ETag))
            req.Headers.TryAddWithoutValidation("If-None-Match", cached.ETag);

        Interlocked.Increment(ref requestsSent);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(req, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new HttpRequestException($"Tempo limite excedido ao consultar {url}.");
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                Interlocked.Increment(ref cacheHits304);
                using var cachedDoc = JsonDocument.Parse(cached.JsonBody);
                return cachedDoc.RootElement.Clone();
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                (response.StatusCode == HttpStatusCode.Forbidden &&
                 response.Headers.TryGetValues("X-RateLimit-Remaining", out var rem) &&
                 rem.Any(v => v == "0")))
            {
                Interlocked.Increment(ref rateLimitHits);
                throw new HttpRequestException($"Limite de pedidos GitHub (rate limit) atingido ({(int)response.StatusCode}).", null, response.StatusCode);
            }

            response.EnsureSuccessStatusCode();
            string body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            string? etag = response.Headers.ETag?.ToString();
            if (string.IsNullOrWhiteSpace(etag) && response.Headers.TryGetValues("ETag", out var etagVals))
                etag = etagVals.FirstOrDefault();

            if (!string.IsNullOrWhiteSpace(etag))
                jsonCache[url] = new CachedJsonResponse(etag, body);

            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
    }

    public async Task<FrameworkSnapshotInfo> CreateVerifiableSnapshotAsync(
        Installation installation,
        FrameworkKind kind,
        CancellationToken token = default)
    {
        string csgoDir = Path.Combine(installation.BaseDirectory, "game", "csgo");
        string addonsDir = Path.Combine(csgoDir, "addons");
        string backupDir = Path.Combine(installation.Root, "extensions-backups", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmssfff") + "-verified-" + kind);
        CreateBackup(csgoDir, addonsDir, kind, backupDir);
        var state = await LoadStateAsync(installation.Root, token).ConfigureAwait(false);
        string stateFile = Path.Combine(installation.Root, "extensions-state.json");
        if (File.Exists(stateFile))
            File.Copy(stateFile, Path.Combine(backupDir, "extensions-state.json"), overwrite: true);

        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(backupDir))
        {
            foreach (string f in Directory.EnumerateFiles(backupDir, "*", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                string rel = Path.GetRelativePath(backupDir, f).Replace('\\', '/');
                if (rel.Equals("snapshot-manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
                await using var fs = File.OpenRead(f);
                byte[] digest = await SHA256.HashDataAsync(fs, token).ConfigureAwait(false);
                hashes[rel] = Convert.ToHexString(digest).ToLowerInvariant();
            }

            string manifestPath = Path.Combine(backupDir, "snapshot-manifest.json");
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(hashes, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false), token).ConfigureAwait(false);
        }

        return new FrameworkSnapshotInfo(kind, backupDir, csgoDir, addonsDir, hashes, DateTimeOffset.UtcNow);
    }

    public async Task<(bool Succeeded, string Summary)> RestoreVerifiableSnapshotAsync(
        Installation installation,
        FrameworkSnapshotInfo snapshot,
        CancellationToken token = default)
    {
        if (!Directory.Exists(snapshot.SnapshotDirectory))
            return (false, "Snapshot de framework inexistente no disco.");

        var expectedHashes = snapshot.FileHashesSha256;
        if (expectedHashes.Count == 0)
        {
            string manifestPath = Path.Combine(snapshot.SnapshotDirectory, "snapshot-manifest.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    expectedHashes = JsonSerializer.Deserialize<Dictionary<string, string>>(
                        await File.ReadAllTextAsync(manifestPath, token).ConfigureAwait(false)) ?? new();
                }
                catch { }
            }
        }

        // Verify SHA-256 of every snapshot file before mutating target addons
        foreach (var kv in expectedHashes)
        {
            string full = Path.Combine(snapshot.SnapshotDirectory, kv.Key.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(full))
                return (false, $"Ficheiro '{kv.Key}' ausente no snapshot de rollback.");
            await using var fs = File.OpenRead(full);
            byte[] actual = await SHA256.HashDataAsync(fs, token).ConfigureAwait(false);
            string hex = Convert.ToHexString(actual).ToLowerInvariant();
            if (!string.Equals(hex, kv.Value, StringComparison.OrdinalIgnoreCase))
                return (false, $"Integridade SHA-256 do snapshot falhou em '{kv.Key}'.");
        }

        RestoreBackup(snapshot.CsgoDirectory, snapshot.AddonsDirectory, snapshot.Kind, snapshot.SnapshotDirectory);
        string backedState = Path.Combine(snapshot.SnapshotDirectory, "extensions-state.json");
        string liveState = Path.Combine(installation.Root, "extensions-state.json");
        if (File.Exists(backedState))
            File.Copy(backedState, liveState, overwrite: true);
        await InvalidateVerificationAsync(installation.Root, snapshot.Kind, CancellationToken.None).ConfigureAwait(false);

        await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
            DateTimeOffset.UtcNow,
            "Rollback",
            snapshot.Kind.ToString(),
            "Revertida",
            $"Rollback verificado por SHA-256 ({expectedHashes.Count} ficheiros)."), CancellationToken.None).ConfigureAwait(false);

        return (true, $"Snapshot SHA-256 restaurado ({expectedHashes.Count} ficheiro(s)).");
    }

    private static void ApplyCssPreservingUserContent(string sourceCssDir, string targetCssDir)
    {
        bool existingCss = Directory.Exists(targetCssDir);
        Directory.CreateDirectory(targetCssDir);
        if (!existingCss)
        {
            ArchiveSecurity.CopyDirectorySafely(sourceCssDir, targetCssDir);
            return;
        }

        foreach (string dir in Directory.EnumerateDirectories(sourceCssDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceCssDir, dir);
            ArchiveSecurity.EnsureNoReparsePoints(dir);
            Directory.CreateDirectory(Path.Combine(targetCssDir, rel));
        }

        foreach (string file in Directory.EnumerateFiles(sourceCssDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceCssDir, file).Replace('\\', '/');
            string dest = Path.Combine(targetCssDir, rel.Replace('/', Path.DirectorySeparatorChar));
            ArchiveSecurity.EnsureNoReparsePoints(file);
            bool isProtectedUserArea =
                rel.StartsWith("plugins/", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith("configs/", StringComparison.OrdinalIgnoreCase);

            // Preserve user plugins & custom configs on upgrades; overwrite only missing defaults or core runtime/bin/api files.
            if (isProtectedUserArea && File.Exists(dest))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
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

    private static string NormalizeRoot(string root) =>
        Path.GetFullPath(root.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static (string? AvailableVersion, int? AvailablePluginApi, DateTimeOffset? CheckedAtUtc, ExtensionCheckOutcome Outcome, string? ErrorMessage)
        ResolveEffectiveVerification(
            FrameworkKind kind,
            string normalizedRoot,
            bool isInstalled,
            string? installedVersion,
            FrameworkReleaseInfo? explicitRelease,
            Dictionary<FrameworkKind, FrameworkVerificationRecord> storedChecks)
    {
        if (explicitRelease is not null)
        {
            bool hasUpdate = isInstalled
                && !string.IsNullOrWhiteSpace(installedVersion)
                && !string.Equals(installedVersion.Trim(), explicitRelease.Version.Trim(), StringComparison.OrdinalIgnoreCase);
            DateTimeOffset? ts = storedChecks.TryGetValue(kind, out var rec)
                && IsVerificationRecordValid(rec, normalizedRoot, isInstalled, installedVersion)
                ? rec.CheckedAtUtc
                : null;
            return (explicitRelease.Version, explicitRelease.PluginApiVersion, ts,
                hasUpdate ? ExtensionCheckOutcome.UpdateAvailable : ExtensionCheckOutcome.UpToDate, null);
        }

        if (storedChecks.TryGetValue(kind, out var saved)
            && IsVerificationRecordValid(saved, normalizedRoot, isInstalled, installedVersion))
        {
            if (saved.Outcome == ExtensionCheckOutcome.Failed)
                return (null, null, saved.CheckedAtUtc, ExtensionCheckOutcome.Failed, saved.ErrorMessage);

            bool hasUpdate = isInstalled
                && !string.IsNullOrWhiteSpace(installedVersion)
                && !string.IsNullOrWhiteSpace(saved.AvailableVersion)
                && !string.Equals(installedVersion.Trim(), saved.AvailableVersion.Trim(), StringComparison.OrdinalIgnoreCase);
            return (saved.AvailableVersion, saved.AvailablePluginApi, saved.CheckedAtUtc,
                hasUpdate ? ExtensionCheckOutcome.UpdateAvailable : ExtensionCheckOutcome.UpToDate, null);
        }

        return (null, null, null, ExtensionCheckOutcome.NotChecked, null);
    }

    public Task<Dictionary<FrameworkKind, FrameworkVerificationRecord>> GetVerificationRecordsAsync(
        string installationRoot,
        CancellationToken token = default) =>
        LoadVerificationRecordsAsync(installationRoot, token);

    private async Task<Dictionary<FrameworkKind, FrameworkVerificationRecord>> LoadVerificationRecordsAsync(string root, CancellationToken token)
    {
        string normalizedRoot = NormalizeRoot(root);
        string path = Path.Combine(normalizedRoot, VerificationStateFileName);
        if (!File.Exists(path))
        {
            verificationCache.TryRemove(normalizedRoot, out _);
            return new Dictionary<FrameworkKind, FrameworkVerificationRecord>();
        }

        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(path);
        if (verificationCache.TryGetValue(normalizedRoot, out var cached) && cached.LastWriteUtc == lastWriteUtc)
            return new Dictionary<FrameworkKind, FrameworkVerificationRecord>(cached.Records);

        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<FrameworkKind, FrameworkVerificationRecord>>(
                await File.ReadAllTextAsync(path, token).ConfigureAwait(false)) ?? new();
            verificationCache[normalizedRoot] = new CachedVerificationMap(lastWriteUtc, new Dictionary<FrameworkKind, FrameworkVerificationRecord>(loaded));
            return loaded;
        }
        catch
        {
            return new Dictionary<FrameworkKind, FrameworkVerificationRecord>();
        }
    }

    private async Task SaveVerificationRecordsAsync(string root, Dictionary<FrameworkKind, FrameworkVerificationRecord> records, CancellationToken token)
    {
        string normalizedRoot = NormalizeRoot(root);
        Directory.CreateDirectory(normalizedRoot);
        string path = Path.Combine(normalizedRoot, VerificationStateFileName);
        string tmp = path + ".tmp";
        await File.WriteAllTextAsync(
            tmp,
            JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false),
            token).ConfigureAwait(false);
        File.Move(tmp, path, true);
        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(path);
        verificationCache[normalizedRoot] = new CachedVerificationMap(lastWriteUtc, new Dictionary<FrameworkKind, FrameworkVerificationRecord>(records));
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
