using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Extensions;

public sealed partial class PluginManagerService
{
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
        string? SourceReference,
        string? GitHubRepository = null,
        string? OfficialRepoUrl = null,
        string? InstalledRelease = null,
        string? InternalDllVersion = null,
        string? LatestAvailableVersion = null,
        string? AssetUsed = null,
        string? PackageSha256 = null,
        DateTimeOffset? InstalledAtUtc = null,
        DateTimeOffset? UpdatedAtUtc = null,
        DateTimeOffset? LastCheckedUtc = null,
        PluginUpdatePolicy UpdatePolicy = PluginUpdatePolicy.Manual,
        bool IncludePrereleases = false,
        List<PluginVersionHistoryEntry>? VersionHistory = null,
        string? PinnedVersion = null,
        string? CheckedBaseRoot = null,
        string? CheckedInstalledVersion = null,
        ExtensionCheckOutcome CheckOutcome = ExtensionCheckOutcome.NotChecked,
        string? CheckErrorMessage = null,
        PluginScopeKind? Scope = null,
        string? TargetInstanceId = null,
        List<string>? TrackedGameDataFiles = null,
        List<string>? TrackedSharedDirectories = null);

    public static string BuildPluginId(string pluginName, PluginScopeKind scope, string? targetInstanceId)
    {
        string nameLower = pluginName.Trim().ToLowerInvariant();
        if (scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(targetInstanceId))
        {
            string safeInst = InstancePluginRuntimeMaterializer.SanitizeInstanceId(targetInstanceId).ToLowerInvariant();
            return $"css:{nameLower}@{safeInst}";
        }
        return $"css:{nameLower}";
    }

    public static string ResolveCanonicalCssRoot(Installation installation, PluginScopeKind scope, string? targetInstanceId) =>
        scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(targetInstanceId)
            ? InstancePluginRuntimeMaterializer.GetInstanceStoreRoot(installation.Root, targetInstanceId)
            : InstancePluginRuntimeMaterializer.GetSharedCssRoot(installation.BaseDirectory);

    public static string ResolveCanonicalPluginsDirectory(Installation installation, PluginScopeKind scope, string? targetInstanceId) =>
        Path.Combine(ResolveCanonicalCssRoot(installation, scope, targetInstanceId), "plugins");

    public static string ResolveCanonicalConfigDirectory(Installation installation, string pluginName, PluginScopeKind scope, string? targetInstanceId) =>
        Path.Combine(ResolveCanonicalCssRoot(installation, scope, targetInstanceId), "configs", "plugins", pluginName);

    public static string FormatScopeLabel(PluginScopeKind scope, string? targetInstanceId) => scope switch
    {
        PluginScopeKind.Global => "Global",
        PluginScopeKind.PerInstance when !string.IsNullOrWhiteSpace(targetInstanceId) => $"Instância: {targetInstanceId}",
        PluginScopeKind.PerInstance => "Por instância",
        _ => "Legado (por migrar)"
    };

    private static FileStream AcquireScopeMaintenanceLock(Installation installation, PluginScopeKind scope, string? targetInstanceId) =>
        scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(targetInstanceId)
            ? installation.AcquireInstanceMaintenance(targetInstanceId)
            : installation.AcquireMaintenance();

    private static string[] ResolveScopeAffectedInstances(PluginScopeKind scope, string? targetInstanceId) =>
        scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(targetInstanceId)
            ? [targetInstanceId]
            : [];

    public static PluginScopeImpactReport EvaluateScopeImpact(
        IReadOnlyList<FrameworkStatus> frameworks,
        PluginScopeKind targetScope,
        IReadOnlyList<string> affectedInstanceIds,
        IReadOnlyList<string> allInstanceIds,
        IReadOnlyList<string> activeInstanceIds,
        string? requiredCssApiVersion = null)
    {
        var deps = EvaluateDependencies(frameworks, requiredCssApiVersion);
        bool requiresShared = targetScope is PluginScopeKind.Global or PluginScopeKind.LegacyShared;
        var effectiveAffected = requiresShared
            ? allInstanceIds.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray()
            : affectedInstanceIds.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();

        var activeSet = new HashSet<string>(activeInstanceIds, StringComparer.OrdinalIgnoreCase);
        var needRestart = effectiveAffected.Where(activeSet.Contains).ToArray();
        var unaffectedActive = activeInstanceIds
            .Where(id => !effectiveAffected.Contains(id, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string summary;
        if (!deps.AllSatisfied)
            summary = deps.SummaryText;
        else if (needRestart.Length > 0)
            summary = $"Requer reinício de: {string.Join(", ", needRestart)}." +
                      (unaffectedActive.Length > 0 ? $" Sem impacto em: {string.Join(", ", unaffectedActive)}." : "");
        else if (effectiveAffected.Length == 0 && requiresShared)
            summary = "Âmbito global na base partilhada. Nenhuma instância ativa afetada neste momento.";
        else if (effectiveAffected.Length == 0)
            summary = "Nenhuma alteração pendente nas instâncias afetadas.";
        else
            summary = $"Âmbito afeta {string.Join(", ", effectiveAffected)}. Nenhum servidor afetado está ativo.";

        return new PluginScopeImpactReport(
            deps,
            targetScope,
            effectiveAffected,
            needRestart,
            unaffectedActive,
            requiresShared,
            summary);
    }

    private readonly HttpClient http;
    private readonly ExtensionHistoryStore history;
    private readonly TimeProvider timeProvider;
    private readonly SemaphoreSlim gate = new(1, 1);

    public GitHubPluginInspector Inspector { get; }

    public PluginManagerService(
        HttpClient? httpClient = null,
        ExtensionHistoryStore? historyStore = null,
        TimeProvider? timeProvider = null)
    {
        http = httpClient ?? FrameworkManagerService.CreateDefaultHttpClient();
        history = historyStore ?? new ExtensionHistoryStore();
        this.timeProvider = timeProvider ?? TimeProvider.System;
        Inspector = new GitHubPluginInspector(http, this.timeProvider);
    }

    public Task<PluginInspectionResult> InspectSourceAsync(
        string rawInput,
        bool includePrereleases = false,
        CancellationToken token = default) =>
        Inspector.InspectAsync(rawInput, includePrereleases, token);

    public static PluginDependencyReport EvaluateDependencies(
        IReadOnlyList<FrameworkStatus> frameworks,
        string? requiredCssApiVersion = null)
    {
        var mm = frameworks.FirstOrDefault(f => f.Kind == FrameworkKind.MetamodSource);
        var css = frameworks.FirstOrDefault(f => f.Kind == FrameworkKind.CounterStrikeSharp);

        bool mmInstalled = mm is not null && mm.IsInstalled;
        bool gameInfoConfigured = mm is not null && mm.GameInfoConfigured;
        bool cssInstalled = css is not null && css.IsInstalled;

        var missing = new List<string>();
        var actions = new List<string>();

        if (!mmInstalled)
        {
            missing.Add("Metamod:Source não instalado");
            actions.Add("Instalar Metamod:Source");
        }
        else if (!gameInfoConfigured)
        {
            missing.Add("gameinfo.gi sem registo do Metamod ('Game csgo/addons/metamod')");
            actions.Add("Reparar gameinfo.gi");
        }

        if (!cssInstalled)
        {
            missing.Add("CounterStrikeSharp não instalado");
            actions.Add("Instalar CounterStrikeSharp");
        }

        return new PluginDependencyReport(
            missing.Count == 0,
            mmInstalled,
            gameInfoConfigured,
            cssInstalled,
            css?.InstalledVersion,
            requiredCssApiVersion,
            missing,
            actions);
    }

    public async Task<IReadOnlyList<InstalledPluginInfo>> ScanPluginsAsync(
        Installation? installation,
        IReadOnlyList<FrameworkStatus> frameworks,
        IReadOnlyList<string>? metaListLines = null,
        IReadOnlyList<string>? cssPluginsLines = null,
        CancellationToken token = default,
        string? rconInstanceId = null)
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
            ScanCssFolder(installation, cssPluginsDir, enabled: true, mmReady, cssReady, stored, serverStates, results, defaultScope: PluginScopeKind.LegacyShared, targetInstanceId: null, rconInstanceId: rconInstanceId);
            string disabledDir = Path.Combine(cssPluginsDir, "disabled");
            if (Directory.Exists(disabledDir))
                ScanCssFolder(installation, disabledDir, enabled: false, mmReady, cssReady, stored, serverStates, results, defaultScope: PluginScopeKind.LegacyShared, targetInstanceId: null, rconInstanceId: rconInstanceId);
        }

        // Scan per-instance independent plugin stores
        string instancesRoot = Path.Combine(installation.Root, "instances");
        if (Directory.Exists(instancesRoot))
        {
            foreach (string instDir in Directory.EnumerateDirectories(instancesRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                string instId = Path.GetFileName(instDir);
                string instPluginsDir = Path.Combine(instDir, "plugins-store", "plugins");
                if (!Directory.Exists(instPluginsDir)) continue;

                ScanCssFolder(installation, instPluginsDir, enabled: true, mmReady, cssReady, stored, serverStates, results, defaultScope: PluginScopeKind.PerInstance, targetInstanceId: instId, rconInstanceId: rconInstanceId);
                string instDisabledDir = Path.Combine(instPluginsDir, "disabled");
                if (Directory.Exists(instDisabledDir))
                    ScanCssFolder(installation, instDisabledDir, enabled: false, mmReady, cssReady, stored, serverStates, results, defaultScope: PluginScopeKind.PerInstance, targetInstanceId: instId, rconInstanceId: rconInstanceId);
            }
        }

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
                loadDetail,
                fixes.Repository,
                fixes.OfficialUrl,
                fixes.InstalledVersion,
                fixes.InstalledVersion,
                fixes.AvailableVersion,
                Scope: PluginScopeKind.Global));
        }

        return results
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Scope)
            .ThenBy(p => p.TargetInstanceId ?? "", StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task<InstalledPluginInfo> ImportFromZipAsync(
        Installation installation,
        string zipFilePath,
        PluginSourceKind sourceKind = PluginSourceKind.LocalZip,
        string? sourceReference = null,
        CancellationToken token = default)
    {
        var list = await ImportFromZipForScopeAsync(installation, zipFilePath, PluginScopeSelection.Global, sourceKind, sourceReference, token);
        return list[0];
    }

    public async Task<IReadOnlyList<InstalledPluginInfo>> ImportFromZipForScopeAsync(
        Installation installation,
        string zipFilePath,
        PluginScopeSelection scopeSelection,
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
        return await InstallFromZipBytesForScopeAsync(
            installation,
            bytes,
            scopeSelection,
            sourceKind,
            sourceReference ?? Path.GetFileName(zipFilePath),
            token,
            assetName: Path.GetFileName(zipFilePath));
    }

    public async Task<InstalledPluginInfo> ImportFromGitHubReleaseAsync(
        Installation installation,
        string repositoryOrUrl,
        CancellationToken token = default)
    {
        var inspection = await InspectSourceAsync(repositoryOrUrl, includePrereleases: false, token);
        if (!inspection.Source.IsValid)
            throw new ArgumentException(inspection.CompatibilityReason);

        if (inspection.Source.InputKind == PluginInputKind.LocalZip && inspection.Source.LocalFilePath is not null)
            return await ImportFromZipAsync(installation, inspection.Source.LocalFilePath, PluginSourceKind.LocalZip, null, token);

        return await InstallFromInspectionAsync(installation, inspection, inspection.SelectedRelease, inspection.SelectedAsset, token: token);
    }

    public async Task<InstalledPluginInfo> InstallFromInspectionAsync(
        Installation installation,
        PluginInspectionResult inspection,
        GitHubReleaseSummary? releaseOverride = null,
        GitHubReleaseAssetInfo? assetOverride = null,
        PluginUpdatePolicy updatePolicy = PluginUpdatePolicy.Manual,
        bool includePrereleases = false,
        CancellationToken token = default)
    {
        var list = await InstallFromInspectionForScopeAsync(
            installation,
            inspection,
            PluginScopeSelection.Global,
            releaseOverride,
            assetOverride,
            updatePolicy,
            includePrereleases,
            token);
        return list[0];
    }

    public async Task<IReadOnlyList<InstalledPluginInfo>> InstallFromInspectionForScopeAsync(
        Installation installation,
        PluginInspectionResult inspection,
        PluginScopeSelection scopeSelection,
        GitHubReleaseSummary? releaseOverride = null,
        GitHubReleaseAssetInfo? assetOverride = null,
        PluginUpdatePolicy updatePolicy = PluginUpdatePolicy.Manual,
        bool includePrereleases = false,
        CancellationToken token = default)
    {
        if (inspection.Source.InputKind == PluginInputKind.LocalZip && inspection.Source.LocalFilePath is not null)
            return await ImportFromZipForScopeAsync(installation, inspection.Source.LocalFilePath, scopeSelection, PluginSourceKind.LocalZip, null, token);

        if (!inspection.IsCompatible)
            throw new InvalidDataException(inspection.CompatibilityReason);

        var release = releaseOverride ?? inspection.SelectedRelease
            ?? throw new InvalidDataException(inspection.CompatibilityReason);
        var asset = assetOverride ?? release.PreferredAsset ?? inspection.SelectedAsset
            ?? throw new InvalidDataException($"A release {release.TagName} não contém nenhum pacote ZIP compatível.");

        byte[] zipBytes = await ArchiveSecurity.DownloadValidatedBytesAsync(
            http,
            asset.DownloadUrl,
            asset.Sha256Digest,
            ArchiveSecurity.DefaultMaxDownloadBytes,
            token);

        string? repo = inspection.Source.GitHubRepository;
        string relVersion = PluginSourceResolver.NormalizeDisplayVersion(release.TagName);
        string srcRef = repo is not null
            ? $"{repo}@{release.TagName} ({asset.Name})"
            : $"{asset.DownloadUrl} ({asset.Name})";

        return await InstallFromZipBytesForScopeAsync(
            installation,
            zipBytes,
            scopeSelection,
            repo is not null || inspection.Source.InputKind is PluginInputKind.GitHubRepository or PluginInputKind.GitHubReleaseTag or PluginInputKind.GitHubAssetZip
                ? PluginSourceKind.GitHubRelease
                : PluginSourceKind.SharedBase,
            srcRef,
            token,
            versionOverride: relVersion,
            gitHubRepo: repo,
            officialRepoUrl: inspection.OfficialRepositoryUrl ?? (repo is not null ? $"https://github.com/{repo}" : null),
            installedRelease: relVersion,
            latestAvailableVersion: inspection.SelectedRelease?.NormalizedVersion ?? relVersion,
            assetName: asset.Name,
            authorOverride: inspection.Author,
            descriptionOverride: inspection.Description,
            updatePolicy: updatePolicy,
            includePrereleases: includePrereleases);
    }

    public async Task<InstalledPluginInfo> CheckPluginUpdateAsync(
        Installation installation,
        InstalledPluginInfo plugin,
        IReadOnlyList<FrameworkStatus> frameworks,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(plugin.GitHubRepository))
            throw new InvalidOperationException($"O plugin '{plugin.Name}' não tem repositório GitHub associado.");

        string normalizedRoot = Path.GetFullPath(installation.Root.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        PluginInspectionResult inspection;
        try
        {
            inspection = await Inspector.InspectAsync(plugin.GitHubRepository, plugin.IncludePrereleases, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or System.Text.Json.JsonException or TaskCanceledException)
        {
            DateTimeOffset failTime = timeProvider.GetUtcNow();
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                var stored = await LoadMetadataAsync(installation.Root, CancellationToken.None);
                stored.TryGetValue(plugin.Id, out var existing);
                stored[plugin.Id] = (existing ?? CreateStoredFromPlugin(plugin)) with
                {
                    LatestAvailableVersion = null,
                    LastCheckedUtc = failTime,
                    CheckedBaseRoot = normalizedRoot,
                    CheckedInstalledVersion = plugin.DisplayVersion,
                    CheckOutcome = ExtensionCheckOutcome.Failed,
                    CheckErrorMessage = $"Falha ao verificar atualizações: {ex.Message}"
                };
                await SaveMetadataAsync(installation.Root, stored, CancellationToken.None);
                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    failTime, "Verificação", plugin.Name, "Falha", ex.Message,
                    ScopeLabel: FormatScopeLabel(plugin.Scope, plugin.TargetInstanceId),
                    AffectedInstanceIds: ResolveScopeAffectedInstances(plugin.Scope, plugin.TargetInstanceId)), CancellationToken.None);
            }
            finally
            {
                gate.Release();
            }
            throw;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();

        await gate.WaitAsync(token);
        try
        {
            var stored = await LoadMetadataAsync(installation.Root, token);
            stored.TryGetValue(plugin.Id, out var existing);
            string? latest = inspection.SelectedRelease?.NormalizedVersion;
            bool hasUpdate = latest is not null
                && PluginSourceResolver.TryCompareVersionsSafely(latest, plugin.DisplayVersion, out int cmp)
                && cmp > 0;
            ExtensionCheckOutcome outcome = latest is null
                ? ExtensionCheckOutcome.Failed
                : (hasUpdate ? ExtensionCheckOutcome.UpdateAvailable : ExtensionCheckOutcome.UpToDate);
            string? errorMsg = latest is null ? $"Sem release compatível detetada em {plugin.GitHubRepository}." : null;

            var updated = (existing ?? CreateStoredFromPlugin(plugin)) with
            {
                GitHubRepository = plugin.GitHubRepository,
                OfficialRepoUrl = inspection.OfficialRepositoryUrl ?? plugin.OfficialRepoUrl ?? $"https://github.com/{plugin.GitHubRepository}",
                LatestAvailableVersion = latest,
                LastCheckedUtc = now,
                CheckedBaseRoot = normalizedRoot,
                CheckedInstalledVersion = plugin.DisplayVersion,
                CheckOutcome = outcome,
                CheckErrorMessage = errorMsg,
                Author = string.IsNullOrWhiteSpace(existing?.Author) || existing.Author == "Desconhecido"
                    ? (inspection.Author ?? plugin.Author)
                    : existing.Author,
                Description = string.IsNullOrWhiteSpace(existing?.Description) || existing.Description == "Sem descrição."
                    ? (inspection.Description ?? plugin.Description)
                    : existing.Description
            };

            stored[plugin.Id] = updated;
            await SaveMetadataAsync(installation.Root, stored, token);

            string statusMsg = latest is null
                ? errorMsg!
                : hasUpdate
                    ? $"Nova versão disponível para {plugin.Name}: {latest} (atual: {plugin.DisplayVersion})."
                    : $"{plugin.Name} está atualizado ({plugin.DisplayVersion}).";

            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                now, "Verificação", plugin.Name, latest is null ? "Falha" : "Concluída", statusMsg,
                ScopeLabel: FormatScopeLabel(plugin.Scope, plugin.TargetInstanceId),
                AffectedInstanceIds: ResolveScopeAffectedInstances(plugin.Scope, plugin.TargetInstanceId)), token);
        }
        finally
        {
            gate.Release();
        }

        var refreshed = await ScanPluginsAsync(installation, frameworks, token: token);
        return refreshed.First(p => p.Id.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<InstalledPluginInfo> UpdatePluginAsync(
        Installation installation,
        InstalledPluginInfo plugin,
        IReadOnlyList<FrameworkStatus> frameworks,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(plugin.GitHubRepository))
            throw new InvalidOperationException($"Associe primeiro um repositório GitHub a '{plugin.Name}'.");
        if (plugin.UpdatePolicy == PluginUpdatePolicy.Pinned)
            throw new InvalidOperationException($"O plugin '{plugin.Name}' está definido como versão fixa.");

        var inspection = await Inspector.InspectAsync(plugin.GitHubRepository, plugin.IncludePrereleases, token);
        if (!inspection.IsCompatible || inspection.SelectedRelease is null || inspection.SelectedAsset is null)
            throw new InvalidDataException(inspection.CompatibilityReason);

        var scopeSelection = plugin.Scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(plugin.TargetInstanceId)
            ? PluginScopeSelection.ForInstances([plugin.TargetInstanceId])
            : new PluginScopeSelection(plugin.Scope == PluginScopeKind.LegacyShared ? PluginScopeKind.LegacyShared : PluginScopeKind.Global, []);

        var installedList = await InstallFromInspectionForScopeAsync(
            installation,
            inspection,
            scopeSelection,
            inspection.SelectedRelease,
            inspection.SelectedAsset,
            plugin.UpdatePolicy,
            plugin.IncludePrereleases,
            token);
        var installed = installedList[0];

        // Preserve disabled status if user had disabled the plugin prior to update
        if (!plugin.IsEnabled && installed.IsEnabled)
        {
            await SetPluginEnabledAsync(installation, installed, enable: false, token);
            var refreshed = await ScanPluginsAsync(installation, frameworks, token: token);
            return refreshed.First(p => p.Id.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase));
        }

        return installed;
    }

    public async Task<InstalledPluginInfo> AssociateRepositoryAsync(
        Installation installation,
        InstalledPluginInfo plugin,
        string repositoryInput,
        IReadOnlyList<FrameworkStatus> frameworks,
        CancellationToken token = default)
    {
        var parsed = PluginSourceResolver.Parse(repositoryInput);
        if (!parsed.IsValid || string.IsNullOrWhiteSpace(parsed.GitHubRepository))
            throw new ArgumentException(parsed.ErrorMessage ?? "Indique um repositório GitHub válido ('autor/repositorio' ou URL GitHub).");

        var inspection = await Inspector.InspectAsync(parsed.GitHubRepository, plugin.IncludePrereleases, token);
        DateTimeOffset now = timeProvider.GetUtcNow();

        await gate.WaitAsync(token);
        try
        {
            var stored = await LoadMetadataAsync(installation.Root, token);
            stored.TryGetValue(plugin.Id, out var existing);
            var baseRec = existing ?? CreateStoredFromPlugin(plugin);

            string normalizedRoot = Path.GetFullPath(installation.Root.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? assocLatest = inspection.SelectedRelease?.NormalizedVersion;
            bool assocHasUpdate = assocLatest is not null
                && PluginSourceResolver.TryCompareVersionsSafely(assocLatest, plugin.DisplayVersion, out int cmp)
                && cmp > 0;
            stored[plugin.Id] = baseRec with
            {
                GitHubRepository = parsed.GitHubRepository,
                OfficialRepoUrl = inspection.OfficialRepositoryUrl ?? $"https://github.com/{parsed.GitHubRepository}",
                LatestAvailableVersion = assocLatest ?? baseRec.LatestAvailableVersion,
                LastCheckedUtc = now,
                CheckedBaseRoot = normalizedRoot,
                CheckedInstalledVersion = plugin.DisplayVersion,
                CheckOutcome = assocLatest is null ? ExtensionCheckOutcome.NotChecked : (assocHasUpdate ? ExtensionCheckOutcome.UpdateAvailable : ExtensionCheckOutcome.UpToDate),
                CheckErrorMessage = null,
                SourceKind = PluginSourceKind.GitHubRelease,
                SourceReference = baseRec.SourceReference ?? $"{parsed.GitHubRepository}@{plugin.DisplayVersion}"
            };

            await SaveMetadataAsync(installation.Root, stored, token);
            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                now, "Associação GitHub", plugin.Name, "Concluída",
                $"Repositório '{parsed.GitHubRepository}' associado manualmente a {plugin.Name}.",
                ScopeLabel: FormatScopeLabel(plugin.Scope, plugin.TargetInstanceId),
                AffectedInstanceIds: ResolveScopeAffectedInstances(plugin.Scope, plugin.TargetInstanceId)), token);
        }
        finally
        {
            gate.Release();
        }

        var refreshed = await ScanPluginsAsync(installation, frameworks, token: token);
        return refreshed.First(p => p.Id.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase));
    }

    public Task SetPluginUpdateSettingsAsync(
        Installation installation,
        InstalledPluginInfo plugin,
        PluginUpdatePolicy policy,
        bool includePrereleases,
        CancellationToken token = default) =>
        SetPluginUpdateSettingsAsync(installation, plugin, policy, includePrereleases, null, token);

    public async Task SetPluginUpdateSettingsAsync(
        Installation installation,
        InstalledPluginInfo plugin,
        PluginUpdatePolicy policy,
        bool includePrereleases,
        string? pinnedVersion,
        CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            var stored = await LoadMetadataAsync(installation.Root, token);
            stored.TryGetValue(plugin.Id, out var existing);
            var baseRec = existing ?? CreateStoredFromPlugin(plugin);

            string? resolvedPin = policy == PluginUpdatePolicy.Pinned
                ? (!string.IsNullOrWhiteSpace(pinnedVersion)
                    ? PluginSourceResolver.NormalizeDisplayVersion(pinnedVersion)
                    : (baseRec.PinnedVersion ?? plugin.DisplayVersion))
                : null;

            bool prereleaseChanged = baseRec.IncludePrereleases != includePrereleases;
            stored[plugin.Id] = baseRec with
            {
                UpdatePolicy = policy,
                IncludePrereleases = includePrereleases,
                PinnedVersion = resolvedPin,
                LatestAvailableVersion = prereleaseChanged ? null : baseRec.LatestAvailableVersion,
                LastCheckedUtc = prereleaseChanged ? null : baseRec.LastCheckedUtc,
                CheckedBaseRoot = prereleaseChanged ? null : baseRec.CheckedBaseRoot,
                CheckedInstalledVersion = prereleaseChanged ? null : baseRec.CheckedInstalledVersion,
                CheckOutcome = prereleaseChanged ? ExtensionCheckOutcome.NotChecked : baseRec.CheckOutcome,
                CheckErrorMessage = prereleaseChanged ? null : baseRec.CheckErrorMessage
            };

            await SaveMetadataAsync(installation.Root, stored, token);
            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                timeProvider.GetUtcNow(), "Política de atualização", plugin.Name, "Concluída",
                $"{plugin.Name}: política '{policy}'{(resolvedPin is not null ? $" (v{resolvedPin})" : "")}, pré-releases={(includePrereleases ? "sim" : "não")}.",
                ScopeLabel: FormatScopeLabel(plugin.Scope, plugin.TargetInstanceId),
                AffectedInstanceIds: ResolveScopeAffectedInstances(plugin.Scope, plugin.TargetInstanceId)), token);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<InstalledPluginInfo> RestorePreviousVersionAsync(
        Installation installation,
        InstalledPluginInfo plugin,
        PluginVersionHistoryEntry targetVersion,
        IReadOnlyList<FrameworkStatus> frameworks,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(targetVersion.BackupDirectory) || !Directory.Exists(targetVersion.BackupDirectory))
            throw new DirectoryNotFoundException($"Backup da versão '{targetVersion.ReleaseVersion}' não encontrado no disco.");

        ArchiveSecurity.EnsureNoReparsePoints(targetVersion.BackupDirectory);
        string backupsRoot = Path.GetFullPath(Path.Combine(installation.Root, "extensions-backups")) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(targetVersion.BackupDirectory).StartsWith(backupsRoot, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Diretório de backup fora da área segura V2.");

        await gate.WaitAsync(token);
        try
        {
            installation.PrepareRoot();
            await using var maintenance = AcquireScopeMaintenanceLock(installation, plugin.Scope, plugin.TargetInstanceId);
            ArchiveSecurity.EnsureNoReparsePoints(installation.BaseDirectory);

            string pluginsRoot = ResolveCanonicalPluginsDirectory(installation, plugin.Scope, plugin.TargetInstanceId);
            string destDir = plugin.IsEnabled
                ? Path.Combine(pluginsRoot, plugin.Name)
                : Path.Combine(pluginsRoot, "disabled", plugin.Name);

            string? safetyBackup = null;
            if (Directory.Exists(destDir))
            {
                string safeScopeTag = plugin.Scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(plugin.TargetInstanceId)
                    ? $"-{InstancePluginRuntimeMaterializer.SanitizeInstanceId(plugin.TargetInstanceId)}"
                    : "";
                safetyBackup = Path.Combine(installation.Root, "extensions-backups", timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss") + "-pre-restore-" + plugin.Name + safeScopeTag);
                ArchiveSecurity.CopyDirectorySafely(destDir, safetyBackup);
                Directory.Delete(destDir, true);
            }

            try
            {
                ArchiveSecurity.CopyDirectorySafely(targetVersion.BackupDirectory, destDir);

                var stored = await LoadMetadataAsync(installation.Root, CancellationToken.None);
                stored.TryGetValue(plugin.Id, out var existing);
                var historyList = existing?.VersionHistory?.ToList() ?? [];
                DateTimeOffset now = timeProvider.GetUtcNow();

                var baseRec = existing ?? CreateStoredFromPlugin(plugin);
                stored[plugin.Id] = baseRec with
                {
                    Version = targetVersion.ReleaseVersion,
                    InstalledRelease = targetVersion.ReleaseVersion,
                    InternalDllVersion = targetVersion.InternalDllVersion,
                    AssetUsed = targetVersion.AssetName,
                    PackageSha256 = targetVersion.PackageSha256,
                    UpdatedAtUtc = now,
                    VersionHistory = historyList,
                    LatestAvailableVersion = null,
                    LastCheckedUtc = null,
                    CheckedBaseRoot = null,
                    CheckedInstalledVersion = null,
                    CheckOutcome = ExtensionCheckOutcome.NotChecked,
                    CheckErrorMessage = null
                };
                await SaveMetadataAsync(installation.Root, stored, CancellationToken.None);

                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    now, "Restauro de versão", plugin.Name, "Concluída",
                    $"Versão '{targetVersion.ReleaseVersion}' de {plugin.Name} restaurada a partir do backup.",
                    ScopeLabel: FormatScopeLabel(plugin.Scope, plugin.TargetInstanceId),
                    AffectedInstanceIds: ResolveScopeAffectedInstances(plugin.Scope, plugin.TargetInstanceId)), CancellationToken.None);
            }
            catch (Exception ex)
            {
                if (safetyBackup is not null && Directory.Exists(safetyBackup))
                {
                    try
                    {
                        if (Directory.Exists(destDir)) Directory.Delete(destDir, true);
                        ArchiveSecurity.CopyDirectorySafely(safetyBackup, destDir);
                    }
                    catch { }
                }
                throw new IOException($"Falha ao restaurar versão anterior de '{plugin.Name}': {ex.Message}", ex);
            }
        }
        finally
        {
            gate.Release();
        }

        if (plugin.Scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(plugin.TargetInstanceId))
            InstancePluginRuntimeMaterializer.TryRefreshIdleInstanceRuntimes(installation, [plugin.TargetInstanceId]);
        else
            InstancePluginRuntimeMaterializer.TryRefreshAllIdleExistingRuntimes(installation);

        var refreshed = await ScanPluginsAsync(installation, frameworks, token: token);
        return refreshed.First(p => p.Id.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase));
    }

    public Task SetPluginEnabledAsync(Installation installation, InstalledPluginInfo plugin, bool enable, CancellationToken token = default) =>
        SetPluginEnabledAsync(installation, plugin, enable, acquireMaintenanceLock: true, token);

    internal async Task SetPluginEnabledAsync(Installation installation, InstalledPluginInfo plugin, bool enable, bool acquireMaintenanceLock, CancellationToken token = default)
    {
        if (!string.Equals(plugin.Framework, "CounterStrikeSharp", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Ativação/desativação por pasta é suportada apenas para plugins CounterStrikeSharp.");

        if (plugin.IsEnabled == enable) return;

        await gate.WaitAsync(token);
        try
        {
            installation.PrepareRoot();
            await using var maintenance = acquireMaintenanceLock
                ? AcquireScopeMaintenanceLock(installation, plugin.Scope, plugin.TargetInstanceId)
                : null;

            string pluginsRoot = ResolveCanonicalPluginsDirectory(installation, plugin.Scope, plugin.TargetInstanceId);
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

            string scopeText = FormatScopeLabel(plugin.Scope, plugin.TargetInstanceId);
            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                timeProvider.GetUtcNow(), enable ? "Ativação" : "Desativação", plugin.Name, "Concluída",
                $"{plugin.Name} {(enable ? "ativado" : "desativado")} ({scopeText}).",
                ScopeLabel: scopeText,
                AffectedInstanceIds: ResolveScopeAffectedInstances(plugin.Scope, plugin.TargetInstanceId)), token);
        }
        finally
        {
            gate.Release();
        }

        if (plugin.Scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(plugin.TargetInstanceId))
            InstancePluginRuntimeMaterializer.TryRefreshIdleInstanceRuntimes(installation, [plugin.TargetInstanceId]);
        else
            InstancePluginRuntimeMaterializer.TryRefreshAllIdleExistingRuntimes(installation);
    }

    public async Task RemovePluginAsync(Installation installation, InstalledPluginInfo plugin, CancellationToken token = default)
    {
        if (!string.Equals(plugin.Framework, "CounterStrikeSharp", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Extensões de framework devem ser removidas na aba Frameworks.");

        await gate.WaitAsync(token);
        try
        {
            installation.PrepareRoot();
            await using var maintenance = AcquireScopeMaintenanceLock(installation, plugin.Scope, plugin.TargetInstanceId);

            string cssPluginsRoot = Path.GetFullPath(ResolveCanonicalPluginsDirectory(installation, plugin.Scope, plugin.TargetInstanceId)) + Path.DirectorySeparatorChar;
            string target = Path.GetFullPath(plugin.DirectoryPath);
            if (!target.StartsWith(cssPluginsRoot, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("Caminho de remoção fora da pasta de plugins autorizada da base V2.");

            if (Directory.Exists(target))
            {
                string safeScopeTag = plugin.Scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(plugin.TargetInstanceId)
                    ? $"-{InstancePluginRuntimeMaterializer.SanitizeInstanceId(plugin.TargetInstanceId)}"
                    : "";
                string backupDir = Path.Combine(installation.Root, "extensions-backups", timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss") + "-remove-" + plugin.Name + safeScopeTag);
                ArchiveSecurity.CopyDirectorySafely(target, backupDir);
                Directory.Delete(target, true);
            }

            var stored = await LoadMetadataAsync(installation.Root, token);
            stored.Remove(plugin.Id);
            await SaveMetadataAsync(installation.Root, stored, token);

            string scopeText = FormatScopeLabel(plugin.Scope, plugin.TargetInstanceId);
            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                timeProvider.GetUtcNow(), "Remoção", plugin.Name, "Concluída",
                $"Plugin {plugin.Name} ({scopeText}) removido com backup preservado.",
                ScopeLabel: scopeText,
                AffectedInstanceIds: ResolveScopeAffectedInstances(plugin.Scope, plugin.TargetInstanceId)), token);
        }
        finally
        {
            gate.Release();
        }

        if (plugin.Scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(plugin.TargetInstanceId))
            InstancePluginRuntimeMaterializer.TryRefreshIdleInstanceRuntimes(installation, [plugin.TargetInstanceId]);
        else
            InstancePluginRuntimeMaterializer.TryRefreshAllIdleExistingRuntimes(installation);
    }

    public async Task<IReadOnlyList<InstalledPluginInfo>> MigrateOrChangeScopeAsync(
        Installation installation,
        InstalledPluginInfo sourcePlugin,
        PluginScopeSelection targetSelection,
        IReadOnlyList<FrameworkStatus> frameworks,
        CancellationToken token = default)
    {
        if (!string.Equals(sourcePlugin.Framework, "CounterStrikeSharp", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Metamod:Source, CounterStrikeSharp e CS2Fixes são componentes da base partilhada e não suportam âmbito por instância.");

        if (targetSelection.Scope == PluginScopeKind.LegacyShared)
            throw new ArgumentException("Escolha 'Global' ou 'Por instância' como âmbito de destino.");

        if (targetSelection.Scope == PluginScopeKind.PerInstance && targetSelection.TargetInstanceIds.Count == 0)
            throw new ArgumentException("Selecione pelo menos uma instância para o âmbito 'Por instância'.");

        await gate.WaitAsync(token);
        var acquiredLocks = new List<FileStream>();
        string stamp = timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss");
        string backupsRoot = Path.Combine(installation.Root, "extensions-backups");
        string backupGroupDir = Path.Combine(backupsRoot, $"{stamp}-scope-{sourcePlugin.Name}");
        var createdDirs = new List<string>();
        var backedUpRemovedDirs = new List<(string OriginalPath, string BackupPath)>();
        var refreshInstanceIds = new List<string>();
        bool refreshAllIdle = false;
        bool migrationSucceeded = false;
        bool sharedRemoved = false;
        string? sharedPluginBackup = null;
        string? sharedCfgBackup = null;
        string? sharedOrigPluginPath = null;
        string? sharedOrigCfgPath = null;
        Dictionary<string, StoredPluginMetadata>? originalStoredSnapshot = null;

        try
        {
            installation.PrepareRoot();
            var stored = await LoadMetadataAsync(installation.Root, token);
            originalStoredSnapshot = new Dictionary<string, StoredPluginMetadata>(stored, StringComparer.OrdinalIgnoreCase);

            string pluginName = sourcePlugin.Name;
            string sharedCss = InstancePluginRuntimeMaterializer.GetSharedCssRoot(installation.BaseDirectory);
            string sharedPluginsRoot = Path.Combine(sharedCss, "plugins");
            string sharedPluginEnabled = Path.Combine(sharedPluginsRoot, pluginName);
            string sharedPluginDisabled = Path.Combine(sharedPluginsRoot, "disabled", pluginName);
            string sharedConfigDir = Path.Combine(sharedCss, "configs", "plugins", pluginName);

            stored.TryGetValue(sourcePlugin.Id, out var sourceMeta);
            var baseMeta = sourceMeta ?? CreateStoredFromPlugin(sourcePlugin);

            // Case 1: LegacyShared -> Global (promote metadata only; preserve files, configs, and history)
            if (sourcePlugin.Scope == PluginScopeKind.LegacyShared && targetSelection.Scope == PluginScopeKind.Global)
            {
                string globalId = BuildPluginId(pluginName, PluginScopeKind.Global, null);
                stored[globalId] = baseMeta with { Id = globalId, Scope = PluginScopeKind.Global, TargetInstanceId = null };
                await SaveMetadataAsync(installation.Root, stored, token);
                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    timeProvider.GetUtcNow(), "Migração de âmbito", pluginName, "Concluída",
                    $"{pluginName} migrado de 'Legado (base partilhada)' para 'Global' preservando ficheiros e configurações.",
                    ScopeLabel: "Global",
                    AffectedInstanceIds: []), token);
            }
            // Case 2: LegacyShared / Global -> PerInstance(targetIds)
            else if (sourcePlugin.Scope is PluginScopeKind.LegacyShared or PluginScopeKind.Global && targetSelection.Scope == PluginScopeKind.PerInstance)
            {
                acquiredLocks.Add(installation.AcquireMaintenance());
                foreach (string instId in targetSelection.TargetInstanceIds)
                    acquiredLocks.Add(installation.AcquireInstanceMaintenance(instId));

                string srcDir = sourcePlugin.DirectoryPath;
                if (!Directory.Exists(srcDir))
                    throw new DirectoryNotFoundException($"Diretório do plugin '{pluginName}' não encontrado.");

                ArchiveSecurity.EnsureNoReparsePoints(srcDir);
                Directory.CreateDirectory(backupGroupDir);
                sharedOrigPluginPath = srcDir;
                sharedPluginBackup = Path.Combine(backupGroupDir, "shared-plugin");
                ArchiveSecurity.CopyDirectorySafely(srcDir, sharedPluginBackup);
                PluginConfigMerger.VerifyPluginSnapshot(srcDir, sharedPluginBackup, pluginName);

                if (Directory.Exists(sharedConfigDir))
                {
                    sharedOrigCfgPath = sharedConfigDir;
                    sharedCfgBackup = Path.Combine(backupGroupDir, "shared-config");
                    ArchiveSecurity.CopyDirectorySafely(sharedConfigDir, sharedCfgBackup);
                }

                // Track any legacy gamedata/shared files owned by the source
                var trackedGameData = baseMeta.TrackedGameDataFiles;
                var trackedShared = baseMeta.TrackedSharedDirectories;

                foreach (string instId in targetSelection.TargetInstanceIds)
                {
                    string safeInst = InstancePluginRuntimeMaterializer.SanitizeInstanceId(instId);
                    string instCssRoot = InstancePluginRuntimeMaterializer.GetInstanceStoreRoot(installation.Root, safeInst);
                    string dstPluginsRoot = Path.Combine(instCssRoot, "plugins");
                    string dstPluginDir = sourcePlugin.IsEnabled
                        ? Path.Combine(dstPluginsRoot, pluginName)
                        : Path.Combine(dstPluginsRoot, "disabled", pluginName);
                    string dstConfigDir = Path.Combine(instCssRoot, "configs", "plugins", pluginName);

                    if (Directory.Exists(dstPluginDir))
                        Directory.Delete(dstPluginDir, true);
                    ArchiveSecurity.CopyDirectorySafely(sharedPluginBackup, dstPluginDir);
                    PluginConfigMerger.VerifyPluginSnapshot(sharedPluginBackup, dstPluginDir, pluginName);
                    createdDirs.Add(dstPluginDir);

                    if (sharedCfgBackup is not null)
                    {
                        if (Directory.Exists(dstConfigDir))
                            Directory.Delete(dstConfigDir, true);
                        ArchiveSecurity.CopyDirectorySafely(sharedCfgBackup, dstConfigDir);
                        createdDirs.Add(dstConfigDir);
                    }

                    // Copy tracked gamedata/shared files when available
                    if (trackedGameData is { Count: > 0 })
                    {
                        foreach (string rel in trackedGameData)
                        {
                            string sGd = Path.Combine(sharedCss, "gamedata", rel);
                            if (!File.Exists(sGd)) continue;
                            string dGd = Path.Combine(instCssRoot, "gamedata", rel);
                            Directory.CreateDirectory(Path.GetDirectoryName(dGd)!);
                            File.Copy(sGd, dGd, overwrite: true);
                        }
                    }
                    if (trackedShared is { Count: > 0 })
                    {
                        foreach (string rel in trackedShared)
                        {
                            string sSh = Path.Combine(sharedCss, "shared", rel);
                            if (!Directory.Exists(sSh)) continue;
                            string dSh = Path.Combine(instCssRoot, "shared", rel);
                            ArchiveSecurity.CopyDirectorySafely(sSh, dSh);
                            createdDirs.Add(dSh);
                        }
                    }

                    string newId = BuildPluginId(pluginName, PluginScopeKind.PerInstance, safeInst);
                    stored[newId] = baseMeta with
                    {
                        Id = newId,
                        Scope = PluginScopeKind.PerInstance,
                        TargetInstanceId = safeInst
                    };
                }

                // Remove shared copy ONLY after all target instance copies are verified so B never loads it by accident
                Directory.Delete(srcDir, true);
                sharedRemoved = true;
                if (Directory.Exists(sharedConfigDir))
                    Directory.Delete(sharedConfigDir, true);
                stored.Remove(sourcePlugin.Id);

                await SaveMetadataAsync(installation.Root, stored, token);
                string targetLabel = targetSelection.ToDisplayLabel();
                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    timeProvider.GetUtcNow(), "Migração de âmbito", pluginName, "Concluída",
                    $"{pluginName} migrado para '{targetLabel}'. Cópia partilhada removida com backup em '{Path.GetFileName(backupGroupDir)}'.",
                    ScopeLabel: targetLabel,
                    AffectedInstanceIds: targetSelection.TargetInstanceIds), token);
                refreshAllIdle = true;
            }
            // Case 3: PerInstance -> Global
            else if (sourcePlugin.Scope == PluginScopeKind.PerInstance && targetSelection.Scope == PluginScopeKind.Global)
            {
                if (Directory.Exists(sharedPluginEnabled) || Directory.Exists(sharedPluginDisabled))
                    throw new IOException($"Já existe uma cópia partilhada de '{pluginName}'. Remova ou migre-a primeiro.");

                acquiredLocks.Add(installation.AcquireMaintenance());
                var existingPerInstKeys = stored.Values
                    .Where(m => m.Scope == PluginScopeKind.PerInstance && string.Equals(m.Name, pluginName, StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.TargetInstanceId!)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                foreach (string instId in existingPerInstKeys)
                    acquiredLocks.Add(installation.AcquireInstanceMaintenance(instId));

                string srcDir = sourcePlugin.DirectoryPath;
                string srcCfgDir = ResolveCanonicalConfigDirectory(installation, pluginName, sourcePlugin.Scope, sourcePlugin.TargetInstanceId);
                string dstSharedDir = sourcePlugin.IsEnabled ? sharedPluginEnabled : sharedPluginDisabled;

                Directory.CreateDirectory(backupGroupDir);
                ArchiveSecurity.CopyDirectorySafely(srcDir, dstSharedDir);
                PluginConfigMerger.VerifyPluginSnapshot(srcDir, dstSharedDir, pluginName);
                createdDirs.Add(dstSharedDir);

                if (Directory.Exists(srcCfgDir))
                {
                    if (Directory.Exists(sharedConfigDir))
                    {
                        sharedOrigCfgPath = sharedConfigDir;
                        sharedCfgBackup = Path.Combine(backupGroupDir, "prev-shared-config");
                        ArchiveSecurity.CopyDirectorySafely(sharedConfigDir, sharedCfgBackup);
                        Directory.Delete(sharedConfigDir, true);
                    }
                    ArchiveSecurity.CopyDirectorySafely(srcCfgDir, sharedConfigDir);
                    createdDirs.Add(sharedConfigDir);
                }

                // Back up and remove every per-instance copy of this plugin
                foreach (string instId in existingPerInstKeys)
                {
                    string instPluginsRoot = ResolveCanonicalPluginsDirectory(installation, PluginScopeKind.PerInstance, instId);
                    foreach (string candidate in new[] { Path.Combine(instPluginsRoot, pluginName), Path.Combine(instPluginsRoot, "disabled", pluginName) })
                    {
                        if (!Directory.Exists(candidate)) continue;
                        string bPath = Path.Combine(backupGroupDir, $"removed-{InstancePluginRuntimeMaterializer.SanitizeInstanceId(instId)}-plugin");
                        ArchiveSecurity.CopyDirectorySafely(candidate, bPath);
                        backedUpRemovedDirs.Add((candidate, bPath));
                        Directory.Delete(candidate, true);
                    }
                    string instCfg = ResolveCanonicalConfigDirectory(installation, pluginName, PluginScopeKind.PerInstance, instId);
                    if (Directory.Exists(instCfg))
                    {
                        string bCfg = Path.Combine(backupGroupDir, $"removed-{InstancePluginRuntimeMaterializer.SanitizeInstanceId(instId)}-config");
                        ArchiveSecurity.CopyDirectorySafely(instCfg, bCfg);
                        backedUpRemovedDirs.Add((instCfg, bCfg));
                        Directory.Delete(instCfg, true);
                    }
                    stored.Remove(BuildPluginId(pluginName, PluginScopeKind.PerInstance, instId));
                }

                string globalId = BuildPluginId(pluginName, PluginScopeKind.Global, null);
                stored[globalId] = baseMeta with
                {
                    Id = globalId,
                    Scope = PluginScopeKind.Global,
                    TargetInstanceId = null
                };
                await SaveMetadataAsync(installation.Root, stored, token);
                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    timeProvider.GetUtcNow(), "Migração de âmbito", pluginName, "Concluída",
                    $"{pluginName} promovido de '{FormatScopeLabel(sourcePlugin.Scope, sourcePlugin.TargetInstanceId)}' para 'Global'.",
                    ScopeLabel: "Global",
                    AffectedInstanceIds: existingPerInstKeys), token);
                refreshAllIdle = true;
            }
            // Case 4: PerInstance -> PerInstance (assign new instances and/or unassign removed ones, keeping unchanged instances untouched!)
            else if (sourcePlugin.Scope == PluginScopeKind.PerInstance && targetSelection.Scope == PluginScopeKind.PerInstance)
            {
                var currentIds = stored.Values
                    .Where(m => m.Scope == PluginScopeKind.PerInstance && string.Equals(m.Name, pluginName, StringComparison.OrdinalIgnoreCase))
                    .Select(m => m.TargetInstanceId!)
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var targetSet = new HashSet<string>(targetSelection.TargetInstanceIds, StringComparer.OrdinalIgnoreCase);
                var currentSet = new HashSet<string>(currentIds, StringComparer.OrdinalIgnoreCase);

                var toAdd = targetSelection.TargetInstanceIds.Where(id => !currentSet.Contains(id)).ToArray();
                var toRemove = currentIds.Where(id => !targetSet.Contains(id)).ToArray();

                if (toAdd.Length == 0 && toRemove.Length == 0)
                {
                    var currentScan = await ScanPluginsAsync(installation, frameworks, token: token);
                    return currentScan.Where(p => string.Equals(p.Name, pluginName, StringComparison.OrdinalIgnoreCase)).ToArray();
                }

                foreach (string instId in toAdd.Concat(toRemove).Distinct(StringComparer.OrdinalIgnoreCase))
                    acquiredLocks.Add(installation.AcquireInstanceMaintenance(instId));

                string srcDir = sourcePlugin.DirectoryPath;
                string srcCfgDir = ResolveCanonicalConfigDirectory(installation, pluginName, sourcePlugin.Scope, sourcePlugin.TargetInstanceId);
                Directory.CreateDirectory(backupGroupDir);

                // Add copies ONLY to newly assigned instances
                foreach (string addId in toAdd)
                {
                    string safeInst = InstancePluginRuntimeMaterializer.SanitizeInstanceId(addId);
                    string instCssRoot = InstancePluginRuntimeMaterializer.GetInstanceStoreRoot(installation.Root, safeInst);
                    string dstPluginsRoot = Path.Combine(instCssRoot, "plugins");
                    string dstPluginDir = sourcePlugin.IsEnabled
                        ? Path.Combine(dstPluginsRoot, pluginName)
                        : Path.Combine(dstPluginsRoot, "disabled", pluginName);
                    string dstConfigDir = Path.Combine(instCssRoot, "configs", "plugins", pluginName);

                    if (Directory.Exists(dstPluginDir))
                        Directory.Delete(dstPluginDir, true);
                    ArchiveSecurity.CopyDirectorySafely(srcDir, dstPluginDir);
                    PluginConfigMerger.VerifyPluginSnapshot(srcDir, dstPluginDir, pluginName);
                    createdDirs.Add(dstPluginDir);

                    if (Directory.Exists(srcCfgDir))
                    {
                        if (Directory.Exists(dstConfigDir))
                            Directory.Delete(dstConfigDir, true);
                        ArchiveSecurity.CopyDirectorySafely(srcCfgDir, dstConfigDir);
                        createdDirs.Add(dstConfigDir);
                    }

                    string newId = BuildPluginId(pluginName, PluginScopeKind.PerInstance, safeInst);
                    stored[newId] = baseMeta with
                    {
                        Id = newId,
                        Scope = PluginScopeKind.PerInstance,
                        TargetInstanceId = safeInst,
                        VersionHistory = baseMeta.VersionHistory?.ToList() ?? []
                    };
                }

                // Back up and remove ONLY from unassigned instances
                foreach (string remId in toRemove)
                {
                    string remPluginsRoot = ResolveCanonicalPluginsDirectory(installation, PluginScopeKind.PerInstance, remId);
                    foreach (string candidate in new[] { Path.Combine(remPluginsRoot, pluginName), Path.Combine(remPluginsRoot, "disabled", pluginName) })
                    {
                        if (!Directory.Exists(candidate)) continue;
                        string bPath = Path.Combine(backupGroupDir, $"unassign-{InstancePluginRuntimeMaterializer.SanitizeInstanceId(remId)}-plugin");
                        ArchiveSecurity.CopyDirectorySafely(candidate, bPath);
                        backedUpRemovedDirs.Add((candidate, bPath));
                        Directory.Delete(candidate, true);
                    }
                    string remCfg = ResolveCanonicalConfigDirectory(installation, pluginName, PluginScopeKind.PerInstance, remId);
                    if (Directory.Exists(remCfg))
                    {
                        string bCfg = Path.Combine(backupGroupDir, $"unassign-{InstancePluginRuntimeMaterializer.SanitizeInstanceId(remId)}-config");
                        ArchiveSecurity.CopyDirectorySafely(remCfg, bCfg);
                        backedUpRemovedDirs.Add((remCfg, bCfg));
                        Directory.Delete(remCfg, true);
                    }
                    stored.Remove(BuildPluginId(pluginName, PluginScopeKind.PerInstance, remId));
                }

                await SaveMetadataAsync(installation.Root, stored, token);
                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    timeProvider.GetUtcNow(), "Atribuição de âmbito", pluginName, "Concluída",
                    $"{pluginName}: adicionadas [{(toAdd.Length == 0 ? "nenhuma" : string.Join(", ", toAdd))}], removidas [{(toRemove.Length == 0 ? "nenhuma" : string.Join(", ", toRemove))}]. Instâncias mantidas não foram alteradas.",
                    ScopeLabel: targetSelection.ToDisplayLabel(),
                    AffectedInstanceIds: toAdd.Concat(toRemove).ToArray()), token);
                refreshInstanceIds.AddRange(toAdd);
                refreshInstanceIds.AddRange(toRemove);
            }
            migrationSucceeded = true;
        }
        catch (Exception ex)
        {
            // Full atomic rollback on failure or interruption
            foreach (var d in createdDirs)
            {
                try { if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
            }
            foreach (var (orig, bak) in backedUpRemovedDirs)
            {
                try { if (Directory.Exists(bak)) ArchiveSecurity.CopyDirectorySafely(bak, orig); } catch { }
            }
            if (sharedRemoved && sharedPluginBackup is not null && sharedOrigPluginPath is not null && Directory.Exists(sharedPluginBackup))
            {
                try { ArchiveSecurity.CopyDirectorySafely(sharedPluginBackup, sharedOrigPluginPath); } catch { }
            }
            if (sharedCfgBackup is not null && sharedOrigCfgPath is not null && Directory.Exists(sharedCfgBackup) && !Directory.Exists(sharedOrigCfgPath))
            {
                try { ArchiveSecurity.CopyDirectorySafely(sharedCfgBackup, sharedOrigCfgPath); } catch { }
            }
            if (originalStoredSnapshot is not null)
            {
                try { await SaveMetadataAsync(installation.Root, originalStoredSnapshot, CancellationToken.None); } catch { }
            }

            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                timeProvider.GetUtcNow(), "Rollback de âmbito", sourcePlugin.Name, "Revertida",
                $"Falha ao alterar âmbito de {sourcePlugin.Name}: estado anterior restaurado ({ex.Message}).",
                ScopeLabel: targetSelection.ToDisplayLabel(),
                AffectedInstanceIds: targetSelection.TargetInstanceIds), CancellationToken.None);
            throw;
        }
        finally
        {
            foreach (var l in acquiredLocks)
                l.Dispose();
            gate.Release();
        }

        if (migrationSucceeded)
        {
            if (refreshAllIdle)
                InstancePluginRuntimeMaterializer.TryRefreshAllIdleExistingRuntimes(installation);
            else if (refreshInstanceIds.Count > 0)
                InstancePluginRuntimeMaterializer.TryRefreshIdleInstanceRuntimes(installation, refreshInstanceIds);
        }

        var refreshed = await ScanPluginsAsync(installation, frameworks, token: token);
        return refreshed.Where(p => string.Equals(p.Name, sourcePlugin.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private async Task<IReadOnlyList<InstalledPluginInfo>> InstallFromZipBytesForScopeAsync(
        Installation installation,
        byte[] zipBytes,
        PluginScopeSelection scopeSelection,
        PluginSourceKind sourceKind,
        string sourceReference,
        CancellationToken token,
        string? versionOverride = null,
        string? gitHubRepo = null,
        string? officialRepoUrl = null,
        string? installedRelease = null,
        string? latestAvailableVersion = null,
        string? assetName = null,
        string? authorOverride = null,
        string? descriptionOverride = null,
        PluginUpdatePolicy updatePolicy = PluginUpdatePolicy.Manual,
        bool includePrereleases = false,
        bool acquireMaintenanceLock = true)
    {
        if (scopeSelection.Scope == PluginScopeKind.PerInstance)
        {
            if (scopeSelection.TargetInstanceIds.Count == 0)
                throw new ArgumentException("Selecione pelo menos uma instância para instalar o plugin.");

            var results = new List<InstalledPluginInfo>(scopeSelection.TargetInstanceIds.Count);
            foreach (string instId in scopeSelection.TargetInstanceIds)
            {
                var one = await InstallFromZipBytesAsync(
                    installation,
                    zipBytes,
                    sourceKind,
                    sourceReference,
                    token,
                    versionOverride,
                    gitHubRepo,
                    officialRepoUrl,
                    installedRelease,
                    latestAvailableVersion,
                    assetName,
                    authorOverride,
                    descriptionOverride,
                    updatePolicy,
                    includePrereleases,
                    acquireMaintenanceLock,
                    PluginScopeKind.PerInstance,
                    instId);
                results.Add(one);
            }
            return results;
        }

        var single = await InstallFromZipBytesAsync(
            installation,
            zipBytes,
            sourceKind,
            sourceReference,
            token,
            versionOverride,
            gitHubRepo,
            officialRepoUrl,
            installedRelease,
            latestAvailableVersion,
            assetName,
            authorOverride,
            descriptionOverride,
            updatePolicy,
            includePrereleases,
            acquireMaintenanceLock,
            scopeSelection.Scope,
            null);
        return [single];
    }

    private async Task<InstalledPluginInfo> InstallFromZipBytesAsync(
        Installation installation,
        byte[] zipBytes,
        PluginSourceKind sourceKind,
        string sourceReference,
        CancellationToken token,
        string? versionOverride = null,
        string? gitHubRepo = null,
        string? officialRepoUrl = null,
        string? installedRelease = null,
        string? latestAvailableVersion = null,
        string? assetName = null,
        string? authorOverride = null,
        string? descriptionOverride = null,
        PluginUpdatePolicy updatePolicy = PluginUpdatePolicy.Manual,
        bool includePrereleases = false,
        bool acquireMaintenanceLock = true,
        PluginScopeKind scope = PluginScopeKind.Global,
        string? targetInstanceId = null)
    {
        await gate.WaitAsync(token);
        string? staging = null;
        string? backupDir = null;
        string? backupGameDataDir = null;
        string targetName = "plugin";
        string scopeLabel = FormatScopeLabel(scope, targetInstanceId);
        string[] affectedIds = ResolveScopeAffectedInstances(scope, targetInstanceId);
        bool installSucceeded = false;
        try
        {
            installation.PrepareRoot();
            await using var maintenance = acquireMaintenanceLock
                ? AcquireScopeMaintenanceLock(installation, scope, targetInstanceId)
                : null;
            ArchiveSecurity.EnsureNoReparsePoints(installation.BaseDirectory);

            string packageSha256 = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
            staging = Path.Combine(installation.Root, "extensions-staging", "plugin-" + Guid.NewGuid().ToString("N"));
            using (var ms = new MemoryStream(zipBytes))
                ArchiveSecurity.ExtractZipSafely(ms, staging, ArchiveSecurity.DefaultMaxExtractedBytes, ArchiveSecurity.DefaultMaxEntries, token);

            var payload = PluginPackageValidator.ValidateAndLocatePayload(staging, token);
            targetName = payload.PluginName;

            var existingStored = await LoadMetadataAsync(installation.Root, token);
            if (scope == PluginScopeKind.PerInstance)
            {
                string sharedEnabled = Path.Combine(InstancePluginRuntimeMaterializer.GetSharedCssRoot(installation.BaseDirectory), "plugins", payload.PluginName);
                string sharedDisabled = Path.Combine(InstancePluginRuntimeMaterializer.GetSharedCssRoot(installation.BaseDirectory), "plugins", "disabled", payload.PluginName);
                if (Directory.Exists(sharedEnabled) || Directory.Exists(sharedDisabled))
                    throw new IOException($"Já existe uma versão partilhada/global de '{payload.PluginName}'. Use 'Migrar âmbito…' para atribuí-la por instância sem conflito.");
            }
            else
            {
                bool hasPerInstanceCopy = existingStored.Values.Any(m =>
                    m.Scope == PluginScopeKind.PerInstance &&
                    string.Equals(m.Name, payload.PluginName, StringComparison.OrdinalIgnoreCase));
                if (hasPerInstanceCopy)
                    throw new IOException($"Já existem cópias por instância de '{payload.PluginName}'. Use 'Alterar âmbito…' para promovê-lo a Global.");
            }

            string cssRoot = ResolveCanonicalCssRoot(installation, scope, targetInstanceId);
            string destPluginDir = Path.Combine(cssRoot, "plugins", payload.PluginName);
            string destConfigDir = Path.Combine(cssRoot, "configs", "plugins", payload.PluginName);
            string destGameDataDir = Path.Combine(cssRoot, "gamedata");
            string destSharedDir = Path.Combine(cssRoot, "shared");

            string stamp = timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss");
            string safeScopeTag = scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(targetInstanceId)
                ? $"-{InstancePluginRuntimeMaterializer.SanitizeInstanceId(targetInstanceId)}"
                : "";
            if (Directory.Exists(destPluginDir))
            {
                backupDir = Path.Combine(installation.Root, "extensions-backups", $"{stamp}-plugin-{payload.PluginName}{safeScopeTag}");
                ArchiveSecurity.CopyDirectorySafely(destPluginDir, backupDir);
                PluginConfigMerger.VerifyPluginSnapshot(destPluginDir, backupDir, payload.PluginName);
            }
            if (payload.GameDataSourceDirectory is not null && Directory.Exists(destGameDataDir))
            {
                backupGameDataDir = Path.Combine(installation.Root, "extensions-backups", $"{stamp}-gamedata-{payload.PluginName}{safeScopeTag}");
                ArchiveSecurity.CopyDirectorySafely(destGameDataDir, backupGameDataDir);
            }

            try
            {
                if (Directory.Exists(destPluginDir))
                    Directory.Delete(destPluginDir, true);
                ArchiveSecurity.CopyDirectorySafely(payload.PluginSourceDirectory, destPluginDir);

                if (payload.ConfigSourceDirectory is not null)
                    PluginConfigMerger.MergeDirectoryPreservingCustomConfigs(payload.ConfigSourceDirectory, destConfigDir);

                List<string>? trackedGameData = null;
                if (payload.GameDataSourceDirectory is not null)
                {
                    trackedGameData = Directory.EnumerateFiles(payload.GameDataSourceDirectory, "*", SearchOption.AllDirectories)
                        .Select(f => Path.GetRelativePath(payload.GameDataSourceDirectory, f))
                        .ToList();
                    ArchiveSecurity.CopyDirectorySafely(payload.GameDataSourceDirectory, destGameDataDir);
                }

                List<string>? trackedShared = null;
                if (payload.SharedSourceDirectory is not null)
                {
                    trackedShared = Directory.EnumerateDirectories(payload.SharedSourceDirectory)
                        .Select(Path.GetFileName)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Cast<string>()
                        .ToList();
                    ArchiveSecurity.CopyDirectorySafely(payload.SharedSourceDirectory, destSharedDir);
                }

                string id = BuildPluginId(payload.PluginName, scope, targetInstanceId);
                var stored = await LoadMetadataAsync(installation.Root, CancellationToken.None);
                stored.TryGetValue(id, out var existing);

                DateTimeOffset now = timeProvider.GetUtcNow();
                string? releaseTag = !string.IsNullOrWhiteSpace(installedRelease)
                    ? PluginSourceResolver.NormalizeDisplayVersion(installedRelease)
                    : (!string.IsNullOrWhiteSpace(versionOverride) ? PluginSourceResolver.NormalizeDisplayVersion(versionOverride) : null);

                string? rawVerCandidate = releaseTag ?? payload.ManifestVersion ?? payload.InternalDllVersion;
                string primaryVer = string.IsNullOrWhiteSpace(rawVerCandidate)
                    ? "Desconhecida"
                    : PluginSourceResolver.NormalizeDisplayVersion(rawVerCandidate);

                string? internalDllVer = payload.InternalDllVersion;
                string author = !string.IsNullOrWhiteSpace(payload.Author) && payload.Author != "Desconhecido"
                    ? payload.Author
                    : (!string.IsNullOrWhiteSpace(authorOverride) ? authorOverride : payload.Author);
                string desc = !string.IsNullOrWhiteSpace(payload.Description) && payload.Description != "Sem descrição."
                    ? payload.Description
                    : (!string.IsNullOrWhiteSpace(descriptionOverride) ? descriptionOverride : payload.Description);

                var versionHistory = existing?.VersionHistory?.ToList() ?? [];
                if (existing is not null && backupDir is not null)
                {
                    versionHistory.Add(new PluginVersionHistoryEntry(
                        PluginSourceResolver.NormalizeDisplayVersion(existing.InstalledRelease ?? existing.Version),
                        existing.InternalDllVersion,
                        existing.AssetUsed,
                        existing.PackageSha256,
                        existing.SourceKind,
                        existing.SourceReference ?? existing.GitHubRepository ?? "Local",
                        existing.UpdatedAtUtc ?? existing.InstalledAtUtc ?? now,
                        backupDir));
                    if (versionHistory.Count > 12)
                        versionHistory.RemoveRange(0, versionHistory.Count - 12);
                }

                string normalizedInstallRoot = Path.GetFullPath(installation.Root.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                bool hasCheckedAfterInstall = gitHubRepo is not null && !string.IsNullOrWhiteSpace(latestAvailableVersion);
                bool installHasUpdate = hasCheckedAfterInstall
                    && PluginSourceResolver.TryCompareVersionsSafely(latestAvailableVersion!, primaryVer, out int instCmp)
                    && instCmp > 0;
                PluginScopeKind persistedScope = existing?.Scope ?? scope;
                stored[id] = new StoredPluginMetadata(
                    id,
                    payload.PluginName,
                    "CounterStrikeSharp",
                    primaryVer,
                    author,
                    desc,
                    payload.Dependencies,
                    sourceKind,
                    sourceReference,
                    gitHubRepo ?? existing?.GitHubRepository,
                    officialRepoUrl ?? existing?.OfficialRepoUrl,
                    releaseTag ?? existing?.InstalledRelease,
                    internalDllVer ?? existing?.InternalDllVersion,
                    hasCheckedAfterInstall ? latestAvailableVersion : null,
                    assetName ?? existing?.AssetUsed,
                    packageSha256,
                    existing?.InstalledAtUtc ?? now,
                    existing is not null ? now : null,
                    hasCheckedAfterInstall ? now : null,
                    existing is not null ? existing.UpdatePolicy : updatePolicy,
                    existing is not null ? existing.IncludePrereleases : includePrereleases,
                    versionHistory,
                    existing?.PinnedVersion,
                    hasCheckedAfterInstall ? normalizedInstallRoot : null,
                    hasCheckedAfterInstall ? primaryVer : null,
                    hasCheckedAfterInstall ? (installHasUpdate ? ExtensionCheckOutcome.UpdateAvailable : ExtensionCheckOutcome.UpToDate) : ExtensionCheckOutcome.NotChecked,
                    null,
                    persistedScope,
                    scope == PluginScopeKind.PerInstance ? targetInstanceId : null,
                    trackedGameData ?? existing?.TrackedGameDataFiles,
                    trackedShared ?? existing?.TrackedSharedDirectories);

                await SaveMetadataAsync(installation.Root, stored, CancellationToken.None);

                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    now, "Instalação/Atualização", payload.PluginName, "Concluída",
                    $"{payload.PluginName} ({primaryVer}) [{scopeLabel}] importado de {sourceReference} [SHA-256: {packageSha256[..12]}…].",
                    ScopeLabel: scopeLabel,
                    AffectedInstanceIds: affectedIds), CancellationToken.None);
                installSucceeded = true;

                return new InstalledPluginInfo(
                    id,
                    payload.PluginName,
                    "CounterStrikeSharp",
                    primaryVer,
                    author,
                    desc,
                    payload.Dependencies,
                    sourceKind,
                    sourceReference,
                    true,
                    destPluginDir,
                    false,
                    null,
                    PluginServerLoadState.Unknown,
                    "Instalado; reinicie ou verifique RCON no servidor.",
                    gitHubRepo ?? existing?.GitHubRepository,
                    officialRepoUrl ?? existing?.OfficialRepoUrl,
                    releaseTag ?? existing?.InstalledRelease,
                    internalDllVer ?? existing?.InternalDllVersion,
                    latestAvailableVersion ?? releaseTag ?? existing?.LatestAvailableVersion,
                    assetName ?? existing?.AssetUsed,
                    packageSha256,
                    existing?.InstalledAtUtc ?? now,
                    existing is not null ? now : null,
                    gitHubRepo is not null ? now : existing?.LastCheckedUtc,
                    existing is not null ? existing.UpdatePolicy : updatePolicy,
                    existing is not null ? existing.IncludePrereleases : includePrereleases,
                    versionHistory,
                    Scope: persistedScope,
                    TargetInstanceId: scope == PluginScopeKind.PerInstance ? targetInstanceId : null,
                    ConfigDirectoryPath: destConfigDir);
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
                if (backupGameDataDir is not null && Directory.Exists(backupGameDataDir))
                {
                    try
                    {
                        ArchiveSecurity.CopyDirectorySafely(backupGameDataDir, destGameDataDir);
                    }
                    catch { }
                }
                await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                    timeProvider.GetUtcNow(), "Rollback", targetName, "Revertida",
                    $"Falha ao instalar {targetName} ({scopeLabel}): revertido ({ex.Message}).",
                    ScopeLabel: scopeLabel,
                    AffectedInstanceIds: affectedIds), CancellationToken.None);
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                timeProvider.GetUtcNow(), "Instalação/Atualização", targetName, "Cancelada",
                $"Importação ({scopeLabel}) cancelada pelo utilizador.",
                ScopeLabel: scopeLabel,
                AffectedInstanceIds: affectedIds), CancellationToken.None);
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            await history.AppendAsync(installation.Root, new ExtensionHistoryEntry(
                timeProvider.GetUtcNow(), "Instalação/Atualização", targetName, "Falha", ex.Message,
                ScopeLabel: scopeLabel,
                AffectedInstanceIds: affectedIds), CancellationToken.None);
            throw;
        }
        finally
        {
            if (staging is not null && Directory.Exists(staging))
                try { Directory.Delete(staging, true); } catch { }
            gate.Release();
            if (installSucceeded)
            {
                if (scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(targetInstanceId))
                    InstancePluginRuntimeMaterializer.TryRefreshIdleInstanceRuntimes(installation, [targetInstanceId]);
                else
                    InstancePluginRuntimeMaterializer.TryRefreshAllIdleExistingRuntimes(installation);
            }
        }
    }

    internal async Task<byte[]> DownloadValidatedPackageAsync(string url, string? expectedSha256, CancellationToken token) =>
        await ArchiveSecurity.DownloadValidatedBytesAsync(http, url, expectedSha256, ArchiveSecurity.DefaultMaxDownloadBytes, token);

    internal Task<InstalledPluginInfo> ApplyPreparedZipBytesAsync(
        Installation installation,
        byte[] zipBytes,
        PluginSourceKind sourceKind,
        string sourceReference,
        string? gitHubRepo,
        string? officialRepoUrl,
        string? releaseVersion,
        string? latestAvailableVersion,
        string? assetName,
        string? authorOverride,
        string? descriptionOverride,
        PluginUpdatePolicy updatePolicy,
        bool includePrereleases,
        CancellationToken token,
        bool acquireMaintenanceLock = true,
        PluginScopeKind scope = PluginScopeKind.Global,
        string? targetInstanceId = null) =>
        InstallFromZipBytesAsync(
            installation,
            zipBytes,
            sourceKind,
            sourceReference,
            token,
            versionOverride: releaseVersion,
            gitHubRepo: gitHubRepo,
            officialRepoUrl: officialRepoUrl,
            installedRelease: releaseVersion,
            latestAvailableVersion: latestAvailableVersion,
            assetName: assetName,
            authorOverride: authorOverride,
            descriptionOverride: descriptionOverride,
            updatePolicy: updatePolicy,
            includePrereleases: includePrereleases,
            acquireMaintenanceLock: acquireMaintenanceLock,
            scope: scope,
            targetInstanceId: targetInstanceId);

    internal async Task RollbackMetadataAsync(string installationRoot, string pluginId, string pluginName, string restoredVersion, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var stored = await LoadMetadataAsync(installationRoot, token);
            if (!stored.TryGetValue(pluginId, out var existing))
                return;

            var hist = existing.VersionHistory?.ToList() ?? [];
            var snap = hist.LastOrDefault(h => PluginSourceResolver.CompareVersions(h.ReleaseVersion, restoredVersion) == 0);
            DateTimeOffset now = timeProvider.GetUtcNow();

            stored[pluginId] = existing with
            {
                Version = restoredVersion,
                InstalledRelease = restoredVersion,
                InternalDllVersion = snap?.InternalDllVersion ?? existing.InternalDllVersion,
                AssetUsed = snap?.AssetName ?? existing.AssetUsed,
                PackageSha256 = snap?.PackageSha256 ?? existing.PackageSha256,
                SourceReference = snap?.SourceReference ?? existing.SourceReference,
                UpdatedAtUtc = now,
                CheckedInstalledVersion = restoredVersion
            };
            await SaveMetadataAsync(installationRoot, stored, token);

            await history.AppendAsync(installationRoot, new ExtensionHistoryEntry(
                now, "Rollback automático", pluginName, "Revertida",
                $"Versão anterior v{restoredVersion} de {pluginName} restaurada automaticamente após falha."), token);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<InstalledPluginInfo> PinSpecificVersionAsync(
        Installation installation,
        InstalledPluginInfo plugin,
        GitHubReleaseSummary? releaseToPinAndInstall,
        IReadOnlyList<FrameworkStatus> frameworks,
        CancellationToken token = default)
    {
        if (releaseToPinAndInstall is null ||
            string.Equals(releaseToPinAndInstall.NormalizedVersion, plugin.DisplayVersion, StringComparison.OrdinalIgnoreCase))
        {
            await SetPluginUpdateSettingsAsync(installation, plugin, PluginUpdatePolicy.Pinned, plugin.IncludePrereleases, plugin.DisplayVersion, token);
            var list = await ScanPluginsAsync(installation, frameworks, token: token);
            return list.First(p => p.Id.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase));
        }

        if (string.IsNullOrWhiteSpace(plugin.GitHubRepository))
            throw new InvalidOperationException($"O plugin '{plugin.Name}' não tem repositório GitHub associado.");

        var inspection = await Inspector.InspectAsync(plugin.GitHubRepository, includePrereleases: true, token);
        var asset = releaseToPinAndInstall.PreferredAsset
            ?? throw new InvalidDataException($"A release {releaseToPinAndInstall.TagName} não possui pacote ZIP compatível.");

        var scopeSelection = plugin.Scope == PluginScopeKind.PerInstance && !string.IsNullOrWhiteSpace(plugin.TargetInstanceId)
            ? PluginScopeSelection.ForInstances([plugin.TargetInstanceId])
            : new PluginScopeSelection(plugin.Scope == PluginScopeKind.LegacyShared ? PluginScopeKind.LegacyShared : PluginScopeKind.Global, []);

        var installedList = await InstallFromInspectionForScopeAsync(
            installation,
            inspection,
            scopeSelection,
            releaseToPinAndInstall,
            asset,
            PluginUpdatePolicy.Pinned,
            plugin.IncludePrereleases,
            token);
        var installed = installedList[0];

        await SetPluginUpdateSettingsAsync(installation, installed, PluginUpdatePolicy.Pinned, plugin.IncludePrereleases, releaseToPinAndInstall.NormalizedVersion, token);
        if (!plugin.IsEnabled && installed.IsEnabled)
            await SetPluginEnabledAsync(installation, installed, enable: false, token);

        var refreshed = await ScanPluginsAsync(installation, frameworks, token: token);
        return refreshed.First(p => p.Id.Equals(plugin.Id, StringComparison.OrdinalIgnoreCase));
    }

    private static void ScanCssFolder(
        Installation installation,
        string folder,
        bool enabled,
        bool mmReady,
        bool cssReady,
        Dictionary<string, StoredPluginMetadata> stored,
        Dictionary<string, (PluginServerLoadState State, string Detail)> serverStates,
        List<InstalledPluginInfo> results,
        PluginScopeKind defaultScope,
        string? targetInstanceId,
        string? rconInstanceId)
    {
        string normalizedRoot = SafeNormalizePath(installation.Root) ?? installation.Root.Trim();
        string[] subDirectories;
        try
        {
            subDirectories = Directory.EnumerateDirectories(folder).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return;
        }

        foreach (string dir in subDirectories)
        {
            string name = Path.GetFileName(dir);
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (enabled && string.Equals(name, "disabled", StringComparison.OrdinalIgnoreCase)) continue;
            if (DirectoryJunctionHelper.IsBrokenJunction(dir)) continue;

            try
            {
                if (!File.Exists(Path.Combine(dir, name + ".dll")) && !Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).Any())
                    continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                continue;
            }

            string id = BuildPluginId(name, defaultScope, targetInstanceId);
            stored.TryGetValue(id, out var rawMeta);
            var meta = rawMeta is null ? null : MigrateLegacyMetadata(rawMeta);
            var (manifestVer, dllVer, dllAuthor, dllDesc, dllDeps, _) = PluginPackageValidator.ReadManifestDepsAndDll(dir, name);

            // IMPORTANT: Existing shared plugins without explicit Scope remain LegacyShared ("por migrar")!
            // If metadata on a shared folder inconsistently claims PerInstance, treat it as LegacyShared (never hide it and never migrate silently to Global).
            PluginScopeKind effectiveScope = defaultScope == PluginScopeKind.PerInstance
                ? PluginScopeKind.PerInstance
                : (meta?.Scope == PluginScopeKind.Global ? PluginScopeKind.Global : PluginScopeKind.LegacyShared);
            string? effectiveTargetInstanceId = effectiveScope == PluginScopeKind.PerInstance ? targetInstanceId : null;
            string configDir = ResolveCanonicalConfigDirectory(installation, name, effectiveScope, effectiveTargetInstanceId);

            string? installedRel = meta?.InstalledRelease;
            string version = !string.IsNullOrWhiteSpace(installedRel)
                ? PluginSourceResolver.NormalizeDisplayVersion(installedRel)
                : (!string.IsNullOrWhiteSpace(meta?.Version) && meta.Version != "Desconhecida"
                    ? PluginSourceResolver.NormalizeDisplayVersion(meta.Version)
                    : PluginSourceResolver.NormalizeDisplayVersion(manifestVer ?? dllVer));

            string? internalDllVer = meta?.InternalDllVersion ?? dllVer;
            string author = meta is not null && !string.IsNullOrWhiteSpace(meta.Author) && meta.Author != "Desconhecido"
                ? meta.Author
                : dllAuthor;
            string desc = meta is not null && !string.IsNullOrWhiteSpace(meta.Description) && meta.Description != "Sem descrição."
                ? meta.Description
                : dllDesc;
            var deps = meta?.Dependencies.Count > 0 ? meta.Dependencies : dllDeps;
            bool missingDep = !mmReady || !cssReady;
            string? warn = !mmReady
                ? "Metamod:Source ausente ou não registado em gameinfo.gi."
                : (!cssReady ? "CounterStrikeSharp ausente na base partilhada." : null);

            bool hasServerReport = serverStates.Count > 0;
            bool appliesToQueriedServer = string.IsNullOrWhiteSpace(rconInstanceId)
                || effectiveScope is PluginScopeKind.Global or PluginScopeKind.LegacyShared
                || InstanceIdsMatch(effectiveTargetInstanceId, rconInstanceId);

            var (loadState, loadDetail) = hasServerReport && !appliesToQueriedServer
                ? (PluginServerLoadState.Unknown, $"Não atribuído à instância consultada ({rconInstanceId}).")
                : ResolveServerState(name, serverStates, hasServerReport);

            string? checkedRootNormalized = SafeNormalizePath(meta?.CheckedBaseRoot);
            bool checkRootValid = string.IsNullOrWhiteSpace(meta?.CheckedBaseRoot)
                || (checkedRootNormalized is not null && string.Equals(checkedRootNormalized, normalizedRoot, StringComparison.OrdinalIgnoreCase));
            bool checkVersionValid = string.IsNullOrWhiteSpace(meta?.CheckedInstalledVersion)
                || string.Equals(meta.CheckedInstalledVersion.Trim(), version.Trim(), StringComparison.OrdinalIgnoreCase);
            bool isCheckValid = meta is not null && checkRootValid && checkVersionValid;

            string? validLatest = isCheckValid ? meta!.LatestAvailableVersion : null;
            DateTimeOffset? validLastChecked = isCheckValid ? meta!.LastCheckedUtc : null;
            var validOutcome = isCheckValid ? meta!.CheckOutcome : ExtensionCheckOutcome.NotChecked;
            string? validError = isCheckValid ? meta!.CheckErrorMessage : null;

            results.Add(new InstalledPluginInfo(
                id,
                name,
                "CounterStrikeSharp",
                version,
                author,
                desc,
                deps,
                meta?.SourceKind ?? PluginSourceKind.SharedBase,
                meta?.SourceReference,
                enabled,
                dir,
                missingDep,
                warn,
                loadState,
                loadDetail,
                meta?.GitHubRepository,
                meta?.OfficialRepoUrl ?? (meta?.GitHubRepository is not null ? $"https://github.com/{meta.GitHubRepository}" : null),
                installedRel,
                internalDllVer,
                validLatest,
                meta?.AssetUsed,
                meta?.PackageSha256,
                meta?.InstalledAtUtc,
                meta?.UpdatedAtUtc,
                validLastChecked,
                meta?.UpdatePolicy ?? PluginUpdatePolicy.Manual,
                meta?.IncludePrereleases ?? false,
                meta?.VersionHistory,
                false,
                false,
                meta?.PinnedVersion,
                null,
                null,
                false,
                null,
                validOutcome,
                validError,
                effectiveScope,
                effectiveTargetInstanceId,
                configDir));
        }
    }

    private static StoredPluginMetadata MigrateLegacyMetadata(StoredPluginMetadata meta)
    {
        if (!string.IsNullOrWhiteSpace(meta.GitHubRepository) || meta.SourceKind != PluginSourceKind.GitHubRelease)
            return meta;

        var (repo, tag, asset) = PluginSourceResolver.TryParseLegacyGitHubSourceReference(meta.SourceReference);
        if (repo is null) return meta;

        string? internalVer = meta.InternalDllVersion ?? (meta.Version.Contains('+') ? meta.Version : null);
        string? normalizedRel = tag is not null ? PluginSourceResolver.NormalizeDisplayVersion(tag) : null;
        string displayVer = !string.IsNullOrWhiteSpace(normalizedRel) ? normalizedRel : PluginSourceResolver.NormalizeDisplayVersion(meta.Version);

        return meta with
        {
            Version = displayVer,
            GitHubRepository = repo,
            OfficialRepoUrl = $"https://github.com/{repo}",
            InstalledRelease = normalizedRel,
            InternalDllVersion = internalVer,
            AssetUsed = asset
        };
    }

    private static StoredPluginMetadata CreateStoredFromPlugin(InstalledPluginInfo plugin) =>
        new(
            plugin.Id,
            plugin.Name,
            plugin.Framework,
            plugin.DisplayVersion,
            plugin.Author,
            plugin.Description,
            plugin.Dependencies,
            plugin.SourceKind,
            plugin.SourceReference,
            plugin.GitHubRepository,
            plugin.OfficialRepoUrl,
            plugin.InstalledRelease,
            plugin.InternalDllVersion,
            plugin.LatestAvailableVersion,
            plugin.AssetUsed,
            plugin.PackageSha256,
            plugin.InstalledAtUtc,
            plugin.UpdatedAtUtc,
            plugin.LastCheckedUtc,
            plugin.UpdatePolicy,
            plugin.IncludePrereleases,
            plugin.VersionHistory?.ToList(),
            plugin.PinnedVersion,
            Scope: plugin.Scope,
            TargetInstanceId: plugin.TargetInstanceId);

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
                    bool loading = !failed && line.Contains("LOADING", StringComparison.OrdinalIgnoreCase);
                    map["counterstrikesharp"] = failed
                        ? (PluginServerLoadState.FailedToLoad, line.Trim())
                        : loading
                            ? (PluginServerLoadState.Loading, line.Trim())
                            : (PluginServerLoadState.ConfirmedLoaded, line.Trim());
                }

                if (line.Contains("CS2Fixes", StringComparison.OrdinalIgnoreCase))
                {
                    bool failed = line.Contains("FAILED", StringComparison.OrdinalIgnoreCase) || line.Contains("Error", StringComparison.OrdinalIgnoreCase);
                    bool loading = !failed && line.Contains("LOADING", StringComparison.OrdinalIgnoreCase);
                    map["cs2fixes"] = failed
                        ? (PluginServerLoadState.FailedToLoad, line.Trim())
                        : loading
                            ? (PluginServerLoadState.Loading, line.Trim())
                            : (PluginServerLoadState.ConfirmedLoaded, line.Trim());
                }
            }
        }

        if (cssPluginsLines is not null)
        {
            bool cssCmdUnknown = cssPluginsLines.Any(l =>
                l.Contains("Unknown command", StringComparison.OrdinalIgnoreCase));
            string? cssCmdErrorLine = cssPluginsLines.FirstOrDefault(l =>
                l.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase));

            if (cssCmdUnknown)
            {
                if (map.TryGetValue("counterstrikesharp", out var existingCss)
                    && existingCss.Item1 == PluginServerLoadState.ConfirmedLoaded)
                {
                    map["counterstrikesharp"] = (
                        PluginServerLoadState.FailedToLoad,
                        "CounterStrikeSharp aparece no Metamod, mas o comando 'css_plugins' não existe (falha provável ao inicializar o runtime .NET / hostfxr.dll). Verifique o server.log.");
                }
                else if (!map.ContainsKey("counterstrikesharp"))
                {
                    map["counterstrikesharp"] = (
                        PluginServerLoadState.FailedToLoad,
                        "Comando 'css_plugins' indisponível no servidor (CounterStrikeSharp não carregou ou falhou ao inicializar o runtime .NET).");
                }

                map["__css_runtime_failed__"] = (
                    PluginServerLoadState.FailedToLoad,
                    "Não carregado no servidor: CounterStrikeSharp não inicializou o runtime .NET ('css_plugins' indisponível).");
            }
            else if (!string.IsNullOrWhiteSpace(cssCmdErrorLine))
            {
                map["__css_runtime_failed__"] = (
                    PluginServerLoadState.FailedToLoad,
                    cssCmdErrorLine.Trim());
            }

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
                        || bracketStatus.Equals("CRASHED", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("FAILED", StringComparison.OrdinalIgnoreCase)
                        || line.Contains("Error", StringComparison.OrdinalIgnoreCase);
                    bool loading = bracketStatus.Equals("LOADING", StringComparison.OrdinalIgnoreCase)
                        || bracketStatus.Equals("INITIALIZING", StringComparison.OrdinalIgnoreCase)
                        || bracketStatus.Equals("RELOADING", StringComparison.OrdinalIgnoreCase);
                    bool unloaded = bracketStatus.Equals("UNLOADED", StringComparison.OrdinalIgnoreCase)
                        || bracketStatus.Equals("DISABLED", StringComparison.OrdinalIgnoreCase);
                    bool confirmedLoaded = bracketStatus.Equals("LOADED", StringComparison.OrdinalIgnoreCase)
                        || string.IsNullOrEmpty(bracketStatus);

                    map[name] = failed
                        ? (PluginServerLoadState.FailedToLoad, line.Trim())
                        : loading
                            ? (PluginServerLoadState.Loading, line.Trim())
                            : unloaded
                                ? (PluginServerLoadState.ConfirmedNotLoaded, line.Trim())
                                : confirmedLoaded
                                    ? (PluginServerLoadState.ConfirmedLoaded, line.Trim())
                                    : (PluginServerLoadState.Unknown, line.Trim());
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
        if (!string.Equals(pluginName, "cs2fixes", StringComparison.OrdinalIgnoreCase)
            && serverStates.TryGetValue("__css_runtime_failed__", out var cssRuntimeErr))
            return cssRuntimeErr;
        if (hasServerReport)
            return (PluginServerLoadState.ConfirmedNotLoaded, "Não listado na resposta atual do servidor.");
        return (PluginServerLoadState.Unknown, "Não confirmado (consulte o servidor em execução).");
    }

    public static string GetCssPluginsDirectory(string baseDirectory) =>
        Path.Combine(baseDirectory, "game", "csgo", "addons", "counterstrikesharp", "plugins");

    private static bool InstanceIdsMatch(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;
        try
        {
            return string.Equals(
                InstancePluginRuntimeMaterializer.SanitizeInstanceId(a),
                InstancePluginRuntimeMaterializer.SanitizeInstanceId(b),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string? SafeNormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return null;
        }
    }

    private static async Task<Dictionary<string, StoredPluginMetadata>> LoadMetadataAsync(string root, CancellationToken token)
    {
        var map = new Dictionary<string, StoredPluginMetadata>(StringComparer.OrdinalIgnoreCase);
        string path = Path.Combine(root, "plugins-metadata.json");
        if (!File.Exists(path)) return map;
        try
        {
            var list = JsonSerializer.Deserialize<List<StoredPluginMetadata>>(await File.ReadAllTextAsync(path, token)) ?? [];
            foreach (var raw in list)
            {
                if (raw is null || string.IsNullOrWhiteSpace(raw.Id))
                    continue;
                var migrated = MigrateLegacyMetadata(raw);
                map[migrated.Id] = migrated;
            }
            return map;
        }
        catch { return map; }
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
