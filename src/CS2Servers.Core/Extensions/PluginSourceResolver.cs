using System.Text.RegularExpressions;

namespace CS2Servers.Core.Extensions;

public static partial class PluginSourceResolver
{
    [GeneratedRegex(@"^[a-zA-Z0-9_.-]{1,64}$")]
    private static partial Regex OwnerOrRepoSegmentRegex();

    [GeneratedRegex(@"^(?:v|ver|release[-_]?v?)?(?<ver>\d+(?:\.\d+){1,3})(?:[-_+](?<rest>.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex SemVerRegex();

    private static readonly string[] PrereleaseTokens = ["alpha", "beta", "rc", "preview", "prerelease", "pre", "dev", "nightly", "canary"];

    // Exclusively curated, pre-verified mappings between web/tool repos and compiled plugin repos.
    // Never infer companions automatically by simple name similarity.
    private static readonly Dictionary<string, CompanionRepositorySuggestion> VerifiedCompanions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ianlucas/cs2-inventory-simulator"] = new CompanionRepositorySuggestion(
            "ianlucas/cs2-css-inventory-simulator",
            "https://github.com/ianlucas/cs2-css-inventory-simulator.git",
            "O repositório 'ianlucas/cs2-inventory-simulator' é a aplicação web (TypeScript/React/Remix), não um plugin CounterStrikeSharp compilado. O plugin oficial correspondente para CS2 está em 'ianlucas/cs2-css-inventory-simulator'.")
    };

    public static CompanionRepositorySuggestion? GetVerifiedCompanionSuggestion(string? repository)
    {
        if (string.IsNullOrWhiteSpace(repository)) return null;
        return VerifiedCompanions.TryGetValue(repository.Trim(), out var suggestion) ? suggestion : null;
    }

    public static ParsedPluginSource Parse(string? rawInput)
    {
        string raw = (rawInput ?? "").Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new ParsedPluginSource(PluginInputKind.Invalid, raw, "", null, null, null, null, null,
                "Indique um repositório GitHub (ex: autor/repositorio), URL de release, URL de ZIP ou ficheiro ZIP local.");
        }

        // 1. Local .zip file path
        if (!raw.Contains("://", StringComparison.Ordinal) &&
            (Path.IsPathRooted(raw) || raw.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
        {
            if (raw.StartsWith("\\\\", StringComparison.Ordinal))
            {
                return new ParsedPluginSource(PluginInputKind.Invalid, raw, raw, null, null, null, null, null,
                    "Caminhos de rede UNC não são aceites diretamente; copie o ficheiro .zip para o disco local.");
            }
            if (!raw.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return new ParsedPluginSource(PluginInputKind.Invalid, raw, raw, null, null, null, null, null,
                    "Apenas pacotes de plugin no formato .zip são suportados.");
            }

            string fullPath = Path.GetFullPath(raw);
            return new ParsedPluginSource(PluginInputKind.LocalZip, raw, fullPath, null, null, Path.GetFileName(fullPath), null, fullPath, null);
        }

        // 2. Shorthand owner/repo (optionally ending in .git)
        if (!raw.Contains("://", StringComparison.Ordinal))
        {
            string trimmed = raw.Trim('/');
            if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed[..^4];

            var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && IsValidSegment(parts[0]) && IsValidSegment(parts[1]))
            {
                string slug = $"{parts[0]}/{parts[1]}";
                return new ParsedPluginSource(PluginInputKind.GitHubRepository, raw, slug, slug, null, null, null, null, null);
            }

            return new ParsedPluginSource(PluginInputKind.Invalid, raw, raw, null, null, null, null, null,
                "Formato inválido. Use 'autor/repositorio', um URL HTTPS oficial do GitHub ou um ficheiro .zip local.");
        }

        // 3. HTTPS URL parsing & normalization
        Uri uri;
        try
        {
            uri = ArchiveSecurity.ValidateOfficialHttpsUri(raw);
        }
        catch (InvalidDataException ex)
        {
            return new ParsedPluginSource(PluginInputKind.Invalid, raw, raw, null, null, null, null, null, ex.Message);
        }

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("www.github.com", StringComparison.OrdinalIgnoreCase))
        {
            string[] segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length < 2)
            {
                return new ParsedPluginSource(PluginInputKind.Invalid, raw, raw, null, null, null, null, null,
                    "URL GitHub incompleto: inclua 'autor/repositorio'.");
            }

            string owner = segs[0];
            string repo = segs[1];
            if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase) && segs.Length == 2)
                repo = repo[..^4];

            if (!IsValidSegment(owner) || !IsValidSegment(repo))
            {
                return new ParsedPluginSource(PluginInputKind.Invalid, raw, raw, null, null, null, null, null,
                    "Identificador 'autor/repositorio' inválido no URL do GitHub.");
            }

            string slug = $"{owner}/{repo}";

            // https://github.com/owner/repo(.git)
            if (segs.Length == 2)
                return new ParsedPluginSource(PluginInputKind.GitHubRepository, raw, slug, slug, null, null, null, null, null);

            // /releases or /releases/latest
            if (segs.Length == 3 && segs[2].Equals("releases", StringComparison.OrdinalIgnoreCase))
                return new ParsedPluginSource(PluginInputKind.GitHubRepository, raw, slug, slug, null, null, null, null, null);

            if (segs.Length == 4 &&
                segs[2].Equals("releases", StringComparison.OrdinalIgnoreCase) &&
                segs[3].Equals("latest", StringComparison.OrdinalIgnoreCase))
            {
                return new ParsedPluginSource(PluginInputKind.GitHubRepository, raw, slug, slug, null, null, null, null, null);
            }

            // /releases/tag/<tag>
            if (segs.Length >= 5 &&
                segs[2].Equals("releases", StringComparison.OrdinalIgnoreCase) &&
                segs[3].Equals("tag", StringComparison.OrdinalIgnoreCase))
            {
                string tag = Uri.UnescapeDataString(string.Join('/', segs.Skip(4)));
                if (string.IsNullOrWhiteSpace(tag))
                    return new ParsedPluginSource(PluginInputKind.Invalid, raw, raw, null, null, null, null, null, "Tag da release vazia no URL.");

                return new ParsedPluginSource(PluginInputKind.GitHubReleaseTag, raw, $"{slug}@{tag}", slug, tag, null, null, null, null);
            }

            // /releases/download/<tag>/<asset.zip>
            if (segs.Length >= 6 &&
                segs[2].Equals("releases", StringComparison.OrdinalIgnoreCase) &&
                segs[3].Equals("download", StringComparison.OrdinalIgnoreCase))
            {
                string tag = Uri.UnescapeDataString(segs[4]);
                string asset = Uri.UnescapeDataString(segs[^1]);
                if (!asset.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    return new ParsedPluginSource(PluginInputKind.Invalid, raw, raw, null, null, null, null, null,
                        $"O asset '{asset}' não é um arquivo .zip compilado.");
                }

                return new ParsedPluginSource(
                    PluginInputKind.GitHubAssetZip,
                    raw,
                    uri.GetLeftPart(UriPartial.Path),
                    slug,
                    tag,
                    asset,
                    uri.GetLeftPart(UriPartial.Path),
                    null,
                    null);
            }

            // Fallback direct .zip under github.com
            if (uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string asset = Uri.UnescapeDataString(segs[^1]);
                return new ParsedPluginSource(PluginInputKind.DirectAssetZip, raw, uri.AbsoluteUri, slug, null, asset, uri.AbsoluteUri, null, null);
            }

            return new ParsedPluginSource(PluginInputKind.Invalid, raw, raw, null, null, null, null, null,
                "URL do GitHub não reconhecido para importação. Use o URL do repositório, '/releases', '/releases/tag/<versão>' ou um URL direto para asset '.zip'.");
        }

        // 4. Other official CDN hosts (objects.githubusercontent.com / release-assets.githubusercontent.com)
        if (uri.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            string assetName = Uri.UnescapeDataString(uri.Segments[^1].Trim('/'));
            return new ParsedPluginSource(PluginInputKind.DirectAssetZip, raw, uri.AbsoluteUri, null, null, assetName, uri.AbsoluteUri, null, null);
        }

        return new ParsedPluginSource(PluginInputKind.Invalid, raw, raw, null, null, null, null, null,
            "O endereço direto deve apontar para um pacote '.zip' num anfitrião oficial permitido.");
    }

    public static bool IsValidSegment(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value is not "." and not ".." &&
        OwnerOrRepoSegmentRegex().IsMatch(value);

    public static bool IsPrereleaseTag(string? tagOrVersion)
    {
        if (string.IsNullOrWhiteSpace(tagOrVersion)) return false;
        string lower = tagOrVersion.ToLowerInvariant();

        // Only treat '-' suffix metadata as prerelease when not purely a build metadata SHA after '+'
        int plusIdx = lower.IndexOf('+');
        string core = plusIdx >= 0 ? lower[..plusIdx] : lower;
        foreach (string token in PrereleaseTokens)
        {
            if (Regex.IsMatch(core, $@"(^|[^a-z]){Regex.Escape(token)}(\d|$|[^a-z])"))
                return true;
        }
        return false;
    }

    public static string NormalizeDisplayVersion(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion)) return "Desconhecida";
        string s = rawVersion.Trim();
        if (s.Equals("Desconhecida", StringComparison.OrdinalIgnoreCase)) return "Desconhecida";

        // Strip +commitSha metadata added by MSBuild SourceLink (e.g. 1.0.0+0fa7549f...)
        int plusIdx = s.IndexOf('+');
        if (plusIdx > 0)
            s = s[..plusIdx];

        if ((s.StartsWith("v", StringComparison.OrdinalIgnoreCase) || s.StartsWith("V", StringComparison.OrdinalIgnoreCase)) &&
            s.Length > 1 && char.IsDigit(s[1]))
        {
            s = s[1..];
        }

        return string.IsNullOrWhiteSpace(s) ? rawVersion.Trim() : s;
    }

    public static bool TryCompareVersionsSafely(string? leftRaw, string? rightRaw, out int comparison)
    {
        comparison = 0;
        if (string.IsNullOrWhiteSpace(leftRaw) || string.IsNullOrWhiteSpace(rightRaw))
            return false;

        string left = NormalizeDisplayVersion(leftRaw);
        string right = NormalizeDisplayVersion(rightRaw);
        if (left.Equals("Desconhecida", StringComparison.OrdinalIgnoreCase) ||
            right.Equals("Desconhecida", StringComparison.OrdinalIgnoreCase))
            return false;

        var lm = SemVerRegex().Match(left);
        var rm = SemVerRegex().Match(right);
        if (!lm.Success || !rm.Success)
            return false;

        var lp = lm.Groups["ver"].Value.Split('.').Select(int.Parse).ToArray();
        var rp = rm.Groups["ver"].Value.Split('.').Select(int.Parse).ToArray();
        int maxLen = Math.Max(lp.Length, rp.Length);
        for (int i = 0; i < maxLen; i++)
        {
            int lv = i < lp.Length ? lp[i] : 0;
            int rv = i < rp.Length ? rp[i] : 0;
            if (lv != rv)
            {
                comparison = lv.CompareTo(rv);
                return true;
            }
        }

        bool lPre = lm.Groups["rest"].Success && !string.IsNullOrWhiteSpace(lm.Groups["rest"].Value);
        bool rPre = rm.Groups["rest"].Success && !string.IsNullOrWhiteSpace(rm.Groups["rest"].Value);
        if (lPre != rPre)
        {
            comparison = lPre ? -1 : 1; // Stable > Prerelease
            return true;
        }

        comparison = string.Compare(lm.Groups["rest"].Value, rm.Groups["rest"].Value, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    public static int CompareVersions(string? leftRaw, string? rightRaw)
    {
        if (TryCompareVersionsSafely(leftRaw, rightRaw, out int cmp))
            return cmp;

        string left = NormalizeDisplayVersion(leftRaw);
        string right = NormalizeDisplayVersion(rightRaw);
        return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
    }

    public static (string? Repository, string? ReleaseTag, string? AssetName) TryParseLegacyGitHubSourceReference(string? sourceReference)
    {
        if (string.IsNullOrWhiteSpace(sourceReference)) return (null, null, null);
        // Existing format written by Stage 10/13.5: "owner/repo@tag (AssetName.zip)"
        int atIdx = sourceReference.IndexOf('@');
        if (atIdx <= 0)
        {
            var parsed = Parse(sourceReference);
            return parsed.GitHubRepository is not null ? (parsed.GitHubRepository, parsed.ReleaseTag, parsed.AssetName) : (null, null, null);
        }

        string repo = sourceReference[..atIdx].Trim();
        string rest = sourceReference[(atIdx + 1)..].Trim();
        string tag = rest;
        string? asset = null;

        int parenStart = rest.IndexOf(" (", StringComparison.Ordinal);
        if (parenStart > 0 && rest.EndsWith(')'))
        {
            tag = rest[..parenStart].Trim();
            asset = rest[(parenStart + 2)..^1].Trim();
        }

        var repoParsed = Parse(repo);
        return repoParsed.GitHubRepository is not null ? (repoParsed.GitHubRepository, tag, asset) : (null, null, null);
    }
}
