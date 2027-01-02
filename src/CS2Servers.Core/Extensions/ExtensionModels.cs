namespace CS2Servers.Core.Extensions;

public enum FrameworkKind
{
    MetamodSource,
    CounterStrikeSharp,
    Cs2Fixes
}

public sealed record HttpCacheStats(
    long RequestsSent,
    long CacheHits304,
    long RateLimitHits);

public enum CssRuntimeVariant
{
    Unknown,
    WithRuntime,
    WithoutRuntime
}

public sealed record FrameworkSnapshotInfo(
    FrameworkKind Kind,
    string SnapshotDirectory,
    string CsgoDirectory,
    string AddonsDirectory,
    IReadOnlyDictionary<string, string> FileHashesSha256,
    DateTimeOffset CreatedAtUtc);

public sealed record FrameworkReleaseInfo(
    FrameworkKind Kind,
    string Version,
    string AssetName,
    string DownloadUrl,
    string? Sha256,
    int? PluginApiVersion,
    string CompatibilityNote,
    CssRuntimeVariant RuntimeVariant = CssRuntimeVariant.Unknown);

public enum ExtensionCheckOutcome
{
    NotChecked,
    UpToDate,
    UpdateAvailable,
    Failed
}

public sealed record FrameworkVerificationRecord(
    FrameworkKind Kind,
    string BaseRoot,
    bool WasInstalled,
    string? InstalledVersionAtCheck,
    string? AvailableVersion,
    int? AvailablePluginApi,
    ExtensionCheckOutcome Outcome,
    DateTimeOffset CheckedAtUtc,
    string? ErrorMessage = null,
    FrameworkReleaseInfo? ReleaseInfo = null);

public sealed record FrameworkStatus(
    FrameworkKind Kind,
    string DisplayName,
    string OfficialUrl,
    string Repository,
    bool IsInstalled,
    string? InstalledVersion,
    string? AvailableVersion,
    int? InstalledPluginApi,
    int? AvailablePluginApi,
    IReadOnlyList<string> Dependencies,
    bool GameInfoConfigured,
    bool HasCompatibilityWarning,
    string StatusMessage,
    string InstallPath,
    PluginServerLoadState ServerLoadState = PluginServerLoadState.Unknown,
    string ServerLoadDetail = "Estado no servidor não consultado (use Verificar no servidor).",
    DateTimeOffset? LastCheckedAtUtc = null,
    ExtensionCheckOutcome CheckOutcome = ExtensionCheckOutcome.NotChecked,
    string? CheckErrorMessage = null)
{
    public string InstalledLabel => IsInstalled
        ? (string.IsNullOrWhiteSpace(InstalledVersion) ? "Instalado (versão desconhecida)" : InstalledVersion)
        : "Não instalado";

    public string AvailableLabel => string.IsNullOrWhiteSpace(AvailableVersion) ? "Não consultado" : AvailableVersion;

    public string ServerLoadLabel => ServerLoadState switch
    {
        PluginServerLoadState.ConfirmedLoaded => "Carregado no servidor",
        PluginServerLoadState.FailedToLoad => "Falha de carregamento",
        PluginServerLoadState.ConfirmedNotLoaded => IsInstalled ? "Não carregado no servidor" : "Não instalado",
        _ when !IsInstalled => "Não instalado",
        _ when HasCompatibilityWarning || (InstalledPluginApi is null && AvailablePluginApi is null) => "Instalado · Compatibilidade desconhecida",
        _ => "Instalado (não confirmado no servidor)"
    };
}

public enum PluginSourceKind
{
    SharedBase,
    LocalZip,
    GitHubRelease
}

public enum PluginServerLoadState
{
    Unknown,
    Loading,
    ConfirmedLoaded,
    ConfirmedNotLoaded,
    FailedToLoad
}

public enum PluginUpdatePolicy
{
    Manual,
    Automatic,
    Pinned
}

public enum PluginOperationalState
{
    Installed,
    Loading,
    Loaded,
    Disabled,
    UpToDate,
    UpdateAvailable,
    AwaitingMaintenance,
    MissingDependency,
    Incompatible,
    LoadFailed,
    Unknown
}

public enum PluginInputKind
{
    GitHubRepository,
    GitHubReleaseTag,
    GitHubAssetZip,
    DirectAssetZip,
    LocalZip,
    Invalid
}

public enum PluginCompatibilityStatus
{
    Compatible,
    IncompatibleWebApp,
    IncompatibleSourceOnly,
    IncompatibleNoAssets,
    IncompatibleDangerousPackage,
    IncompatibleNoCompiledPlugin,
    Unknown
}

public sealed record PluginVersionHistoryEntry(
    string ReleaseVersion,
    string? InternalDllVersion,
    string? AssetName,
    string? PackageSha256,
    PluginSourceKind SourceKind,
    string SourceReference,
    DateTimeOffset InstalledAtUtc,
    string? BackupDirectory = null);

public sealed record ParsedPluginSource(
    PluginInputKind InputKind,
    string RawInput,
    string NormalizedSource,
    string? GitHubRepository,
    string? ReleaseTag,
    string? AssetName,
    string? DirectDownloadUrl,
    string? LocalFilePath,
    string? ErrorMessage)
{
    public bool IsValid => InputKind != PluginInputKind.Invalid && string.IsNullOrEmpty(ErrorMessage);
}

public sealed record GitHubReleaseAssetInfo(
    string Name,
    string DownloadUrl,
    long SizeBytes,
    string? Sha256Digest,
    string ContentType);

public sealed record GitHubReleaseSummary(
    string TagName,
    string NormalizedVersion,
    string ReleaseName,
    bool IsPrerelease,
    bool IsDraft,
    DateTimeOffset? PublishedAtUtc,
    string HtmlUrl,
    IReadOnlyList<GitHubReleaseAssetInfo> CompatibleZipAssets,
    IReadOnlyList<GitHubReleaseAssetInfo> AllAssets)
{
    public GitHubReleaseAssetInfo? PreferredAsset => CompatibleZipAssets.FirstOrDefault();
    public bool HasCompatibleAsset => PreferredAsset is not null;
}

public sealed record CompanionRepositorySuggestion(
    string Repository,
    string OfficialUrl,
    string Reason);

public sealed record PluginDependencyReport(
    bool AllSatisfied,
    bool MetamodInstalled,
    bool GameInfoConfigured,
    bool CounterStrikeSharpInstalled,
    string? InstalledCssVersion,
    string? RequiredCssApiVersion,
    IReadOnlyList<string> MissingOrBrokenItems,
    IReadOnlyList<string> RepairActions)
{
    public string SummaryText => AllSatisfied
        ? "Dependências satisfeitas (Metamod:Source, gameinfo.gi e CounterStrikeSharp prontos)."
        : "Dependências em falta: " + string.Join("; ", MissingOrBrokenItems);
}

public sealed record PluginInspectionResult(
    ParsedPluginSource Source,
    bool IsCompatible,
    PluginCompatibilityStatus CompatibilityStatus,
    string CompatibilityReason,
    string? ProjectName,
    string? Author,
    string? Description,
    string? OfficialRepositoryUrl,
    string? PrimaryLanguage,
    IReadOnlyList<string> Topics,
    IReadOnlyList<GitHubReleaseSummary> AvailableReleases,
    GitHubReleaseSummary? SelectedRelease,
    GitHubReleaseAssetInfo? SelectedAsset,
    CompanionRepositorySuggestion? CompanionSuggestion,
    IReadOnlyList<string> Dependencies,
    bool FromHttpCache,
    string? CacheETag);

public enum PluginScopeKind
{
    LegacyShared,
    Global,
    PerInstance
}

public sealed record PluginScopeSelection(
    PluginScopeKind Scope,
    IReadOnlyList<string> TargetInstanceIds)
{
    public static PluginScopeSelection Global { get; } = new(PluginScopeKind.Global, []);

    public static PluginScopeSelection ForInstances(IEnumerable<string> instanceIds) =>
        new(
            PluginScopeKind.PerInstance,
            instanceIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToArray());

    public string ToDisplayLabel() => Scope switch
    {
        PluginScopeKind.Global => "Global",
        PluginScopeKind.PerInstance when TargetInstanceIds.Count == 1 => $"Instância: {TargetInstanceIds[0]}",
        PluginScopeKind.PerInstance => $"{TargetInstanceIds.Count} instância(s)",
        _ => "Legado (por migrar)"
    };
}

public sealed record PluginScopeImpactReport(
    PluginDependencyReport Dependencies,
    PluginScopeKind TargetScope,
    IReadOnlyList<string> AffectedInstanceIds,
    IReadOnlyList<string> ActiveInstancesRequiringRestart,
    IReadOnlyList<string> UnaffectedActiveInstanceIds,
    bool RequiresSharedBaseMaintenance,
    string Summary);

public sealed record InstalledPluginInfo(
    string Id,
    string Name,
    string Framework,
    string Version,
    string Author,
    string Description,
    IReadOnlyList<string> Dependencies,
    PluginSourceKind SourceKind,
    string? SourceReference,
    bool IsEnabled,
    string DirectoryPath,
    bool HasMissingDependency,
    string? CompatibilityWarning,
    PluginServerLoadState ServerLoadState,
    string ServerLoadDetail,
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
    IReadOnlyList<PluginVersionHistoryEntry>? VersionHistory = null,
    bool AwaitingMaintenance = false,
    bool IsIncompatible = false,
    string? PinnedVersion = null,
    PluginUpdateQueueState? ActiveQueueState = null,
    string? QueueStatusDetail = null,
    bool IsQuarantined = false,
    string? QuarantineReason = null,
    ExtensionCheckOutcome CheckOutcome = ExtensionCheckOutcome.NotChecked,
    string? CheckErrorMessage = null,
    PluginScopeKind Scope = PluginScopeKind.LegacyShared,
    string? TargetInstanceId = null,
    string? ConfigDirectoryPath = null)
{
    public bool IsLegacyUnmigrated => Scope == PluginScopeKind.LegacyShared;

    public string ScopeDisplayLabel => Scope switch
    {
        PluginScopeKind.Global => "Global",
        PluginScopeKind.PerInstance when !string.IsNullOrWhiteSpace(TargetInstanceId) => $"Instância: {TargetInstanceId}",
        PluginScopeKind.PerInstance => "Por instância",
        _ => "Legado (por migrar)"
    };

    public bool AppliesToInstance(string instanceId)
    {
        switch (Scope)
        {
            case PluginScopeKind.Global:
            case PluginScopeKind.LegacyShared:
                return true;
            case PluginScopeKind.PerInstance:
                if (string.IsNullOrWhiteSpace(TargetInstanceId) || string.IsNullOrWhiteSpace(instanceId))
                    return false;
                if (string.Equals(TargetInstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
                    return true;
                try
                {
                    return string.Equals(
                        InstancePluginRuntimeMaterializer.SanitizeInstanceId(TargetInstanceId),
                        InstancePluginRuntimeMaterializer.SanitizeInstanceId(instanceId),
                        StringComparison.OrdinalIgnoreCase);
                }
                catch (ArgumentException)
                {
                    return false;
                }
            default:
                return false;
        }
    }

    public string DisplayVersion
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(InstalledRelease))
                return PluginSourceResolver.NormalizeDisplayVersion(InstalledRelease);
            string normalized = PluginSourceResolver.NormalizeDisplayVersion(Version);
            return string.IsNullOrWhiteSpace(normalized) ? Version : normalized;
        }
    }

    public bool HasUpdateAvailable =>
        !string.IsNullOrWhiteSpace(LatestAvailableVersion) &&
        UpdatePolicy != PluginUpdatePolicy.Pinned &&
        PluginSourceResolver.TryCompareVersionsSafely(LatestAvailableVersion, DisplayVersion, out int cmp) &&
        cmp > 0;

    public PluginOperationalState OperationalState
    {
        get
        {
            if (IsIncompatible) return PluginOperationalState.Incompatible;
            if (!IsEnabled) return PluginOperationalState.Disabled;
            if (AwaitingMaintenance || ActiveQueueState == PluginUpdateQueueState.AwaitingMaintenance)
                return PluginOperationalState.AwaitingMaintenance;
            if (HasMissingDependency) return PluginOperationalState.MissingDependency;
            if (ServerLoadState == PluginServerLoadState.FailedToLoad || IsQuarantined) return PluginOperationalState.LoadFailed;
            if (ServerLoadState == PluginServerLoadState.Loading) return PluginOperationalState.Loading;
            if (HasUpdateAvailable) return PluginOperationalState.UpdateAvailable;
            if (ServerLoadState == PluginServerLoadState.ConfirmedLoaded) return PluginOperationalState.Loaded;
            if (!string.IsNullOrWhiteSpace(LatestAvailableVersion) && LastCheckedUtc.HasValue)
                return PluginOperationalState.UpToDate;
            if (string.Equals(Version, "Desconhecida", StringComparison.OrdinalIgnoreCase) &&
                SourceKind == PluginSourceKind.SharedBase &&
                ServerLoadState == PluginServerLoadState.Unknown)
                return PluginOperationalState.Unknown;
            return PluginOperationalState.Installed;
        }
    }

    public string OperationalStateLabel => OperationalState switch
    {
        PluginOperationalState.Loading => "A carregar",
        PluginOperationalState.Loaded => "Carregado",
        PluginOperationalState.Disabled => "Desativado",
        PluginOperationalState.UpToDate => "Atualizado",
        PluginOperationalState.UpdateAvailable => "Atualização disponível",
        PluginOperationalState.AwaitingMaintenance => "Aguardando manutenção",
        PluginOperationalState.MissingDependency => "Dependência ausente",
        PluginOperationalState.Incompatible => "Incompatível",
        PluginOperationalState.LoadFailed => "Falha de carregamento",
        PluginOperationalState.Unknown => "Estado desconhecido",
        _ => "Instalado"
    };

    public string UpdatePolicyLabel => UpdatePolicy switch
    {
        PluginUpdatePolicy.Automatic => "Atualização automática: Ativa",
        PluginUpdatePolicy.Pinned => string.IsNullOrWhiteSpace(PinnedVersion)
            ? "Versão fixa (auto-update desligado)"
            : $"Versão fixa (v{PinnedVersion})",
        _ => "Atualização automática: Manual"
    };

    public string EnabledLabel => IsEnabled ? "Ativo na base" : "Desativado na base";

    public string ServerStateLabel => ServerLoadState switch
    {
        PluginServerLoadState.Loading => "A carregar no servidor",
        PluginServerLoadState.ConfirmedLoaded => "Carregado no servidor",
        PluginServerLoadState.ConfirmedNotLoaded => "Não carregado no servidor",
        PluginServerLoadState.FailedToLoad => "Falha de carregamento",
        _ => "Estado desconhecido"
    };
}

public sealed record ExtensionHistoryEntry(
    DateTimeOffset TimestampUtc,
    string Operation,
    string Target,
    string Status,
    string Message,
    string? ScopeLabel = null,
    IReadOnlyList<string>? AffectedInstanceIds = null);

public enum PluginConfigFormat
{
    Json,
    Cfg,
    Ini,
    Toml
}

public sealed record PluginConfigFileInfo(
    string FilePath,
    string RelativePath,
    PluginConfigFormat Format,
    bool HasBackup,
    PluginScopeKind Scope = PluginScopeKind.LegacyShared,
    string? TargetInstanceId = null);
