namespace CS2Servers.Core.Extensions;

public enum FrameworkKind
{
    MetamodSource,
    CounterStrikeSharp,
    Cs2Fixes
}

public sealed record FrameworkReleaseInfo(
    FrameworkKind Kind,
    string Version,
    string AssetName,
    string DownloadUrl,
    string? Sha256,
    int? PluginApiVersion,
    string CompatibilityNote);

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
    string ServerLoadDetail = "Estado no servidor não consultado (use Verificar no servidor).")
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
    ConfirmedLoaded,
    ConfirmedNotLoaded,
    FailedToLoad
}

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
    string ServerLoadDetail)
{
    public string EnabledLabel => IsEnabled ? "Ativo na base" : "Desativado na base";
    public string ServerStateLabel => ServerLoadState switch
    {
        PluginServerLoadState.ConfirmedLoaded => "Carregado no servidor",
        PluginServerLoadState.ConfirmedNotLoaded => "Não carregado no servidor",
        PluginServerLoadState.FailedToLoad => "Falha ao carregar",
        _ => "Estado no servidor desconhecido"
    };
}

public sealed record ExtensionHistoryEntry(
    DateTimeOffset TimestampUtc,
    string Operation,
    string Target,
    string Status,
    string Message);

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
    bool HasBackup);
