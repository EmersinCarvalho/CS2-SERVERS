using System.Text.RegularExpressions;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Updates;

public sealed record DependencyEvaluationResult(
    ComponentCompatibilityState State,
    string Detail,
    IReadOnlyList<ManagedComponentKind> RequiredDependencies);

public static partial class DependencyCompatibilityEvaluator
{
    [GeneratedRegex(@"^v?(?<nums>\d+(?:[._]\d+)*)(?:-(?<pre>[0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitsRegex();

    public static ManagedComponentKind ToComponentKind(this FrameworkKind kind) => kind switch
    {
        FrameworkKind.MetamodSource => ManagedComponentKind.MetamodSource,
        FrameworkKind.CounterStrikeSharp => ManagedComponentKind.CounterStrikeSharp,
        FrameworkKind.Cs2Fixes => ManagedComponentKind.Cs2Fixes,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static FrameworkKind? TryToFrameworkKind(this ManagedComponentKind kind) => kind switch
    {
        ManagedComponentKind.MetamodSource => FrameworkKind.MetamodSource,
        ManagedComponentKind.CounterStrikeSharp => FrameworkKind.CounterStrikeSharp,
        ManagedComponentKind.Cs2Fixes => FrameworkKind.Cs2Fixes,
        _ => null
    };

    public static IReadOnlyList<ManagedComponentKind> GetDependencies(ManagedComponentKind kind) => kind switch
    {
        ManagedComponentKind.Cs2Base => [],
        ManagedComponentKind.SteamCmd => [],
        ManagedComponentKind.MetamodSource => [ManagedComponentKind.Cs2Base],
        ManagedComponentKind.CounterStrikeSharp => [ManagedComponentKind.Cs2Base, ManagedComponentKind.MetamodSource],
        ManagedComponentKind.Cs2Fixes => [ManagedComponentKind.Cs2Base, ManagedComponentKind.MetamodSource],
        ManagedComponentKind.Plugins => [ManagedComponentKind.Cs2Base, ManagedComponentKind.MetamodSource, ManagedComponentKind.CounterStrikeSharp],
        ManagedComponentKind.Workshop => [ManagedComponentKind.Cs2Base, ManagedComponentKind.SteamCmd],
        _ => []
    };

    public static bool IsDependentOn(ManagedComponentKind candidate, ManagedComponentKind failedUpstream)
    {
        if (candidate == failedUpstream)
            return false;
        return GetDependencies(candidate).Contains(failedUpstream);
    }

    public static bool IsPrereleaseTag(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;
        string v = version.Trim();
        var m = VersionRegex().Match(v);
        if (m.Success && m.Groups["pre"].Success)
        {
            string pre = m.Groups["pre"].Value.ToLowerInvariant();
            if (pre.Contains("alpha") || pre.Contains("beta") || pre.Contains("rc") || pre.Contains("preview") || pre.Contains("dev"))
                return true;
        }
        return false;
    }

    public static int CompareVersions(string? left, string? right)
    {
        string l = (left ?? "").Trim();
        string r = (right ?? "").Trim();
        if (string.Equals(l, r, StringComparison.OrdinalIgnoreCase))
            return 0;
        if (string.IsNullOrEmpty(l)) return -1;
        if (string.IsNullOrEmpty(r)) return 1;

        var lp = ParseNumericParts(l, out string? lPre);
        var rp = ParseNumericParts(r, out string? rPre);

        int max = Math.Max(lp.Length, rp.Length);
        for (int i = 0; i < max; i++)
        {
            int a = i < lp.Length ? lp[i] : 0;
            int b = i < rp.Length ? rp[i] : 0;
            if (a != b) return a.CompareTo(b);
        }

        // Same numeric tuple: non-prerelease > prerelease, otherwise compare prerelease tokens numerically/ordinally.
        if (string.IsNullOrEmpty(lPre) && !string.IsNullOrEmpty(rPre)) return 1;
        if (!string.IsNullOrEmpty(lPre) && string.IsNullOrEmpty(rPre)) return -1;
        if (!string.IsNullOrEmpty(lPre) && !string.IsNullOrEmpty(rPre))
        {
            int lm = ExtractLastInt(lPre);
            int rm = ExtractLastInt(rPre);
            if (lm >= 0 && rm >= 0 && lm != rm)
                return lm.CompareTo(rm);
            return string.Compare(lPre, rPre, StringComparison.OrdinalIgnoreCase);
        }

        return 0;
    }

    public static bool IsNewerVersion(string? installedVersion, string? candidateVersion)
    {
        if (string.IsNullOrWhiteSpace(candidateVersion))
            return false;
        if (string.IsNullOrWhiteSpace(installedVersion))
            return true;
        return CompareVersions(candidateVersion, installedVersion) > 0;
    }

    public static DependencyEvaluationResult EvaluateFramework(
        FrameworkKind targetKind,
        Installation? installation,
        IReadOnlyList<FrameworkStatus> installedStatuses,
        FrameworkReleaseInfo? candidateRelease,
        FrameworkReleaseInfo? pendingMetamodRelease = null)
    {
        var mm = installedStatuses.FirstOrDefault(s => s.Kind == FrameworkKind.MetamodSource);
        var targetStatus = installedStatuses.FirstOrDefault(s => s.Kind == targetKind);
        var deps = GetDependencies(targetKind.ToComponentKind());

        if (installation is null || !File.Exists(installation.Executable))
        {
            return new DependencyEvaluationResult(
                ComponentCompatibilityState.DependencyMissing,
                "Base CS2 não verificada ou executável cs2.exe ausente.",
                deps);
        }

        switch (targetKind)
        {
            case FrameworkKind.MetamodSource:
                if (targetStatus?.IsInstalled == true && !targetStatus.GameInfoConfigured)
                {
                    return new DependencyEvaluationResult(
                        ComponentCompatibilityState.Warning,
                        "Metamod instalado mas gameinfo.gi requer reparação de SearchPaths.",
                        deps);
                }
                return new DependencyEvaluationResult(
                    ComponentCompatibilityState.Compatible,
                    candidateRelease?.PluginApiVersion is int api
                        ? $"Compatível (Metamod PLAPI {api})."
                        : "Metamod:Source compatível.",
                    deps);

            case FrameworkKind.CounterStrikeSharp:
                if (mm?.IsInstalled != true)
                {
                    return new DependencyEvaluationResult(
                        ComponentCompatibilityState.DependencyMissing,
                        "Requer Metamod:Source instalado antes do CounterStrikeSharp.",
                        deps);
                }

                if (!mm.GameInfoConfigured)
                {
                    return new DependencyEvaluationResult(
                        ComponentCompatibilityState.Warning,
                        "Metamod presente no disco mas ainda não registado em gameinfo.gi.",
                        deps);
                }

                int? effectiveMmApi = pendingMetamodRelease?.PluginApiVersion
                    ?? mm.InstalledPluginApi
                    ?? mm.AvailablePluginApi;
                int? cssRequiredApi = candidateRelease?.PluginApiVersion
                    ?? targetStatus?.AvailablePluginApi;

                if (effectiveMmApi.HasValue && cssRequiredApi.HasValue && effectiveMmApi.Value != cssRequiredApi.Value)
                {
                    return new DependencyEvaluationResult(
                        ComponentCompatibilityState.Incompatible,
                        $"Incompatibilidade de API Metamod: CounterStrikeSharp espera PLAPI {cssRequiredApi.Value}, Metamod usa PLAPI {effectiveMmApi.Value}.",
                        deps);
                }

                string variantMsg = candidateRelease?.RuntimeVariant == CssRuntimeVariant.WithoutRuntime
                    ? "Variante without-runtime (.NET no sistema)."
                    : "Variante with-runtime (isolada).";
                return new DependencyEvaluationResult(
                    ComponentCompatibilityState.Compatible,
                    effectiveMmApi.HasValue ? $"Compatível com Metamod PLAPI {effectiveMmApi.Value}. {variantMsg}" : variantMsg,
                    deps);

            case FrameworkKind.Cs2Fixes:
                if (mm?.IsInstalled != true)
                {
                    return new DependencyEvaluationResult(
                        ComponentCompatibilityState.DependencyMissing,
                        "Extensão opcional CS2Fixes requer Metamod:Source instalado.",
                        deps);
                }

                if (targetStatus?.HasCompatibilityWarning == true)
                {
                    return new DependencyEvaluationResult(
                        ComponentCompatibilityState.Warning,
                        targetStatus.StatusMessage,
                        deps);
                }

                return new DependencyEvaluationResult(
                    ComponentCompatibilityState.Compatible,
                    "Extensão opcional CS2Fixes compatível com Metamod.",
                    deps);

            default:
                return new DependencyEvaluationResult(ComponentCompatibilityState.Unknown, "Componente desconhecido.", deps);
        }
    }

    private static int[] ParseNumericParts(string version, out string? prerelease)
    {
        prerelease = null;
        var m = VersionRegex().Match(version);
        if (m.Success)
        {
            prerelease = m.Groups["pre"].Success ? m.Groups["pre"].Value : null;
            return m.Groups["nums"].Value
                .Split(['.', '_'], StringSplitOptions.RemoveEmptyEntries)
                .Select(s => int.TryParse(s, out int n) ? n : 0)
                .ToArray();
        }

        // Fallback for tags like "build-1494" or "git1494"
        var matches = DigitsRegex().Matches(version);
        if (matches.Count > 0)
        {
            return matches.Select(x => int.TryParse(x.Value, out int n) ? n : 0).ToArray();
        }
        return [0];
    }

    private static int ExtractLastInt(string text)
    {
        var matches = DigitsRegex().Matches(text);
        if (matches.Count == 0) return -1;
        return int.TryParse(matches[^1].Value, out int v) ? v : -1;
    }
}
