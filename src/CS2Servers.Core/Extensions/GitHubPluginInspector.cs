using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace CS2Servers.Core.Extensions;

public sealed class GitHubPluginInspector
{
    private sealed record CachedHttpResponse(string Body, string? ETag, DateTimeOffset CachedAtUtc);
    private sealed record HttpFetchResult(CachedHttpResponse Response, bool FromCache);

    private readonly HttpClient http;
    private readonly TimeProvider timeProvider;
    private readonly ConcurrentDictionary<string, CachedHttpResponse> responseCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<HttpFetchResult>> inFlight = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset? rateLimitBlockedUntilUtc;

    public GitHubPluginInspector(HttpClient? httpClient = null, TimeProvider? timeProvider = null)
    {
        http = httpClient ?? FrameworkManagerService.CreateDefaultHttpClient();
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<PluginInspectionResult> InspectAsync(
        string rawInput,
        bool includePrereleases = false,
        CancellationToken token = default)
    {
        var parsed = PluginSourceResolver.Parse(rawInput);
        if (!parsed.IsValid)
        {
            return new PluginInspectionResult(
                parsed,
                false,
                PluginCompatibilityStatus.Unknown,
                parsed.ErrorMessage ?? "Origem inválida.",
                null, null, null, null, null, [], [], null, null, null, [], false, null);
        }

        if (parsed.InputKind == PluginInputKind.LocalZip)
        {
            bool exists = parsed.LocalFilePath is not null && File.Exists(parsed.LocalFilePath);
            return new PluginInspectionResult(
                parsed,
                exists,
                exists ? PluginCompatibilityStatus.Compatible : PluginCompatibilityStatus.Unknown,
                exists ? "Arquivo ZIP local pronto para validação estrutural." : "Arquivo ZIP local não encontrado.",
                Path.GetFileNameWithoutExtension(parsed.LocalFilePath),
                null, null, null, null, [], [], null, null, null,
                ["Metamod:Source", "CounterStrikeSharp"], false, null);
        }

        if (parsed.InputKind == PluginInputKind.DirectAssetZip && parsed.GitHubRepository is null)
        {
            var directAsset = new GitHubReleaseAssetInfo(
                parsed.AssetName ?? "plugin.zip",
                parsed.DirectDownloadUrl!,
                0,
                null,
                "application/zip");
            var syntheticRelease = new GitHubReleaseSummary(
                "direct",
                "Desconhecida",
                parsed.AssetName ?? "Asset direto",
                false,
                false,
                null,
                parsed.DirectDownloadUrl!,
                [directAsset],
                [directAsset]);

            return new PluginInspectionResult(
                parsed,
                true,
                PluginCompatibilityStatus.Compatible,
                "URL direto para pacote ZIP oficial. A estrutura compilada será validada antes da instalação.",
                Path.GetFileNameWithoutExtension(directAsset.Name),
                null, null, null, null, [], [syntheticRelease], syntheticRelease, directAsset, null,
                ["Metamod:Source", "CounterStrikeSharp"], false, null);
        }

        // GitHub repository / release tag / release asset URL
        string repo = parsed.GitHubRepository!;
        var (repoBody, repoTag, repoCached) = await GetGitHubJsonAsync($"https://api.github.com/repos/{repo}", token);
        using var repoDoc = JsonDocument.Parse(repoBody);
        var repoRoot = repoDoc.RootElement;

        string projectName = GetString(repoRoot, "name") ?? repo.Split('/')[1];
        string author = repoRoot.TryGetProperty("owner", out var ownerEl) ? (GetString(ownerEl, "login") ?? repo.Split('/')[0]) : repo.Split('/')[0];
        string description = GetString(repoRoot, "description") ?? "Sem descrição no GitHub.";
        string officialUrl = GetString(repoRoot, "html_url") ?? $"https://github.com/{repo}";
        string? primaryLanguage = GetString(repoRoot, "language");
        var topics = repoRoot.TryGetProperty("topics", out var topEl) && topEl.ValueKind == JsonValueKind.Array
            ? topEl.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)).Cast<string>().ToArray()
            : [];

        var (releasesBody, relTag, relCached) = await GetGitHubJsonAsync($"https://api.github.com/repos/{repo}/releases?per_page=25", token);
        var parsedReleases = new List<GitHubReleaseSummary>();
        using (var relDoc = JsonDocument.Parse(releasesBody))
        {
            if (relDoc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var relEl in relDoc.RootElement.EnumerateArray())
                    parsedReleases.Add(ParseReleaseElement(repo, relEl));
            }
        }

        // If user targeted an explicit /releases/tag/<tag> or /releases/download/<tag>/..., ensure it's loaded even if older than top 25
        if (!string.IsNullOrWhiteSpace(parsed.ReleaseTag) &&
            !parsedReleases.Any(r => r.TagName.Equals(parsed.ReleaseTag, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                string encodedTag = Uri.EscapeDataString(parsed.ReleaseTag);
                var (tagBody, _, _) = await GetGitHubJsonAsync($"https://api.github.com/repos/{repo}/releases/tags/{encodedTag}", token);
                using var tagDoc = JsonDocument.Parse(tagBody);
                parsedReleases.Insert(0, ParseReleaseElement(repo, tagDoc.RootElement));
            }
            catch (InvalidDataException)
            {
                // Preserve clean handling below when specific tag is missing
            }
        }

        var suggestion = PluginSourceResolver.GetVerifiedCompanionSuggestion(repo);
        bool allowPre = includePrereleases || parsed.InputKind is PluginInputKind.GitHubReleaseTag or PluginInputKind.GitHubAssetZip;

        GitHubReleaseSummary? selectedRelease = null;
        GitHubReleaseAssetInfo? selectedAsset = null;

        if (!string.IsNullOrWhiteSpace(parsed.ReleaseTag))
        {
            selectedRelease = parsedReleases.FirstOrDefault(r => !r.IsDraft && r.TagName.Equals(parsed.ReleaseTag, StringComparison.OrdinalIgnoreCase));
            if (selectedRelease is null)
            {
                return new PluginInspectionResult(
                    parsed, false, PluginCompatibilityStatus.IncompatibleNoAssets,
                    $"A release '{parsed.ReleaseTag}' não foi encontrada ou encontra-se em rascunho em '{repo}'.",
                    projectName, author, description, officialUrl, primaryLanguage, topics,
                    parsedReleases, null, null, suggestion, [], repoCached && relCached, relTag ?? repoTag);
            }

            selectedAsset = !string.IsNullOrWhiteSpace(parsed.AssetName)
                ? selectedRelease.CompatibleZipAssets.FirstOrDefault(a => a.Name.Equals(parsed.AssetName, StringComparison.OrdinalIgnoreCase))
                : selectedRelease.PreferredAsset;

            // Even if specific URL pointed to a valid GitHub asset not yet matching preferred filters, accept official ZIP match
            if (selectedAsset is null && parsed.InputKind == PluginInputKind.GitHubAssetZip && parsed.DirectDownloadUrl is not null)
            {
                selectedAsset = new GitHubReleaseAssetInfo(
                    parsed.AssetName ?? "plugin.zip",
                    parsed.DirectDownloadUrl,
                    0, null, "application/zip");
            }
        }
        else
        {
            var eligibleReleases = parsedReleases
                .Where(r => !r.IsDraft && r.HasCompatibleAsset && (allowPre || !r.IsPrerelease))
                .ToArray();

            selectedRelease = eligibleReleases.FirstOrDefault();
            selectedAsset = selectedRelease?.PreferredAsset;
        }

        // Handle explicit incompatible cases with crystal-clear messages
        if (selectedRelease is null || selectedAsset is null)
        {
            bool hasAnyRelease = parsedReleases.Any(r => !r.IsDraft);
            bool onlyPrereleasesWithAssets = !allowPre && parsedReleases.Any(r => !r.IsDraft && r.IsPrerelease && r.HasCompatibleAsset);
            bool looksLikeWebApp = IsWebApplicationRepository(primaryLanguage, topics, description);

            PluginCompatibilityStatus status;
            string reason;
            if (onlyPrereleasesWithAssets)
            {
                status = PluginCompatibilityStatus.IncompatibleNoAssets;
                reason = $"O repositório '{repo}' possui apenas pré-releases com pacotes .zip compilados. " +
                         "Por padrão apenas releases estáveis são selecionadas; ative 'Permitir pré-releases' se desejar testar esta versão.";
            }
            else if (suggestion is not null)
            {
                status = PluginCompatibilityStatus.IncompatibleWebApp;
                reason = suggestion.Reason;
            }
            else if (looksLikeWebApp)
            {
                status = PluginCompatibilityStatus.IncompatibleWebApp;
                reason = $"O repositório '{repo}' parece ser uma aplicação ou ferramenta ({primaryLanguage ?? "Web"}), " +
                         "sem pacote .zip de plugin CounterStrikeSharp compilado nas releases. Não é possível instalar código-fonte web como plugin CS2.";
            }
            else if (!hasAnyRelease)
            {
                status = PluginCompatibilityStatus.IncompatibleSourceOnly;
                reason = $"O repositório '{repo}' não publicou releases compiladas no GitHub (apenas código-fonte). " +
                         "O gestor não clona nem compila código-fonte automaticamente.";
            }
            else
            {
                status = PluginCompatibilityStatus.IncompatibleNoAssets;
                reason = $"As releases de '{repo}' não incluem nenhum asset .zip compilado compatível com Windows / CounterStrikeSharp " +
                         "(apenas arquivos automáticos de código-fonte do GitHub).";
            }

            return new PluginInspectionResult(
                parsed,
                false,
                status,
                reason,
                projectName,
                author,
                description,
                officialUrl,
                primaryLanguage,
                topics,
                parsedReleases,
                null,
                null,
                suggestion,
                [],
                repoCached && relCached,
                relTag ?? repoTag);
        }

        string ver = selectedRelease.NormalizedVersion;
        string summaryReason = $"Release '{selectedRelease.TagName}' ({selectedAsset.Name}) pronta para validação e instalação.";
        if (selectedRelease.IsPrerelease)
            summaryReason += " Nota: versão marcada como pré-release.";

        return new PluginInspectionResult(
            parsed,
            true,
            PluginCompatibilityStatus.Compatible,
            summaryReason,
            projectName,
            author,
            description,
            officialUrl,
            primaryLanguage,
            topics,
            parsedReleases,
            selectedRelease,
            selectedAsset,
            suggestion,
            ["Metamod:Source", "CounterStrikeSharp"],
            repoCached && relCached,
            relTag ?? repoTag);
    }

    public void ClearCache() => responseCache.Clear();

    private async Task<(string Body, string? ETag, bool FromCache)> GetGitHubJsonAsync(string url, CancellationToken token)
    {
        var now = timeProvider.GetUtcNow();
        if (rateLimitBlockedUntilUtc is DateTimeOffset blockedUntil && blockedUntil > now)
        {
            var wait = blockedUntil - now;
            if (responseCache.TryGetValue(url, out var cachedFallback))
                return (cachedFallback.Body, cachedFallback.ETag, true);

            throw new InvalidDataException(
                $"Limite da API do GitHub temporariamente atingido. Aguarde cerca de {Math.Ceiling(wait.TotalMinutes)} min antes de tentar novamente.");
        }

        // Deduplicate simultaneous calls for the same URL
        var sharedTask = inFlight.GetOrAdd(url, _ => FetchWithCacheAndBackoffAsync(url, token));
        try
        {
            var res = await sharedTask;
            return (res.Response.Body, res.Response.ETag, res.FromCache);
        }
        finally
        {
            inFlight.TryRemove(url, out _);
        }
    }

    private async Task<HttpFetchResult> FetchWithCacheAndBackoffAsync(string url, CancellationToken token)
    {
        ArchiveSecurity.ValidateOfficialHttpsUri(url);

        responseCache.TryGetValue(url, out var cached);

        const int maxAttempts = 2;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (cached?.ETag is not null && EntityTagHeaderValue.TryParse(cached.ETag, out var etag))
                req.Headers.IfNoneMatch.Add(etag);

            HttpResponseMessage resp;
            try
            {
                resp = await http.SendAsync(req, token);
            }
            catch (TaskCanceledException) when (!token.IsCancellationRequested)
            {
                if (cached is not null) return new HttpFetchResult(cached, true);
                throw new InvalidDataException("Tempo limite esgotado ao contactar a API do GitHub.");
            }
            catch (HttpRequestException ex)
            {
                if (cached is not null) return new HttpFetchResult(cached, true);
                throw new InvalidDataException($"Falha de ligação ao consultar o GitHub: {ex.Message}");
            }

            using (resp)
            {
                if (resp.StatusCode == HttpStatusCode.NotModified && cached is not null)
                {
                    var refreshed = cached with { CachedAtUtc = timeProvider.GetUtcNow() };
                    responseCache[url] = refreshed;
                    return new HttpFetchResult(refreshed, true);
                }

                if (resp.StatusCode == HttpStatusCode.NotFound)
                    throw new InvalidDataException("Repositório ou release não encontrado no GitHub (404). Verifique o endereço ou se é privado.");

                if (resp.StatusCode is HttpStatusCode.Forbidden or (HttpStatusCode)429)
                {
                    if (resp.Headers.TryGetValues("X-RateLimit-Remaining", out var remVals) &&
                        remVals.FirstOrDefault() == "0")
                    {
                        DateTimeOffset resetAt = timeProvider.GetUtcNow().AddMinutes(10);
                        if (resp.Headers.TryGetValues("X-RateLimit-Reset", out var resetVals) &&
                            long.TryParse(resetVals.FirstOrDefault(), out long epoch))
                        {
                            resetAt = DateTimeOffset.FromUnixTimeSeconds(epoch);
                        }
                        rateLimitBlockedUntilUtc = resetAt;
                        if (cached is not null) return new HttpFetchResult(cached, true);
                        throw new InvalidDataException(
                            $"Limite de pedidos da API do GitHub atingido (nova janela disponível às {resetAt.LocalDateTime:HH:mm}). " +
                            "Use um ficheiro ZIP local ou aguarde o reinício da quota.");
                    }

                    if (cached is not null) return new HttpFetchResult(cached, true);
                    throw new InvalidDataException($"Acesso recusado pelo GitHub ({(int)resp.StatusCode}).");
                }

                if ((int)resp.StatusCode >= 500 && attempt < maxAttempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(400), token);
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    if (cached is not null) return new HttpFetchResult(cached, true);
                    throw new InvalidDataException($"O GitHub devolveu o estado HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).");
                }

                string body = await resp.Content.ReadAsStringAsync(token);
                string? newETag = resp.Headers.ETag?.ToString();
                var entry = new CachedHttpResponse(body, newETag, timeProvider.GetUtcNow());
                responseCache[url] = entry;
                return new HttpFetchResult(entry, false);
            }
        }

        throw new InvalidDataException("Não foi possível obter resposta válida do GitHub.");
    }

    private static GitHubReleaseSummary ParseReleaseElement(string repo, JsonElement el)
    {
        string tag = GetString(el, "tag_name") ?? "desconhecida";
        string name = GetString(el, "name") ?? tag;
        bool isPrerelease = el.TryGetProperty("prerelease", out var preEl) && preEl.ValueKind == JsonValueKind.True;
        isPrerelease = isPrerelease || PluginSourceResolver.IsPrereleaseTag(tag);
        bool isDraft = el.TryGetProperty("draft", out var draftEl) && draftEl.ValueKind == JsonValueKind.True;
        DateTimeOffset? pub = el.TryGetProperty("published_at", out var pubEl) &&
                              pubEl.ValueKind == JsonValueKind.String &&
                              DateTimeOffset.TryParse(pubEl.GetString(), out var parsedDate)
            ? parsedDate
            : null;
        string htmlUrl = GetString(el, "html_url") ?? $"https://github.com/{repo}/releases/tag/{Uri.EscapeDataString(tag)}";

        var allAssets = new List<GitHubReleaseAssetInfo>();
        var compatZips = new List<GitHubReleaseAssetInfo>();
        string expectedPrefix = $"https://github.com/{repo}/releases/download/";

        if (el.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assetsEl.EnumerateArray())
            {
                string aName = GetString(a, "name") ?? "";
                string aUrl = GetString(a, "browser_download_url") ?? "";
                long aSize = a.TryGetProperty("size", out var sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetInt64() : 0;
                string? digest = GetString(a, "digest");
                string cType = GetString(a, "content_type") ?? "";

                var assetInfo = new GitHubReleaseAssetInfo(aName, aUrl, aSize, digest, cType);
                allAssets.Add(assetInfo);

                if (!aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                if (!aUrl.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (IsLikelyLinuxOnlyOrSourceArchive(aName)) continue;

                compatZips.Add(assetInfo);
            }
        }

        // Prioritize explicit Windows ZIPs, then platform-agnostic plugin ZIPs
        var orderedCompat = compatZips
            .OrderByDescending(a => a.Name.Contains("win", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(a => !a.Name.Contains("with-deps", StringComparison.OrdinalIgnoreCase) &&
                                    !a.Name.Contains("source", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        return new GitHubReleaseSummary(
            tag,
            PluginSourceResolver.NormalizeDisplayVersion(tag),
            name,
            isPrerelease,
            isDraft,
            pub,
            htmlUrl,
            orderedCompat,
            allAssets);
    }

    private static bool IsLikelyLinuxOnlyOrSourceArchive(string assetName)
    {
        string lower = assetName.ToLowerInvariant();
        if (lower.Contains("linux", StringComparison.Ordinal) && !lower.Contains("win", StringComparison.Ordinal))
            return true;
        if (lower.Contains("macos", StringComparison.Ordinal) || lower.Contains("osx", StringComparison.Ordinal))
            return true;
        if (lower.Equals("source.zip", StringComparison.Ordinal) ||
            lower.StartsWith("source-code", StringComparison.Ordinal) ||
            lower.Contains("-src.zip", StringComparison.Ordinal))
            return true;
        return false;
    }

    private static bool IsWebApplicationRepository(string? language, IReadOnlyList<string> topics, string description)
    {
        if (language is "TypeScript" or "JavaScript" or "HTML" or "CSS" or "PHP" or "Ruby" or "Python")
            return true;
        if (topics.Any(t => t is "react" or "remix" or "nextjs" or "vue" or "prisma" or "web" or "webapp"))
            return true;
        if (description.Contains("web-based", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("web application", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;
}
