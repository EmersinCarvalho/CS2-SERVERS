using System.IO;
using System.Windows.Media;
using CS2Servers.Core.Extensions;

namespace CS2Servers.Desktop.ViewModels;

public enum ExtensionComponentCategory
{
    Framework = 0,
    Extension = 1,
    Plugin = 2
}

public enum ExtensionVersionState
{
    NotInstalled,
    Unverified,
    UpToDate,
    UpdateAvailable,
    Disabled,
    AwaitingMaintenance,
    Failure
}

/// <summary>
/// Unified view-item representing a Framework, Extension (e.g. CS2Fixes), or Plugin
/// inside the compact list &amp; details panel of "Plugins e Extensões".
/// Strictly distinguishes disk/version verification state from live RCON server load state
/// and never shows "Atualizado" before a verification check has occurred.
/// </summary>
public sealed class ExtensionComponentItem
{
    private static readonly SolidColorBrush BrushSuccess = Freeze(0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush BrushSuccessBg = Freeze(0x1F, 0x34, 0xD3, 0x99);
    private static readonly SolidColorBrush BrushWarning = Freeze(0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush BrushWarningBg = Freeze(0x1F, 0xFB, 0xBF, 0x24);
    private static readonly SolidColorBrush BrushError = Freeze(0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush BrushErrorBg = Freeze(0x1F, 0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush BrushInfo = Freeze(0x60, 0xA5, 0xFA);
    private static readonly SolidColorBrush BrushInfoBg = Freeze(0x1F, 0x60, 0xA5, 0xFA);
    private static readonly SolidColorBrush BrushAccent = Freeze(0x5E, 0xEA, 0xD4);
    private static readonly SolidColorBrush BrushAccentBg = Freeze(0x1E, 0x5E, 0xEA, 0xD4);
    private static readonly SolidColorBrush BrushMuted = Freeze(0x94, 0xA3, 0xB8);
    private static readonly SolidColorBrush BrushMutedBg = Freeze(0x1A, 0x94, 0xA3, 0xB8);

    private static SolidColorBrush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush Freeze(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public ExtensionComponentItem(
        FrameworkStatus framework,
        string? associatedInstancesText = null,
        string? configSummaryText = null)
    {
        Framework = framework;
        Category = framework.Kind == FrameworkKind.Cs2Fixes
            ? ExtensionComponentCategory.Extension
            : ExtensionComponentCategory.Framework;
        Id = $"fw:{framework.Kind}";
        Name = framework.DisplayName;
        CategoryLabel = Category == ExtensionComponentCategory.Extension ? "Extensão" : "Framework";
        IconGlyph = framework.Kind switch
        {
            FrameworkKind.MetamodSource => "MM",
            FrameworkKind.CounterStrikeSharp => "C#",
            FrameworkKind.Cs2Fixes => "FX",
            _ => "FW"
        };
        IconForeground = Category == ExtensionComponentCategory.Extension ? BrushInfo : BrushAccent;
        IconBackground = Category == ExtensionComponentCategory.Extension ? BrushInfoBg : BrushAccentBg;

        Author = framework.Kind switch
        {
            FrameworkKind.MetamodSource => "AlliedModders",
            FrameworkKind.CounterStrikeSharp => "roflmuffin",
            FrameworkKind.Cs2Fixes => "Source2ZE",
            _ => "Comunidade CS2"
        };
        Repository = framework.Repository;
        OfficialUrl = framework.OfficialUrl;
        DirectoryPath = framework.InstallPath;
        OriginLabel = string.IsNullOrWhiteSpace(framework.Repository)
            ? "GitHub oficial"
            : $"GitHub oficial · {framework.Repository}";
        ScopeLabel = "Base CS2 partilhada V2";
        ScopeDetail = "Partilhado por todas as instâncias ligadas a esta base CS2. Alterações exigem paragem controlada.";
        AssociatedInstancesText = string.IsNullOrWhiteSpace(associatedInstancesText)
            ? "Todas as instâncias da base V2"
            : associatedInstancesText!;
        ConfigSummaryText = !string.IsNullOrWhiteSpace(configSummaryText)
            ? configSummaryText!
            : framework.Kind switch
            {
                FrameworkKind.MetamodSource => framework.IsInstalled
                    ? (framework.GameInfoConfigured ? "gameinfo.gi configurado" : "gameinfo.gi sem registo do Metamod")
                    : "Será registado em gameinfo.gi ao instalar",
                FrameworkKind.CounterStrikeSharp => framework.IsInstalled
                    ? "Runtime em addons/counterstrikesharp"
                    : "Configuração criada ao instalar",
                FrameworkKind.Cs2Fixes => framework.IsInstalled
                    ? "Ficheiros em addons/cs2fixes/cfg"
                    : "Configuração criada ao instalar",
                _ => "Sem ficheiros de configuração detetados"
            };
        CanRepairGameInfo = framework.Kind == FrameworkKind.MetamodSource && framework.IsInstalled && !framework.GameInfoConfigured;
        CanConfigure = framework.Kind == FrameworkKind.Cs2Fixes && framework.IsInstalled;

        Description = framework.Kind switch
        {
            FrameworkKind.MetamodSource => "Carregador base de plugins nativos para Source 2 / CS2.",
            FrameworkKind.CounterStrikeSharp => "Runtime .NET gerido sobre Metamod para plugins C#.",
            FrameworkKind.Cs2Fixes => "Extensão comunitária opcional para Metamod no CS2.",
            _ => "Componente base compatível com CS2."
        };
        Dependencies = framework.Dependencies;

        IsInstalled = framework.IsInstalled;
        IsEnabled = framework.IsInstalled;
        InstalledVersion = framework.IsInstalled
            ? (string.IsNullOrWhiteSpace(framework.InstalledVersion) ? "Desconhecida" : framework.InstalledLabel)
            : "—";
        bool fwCheckFailed = framework.CheckOutcome == ExtensionCheckOutcome.Failed;
        LatestVersion = fwCheckFailed
            ? "Falha na verificação"
            : (string.IsNullOrWhiteSpace(framework.AvailableVersion) ? "Não verificado" : framework.AvailableLabel);
        HasUpdateAvailable = !fwCheckFailed
            && framework.IsInstalled
            && !string.IsNullOrWhiteSpace(framework.AvailableVersion)
            && !string.IsNullOrWhiteSpace(framework.InstalledVersion)
            && !string.Equals(framework.InstalledVersion.Trim(), framework.AvailableVersion.Trim(), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(framework.InstalledLabel.Trim(), framework.AvailableLabel.Trim(), StringComparison.OrdinalIgnoreCase);

        IsQuarantined = false;
        HasFailure = fwCheckFailed || framework.HasCompatibilityWarning || framework.ServerLoadState == PluginServerLoadState.FailedToLoad;
        ServerLoadState = framework.ServerLoadState;
        ServerLoadLabel = MapServerLoadLabel(framework.ServerLoadState);
        ServerLoadBrush = MapServerLoadBrush(framework.ServerLoadState);
        ServerLoadDetail = framework.ServerLoadDetail;
        ShortRconTag = MapShortRconTag(framework.ServerLoadState);
        HasRconIndicator = !string.IsNullOrEmpty(ShortRconTag);

        (VersionState, InstallStateLabel, InstallStateBrush, InstallStateBg) = ResolveFrameworkState(framework, HasUpdateAvailable);
        (UpdateColumnText, UpdateColumnBrush) = ResolveUpdateColumn(
            isInstalled: IsInstalled,
            hasUpdate: HasUpdateAvailable,
            checkFailed: fwCheckFailed,
            versionState: VersionState,
            latestVersion: LatestVersion,
            hasRemoteVersion: !string.IsNullOrWhiteSpace(framework.AvailableVersion),
            hasRepo: true,
            isPlugin: false);

        LastCheckedText = framework.LastCheckedAtUtc.HasValue
            ? (fwCheckFailed
                ? $"{framework.LastCheckedAtUtc.Value.LocalDateTime:g} (falhou)"
                : framework.LastCheckedAtUtc.Value.LocalDateTime.ToString("g"))
            : (!string.IsNullOrWhiteSpace(framework.AvailableVersion) ? "Verificado nesta sessão" : "Não verificado");
        AutoUpdateLabel = "Manual (verificação oficial)";
        AutoUpdateBrush = BrushMuted;
        HasAutoUpdateActive = false;
        InternalDllVersion = null;
        AssetUsed = null;
        PackageSha256 = null;

        PrimaryActionLabel = !IsInstalled
            ? "Instalar"
            : (HasUpdateAvailable ? "Atualizar" : (VersionState == ExtensionVersionState.Unverified || fwCheckFailed ? "Verificar" : "Detalhes"));
        IsPrimaryActionHighlighted = !IsInstalled || HasUpdateAvailable;
        IsPrimaryActionEnabled = true;
        SecondaryActionLabel = CanConfigure ? "Configurar" : "Detalhes";
        IsSecondaryActionEnabled = true;
        HasPreviousBackup = false;
        PreviousBackupVersion = null;
        HasPendingQueueItem = false;

        ErrorOrWarningText = ResolveFrameworkErrorOrWarning(framework);
        HasErrorOrWarning = !string.IsNullOrWhiteSpace(ErrorOrWarningText);
        DiagnosticSummary = HasErrorOrWarning ? ErrorOrWarningText! : framework.ServerLoadDetail;
        DiagnosticBrush = HasFailure ? BrushError : (framework.HasCompatibilityWarning ? BrushWarning : BrushMuted);
    }

    public ExtensionComponentItem(
        InstalledPluginInfo plugin,
        string? associatedInstancesText = null,
        string? configSummaryText = null)
    {
        Plugin = plugin;
        Category = ExtensionComponentCategory.Plugin;
        Id = plugin.Id;
        Name = plugin.Name;
        CategoryLabel = "Plugin";
        IconGlyph = plugin.Framework.Equals("Metamod", StringComparison.OrdinalIgnoreCase) ? "MM" : "PL";
        IconForeground = plugin.Framework.Equals("Metamod", StringComparison.OrdinalIgnoreCase) ? BrushAccent : BrushInfo;
        IconBackground = plugin.Framework.Equals("Metamod", StringComparison.OrdinalIgnoreCase) ? BrushAccentBg : BrushInfoBg;

        Author = string.IsNullOrWhiteSpace(plugin.Author) ? "Desconhecido" : plugin.Author;
        Repository = plugin.GitHubRepository;
        OfficialUrl = plugin.OfficialRepoUrl ?? (!string.IsNullOrWhiteSpace(plugin.GitHubRepository) ? $"https://github.com/{plugin.GitHubRepository}" : null);
        DirectoryPath = plugin.DirectoryPath;
        OriginLabel = plugin.SourceKind switch
        {
            PluginSourceKind.GitHubRelease when !string.IsNullOrWhiteSpace(plugin.GitHubRepository) => $"GitHub · {plugin.GitHubRepository}",
            PluginSourceKind.LocalZip => string.IsNullOrWhiteSpace(plugin.SourceReference) ? "Ficheiro ZIP local" : $"ZIP local · {plugin.SourceReference}",
            _ => !string.IsNullOrWhiteSpace(plugin.GitHubRepository) ? $"GitHub · {plugin.GitHubRepository}" : "Base CS2 local"
        };
        ScopeLabel = "Base CS2 partilhada V2";
        ScopeDetail = "Partilhado por todas as instâncias ligadas a esta base CS2. Alterações exigem paragem controlada.";
        AssociatedInstancesText = string.IsNullOrWhiteSpace(associatedInstancesText)
            ? "Todas as instâncias da base V2"
            : associatedInstancesText!;
        ConfigSummaryText = string.IsNullOrWhiteSpace(configSummaryText)
            ? "Abrir editor para pesquisar ficheiros CFG/JSON/INI/TOML"
            : configSummaryText!;
        CanRepairGameInfo = false;
        CanConfigure = true;

        Description = string.IsNullOrWhiteSpace(plugin.Description) ? "Plugin instalado na base CS2 partilhada." : plugin.Description;
        Dependencies = plugin.Dependencies;

        IsInstalled = true;
        IsEnabled = plugin.IsEnabled;
        InstalledVersion = plugin.DisplayVersion == "Desconhecida" ? "v?" : $"v{plugin.DisplayVersion}";
        bool pluginCheckFailed = plugin.CheckOutcome == ExtensionCheckOutcome.Failed;
        LatestVersion = pluginCheckFailed
            ? "Falha na verificação"
            : (!string.IsNullOrWhiteSpace(plugin.LatestAvailableVersion)
                ? $"v{plugin.LatestAvailableVersion!.TrimStart('v', 'V')}"
                : (HasRepository ? "Não verificado" : "Local"));
        HasUpdateAvailable = !pluginCheckFailed && plugin.HasUpdateAvailable;
        IsQuarantined = plugin.IsQuarantined;
        HasFailure = pluginCheckFailed
            || plugin.IsQuarantined
            || plugin.IsIncompatible
            || plugin.HasMissingDependency
            || plugin.ServerLoadState == PluginServerLoadState.FailedToLoad;

        ServerLoadState = plugin.ServerLoadState;
        ServerLoadLabel = MapServerLoadLabel(plugin.ServerLoadState);
        ServerLoadBrush = MapServerLoadBrush(plugin.ServerLoadState);
        ServerLoadDetail = plugin.ServerLoadDetail;
        ShortRconTag = MapShortRconTag(plugin.ServerLoadState);
        HasRconIndicator = !string.IsNullOrEmpty(ShortRconTag);

        (VersionState, InstallStateLabel, InstallStateBrush, InstallStateBg) = ResolvePluginState(plugin);
        (UpdateColumnText, UpdateColumnBrush) = ResolveUpdateColumn(
            isInstalled: true,
            hasUpdate: HasUpdateAvailable,
            checkFailed: pluginCheckFailed,
            versionState: VersionState,
            latestVersion: LatestVersion,
            hasRemoteVersion: !string.IsNullOrWhiteSpace(plugin.LatestAvailableVersion),
            hasRepo: HasRepository,
            isPlugin: true);

        LastCheckedText = plugin.LastCheckedUtc.HasValue
            ? (pluginCheckFailed
                ? $"{plugin.LastCheckedUtc.Value.LocalDateTime:g} (falhou)"
                : plugin.LastCheckedUtc.Value.LocalDateTime.ToString("g"))
            : "Não verificado";

        HasAutoUpdateActive = plugin.UpdatePolicy == PluginUpdatePolicy.Automatic;
        AutoUpdateLabel = plugin.UpdatePolicy switch
        {
            PluginUpdatePolicy.Automatic => "Ativa",
            PluginUpdatePolicy.Pinned => string.IsNullOrWhiteSpace(plugin.PinnedVersion) ? "Versão fixa" : $"Fixa (v{plugin.PinnedVersion})",
            _ => "Manual"
        };
        AutoUpdateBrush = plugin.UpdatePolicy switch
        {
            PluginUpdatePolicy.Automatic => BrushSuccess,
            PluginUpdatePolicy.Pinned => BrushAccent,
            _ => BrushMuted
        };

        InternalDllVersion = plugin.InternalDllVersion;
        AssetUsed = plugin.AssetUsed;
        PackageSha256 = plugin.PackageSha256;

        CanUpdateNow = HasRepository && plugin.UpdatePolicy != PluginUpdatePolicy.Pinned;
        PrimaryActionLabel = HasUpdateAvailable
            ? "Atualizar"
            : (HasRepository && plugin.UpdatePolicy != PluginUpdatePolicy.Pinned && (VersionState == ExtensionVersionState.Unverified || pluginCheckFailed)
                ? "Verificar"
                : "Configurar");
        IsPrimaryActionHighlighted = HasUpdateAvailable;
        IsPrimaryActionEnabled = true;
        SecondaryActionLabel = "Configurar";
        IsSecondaryActionEnabled = true;

        var prevBackup = plugin.VersionHistory?.LastOrDefault(v => !string.IsNullOrWhiteSpace(v.BackupDirectory) && Directory.Exists(v.BackupDirectory));
        HasPreviousBackup = prevBackup is not null;
        PreviousBackupVersion = prevBackup?.ReleaseVersion;
        HasPendingQueueItem = plugin.ActiveQueueState is { } qs && !qs.IsTerminal();

        ErrorOrWarningText = ResolvePluginErrorOrWarning(plugin);
        HasErrorOrWarning = !string.IsNullOrWhiteSpace(ErrorOrWarningText);
        DiagnosticSummary = HasErrorOrWarning ? ErrorOrWarningText! : plugin.ServerLoadDetail;
        DiagnosticBrush = plugin.IsQuarantined || plugin.IsIncompatible || plugin.ServerLoadState == PluginServerLoadState.FailedToLoad
            ? BrushError
            : (HasErrorOrWarning ? BrushWarning : BrushMuted);
    }

    public FrameworkStatus? Framework { get; }
    public InstalledPluginInfo? Plugin { get; }

    public ExtensionComponentCategory Category { get; }
    public int SortGroup => (int)Category;
    public string Id { get; }
    public string Name { get; }
    public string CategoryLabel { get; }
    public string IconGlyph { get; }
    public Brush IconForeground { get; }
    public Brush IconBackground { get; }
    public string Author { get; }
    public string? Repository { get; }
    public string? OfficialUrl { get; }
    public string? DirectoryPath { get; }
    public string OriginLabel { get; }
    public string ScopeLabel { get; }
    public string ScopeDetail { get; }
    public string AssociatedInstancesText { get; }
    public string ConfigSummaryText { get; }
    public string Description { get; }
    public IReadOnlyList<string> Dependencies { get; }
    public string DependenciesText => Dependencies.Count == 0 ? "Nenhuma declarada" : string.Join(", ", Dependencies);

    public bool IsFrameworkOrExtension => Framework is not null;
    public bool IsPlugin => Plugin is not null;
    public bool HasRepository => !string.IsNullOrWhiteSpace(Repository);
    public bool HasOfficialUrl => !string.IsNullOrWhiteSpace(OfficialUrl);
    public bool HasDirectory => !string.IsNullOrWhiteSpace(DirectoryPath) && Directory.Exists(DirectoryPath);
    public bool IsInstalled { get; }
    public bool IsEnabled { get; }
    public bool HasUpdateAvailable { get; }
    public bool HasAutoUpdateActive { get; }
    public bool IsQuarantined { get; }
    public bool HasFailure { get; }
    public bool CanUpdateNow { get; }
    public bool CanRepairGameInfo { get; }
    public bool CanConfigure { get; }
    public bool HasPreviousBackup { get; }
    public string? PreviousBackupVersion { get; }
    public bool HasPendingQueueItem { get; }

    public string InstalledVersion { get; }
    public string LatestVersion { get; }
    public string LastCheckedText { get; }
    public string? InternalDllVersion { get; }
    public string? AssetUsed { get; }
    public string? PackageSha256 { get; }
    public Brush LatestVersionBrush => HasUpdateAvailable ? BrushWarning : BrushMuted;

    public ExtensionVersionState VersionState { get; }
    public string InstallStateLabel { get; }
    public Brush InstallStateBrush { get; }
    public Brush InstallStateBg { get; }

    public string UpdateColumnText { get; }
    public Brush UpdateColumnBrush { get; }

    public PluginServerLoadState ServerLoadState { get; }
    public string ServerLoadLabel { get; }
    public Brush ServerLoadBrush { get; }
    public string ServerLoadDetail { get; }
    public string ShortRconTag { get; }
    public bool HasRconIndicator { get; }

    public string AutoUpdateLabel { get; }
    public Brush AutoUpdateBrush { get; }

    public string PrimaryActionLabel { get; }
    public bool IsPrimaryActionHighlighted { get; }
    public bool IsPrimaryActionEnabled { get; }
    public string SecondaryActionLabel { get; }
    public bool IsSecondaryActionEnabled { get; }

    public bool HasErrorOrWarning { get; }
    public string? ErrorOrWarningText { get; }
    public string DiagnosticSummary { get; }
    public Brush DiagnosticBrush { get; }

    // Tab membership helpers
    public bool BelongsToInstalledTab => IsInstalled;
    public bool BelongsToAvailableTab => !IsInstalled;
    public bool BelongsToUpdatesTab => HasUpdateAvailable
        || IsQuarantined
        || (Plugin?.ActiveQueueState is { } qs && !qs.IsTerminal());

    public bool MatchesQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        return Name.Contains(query, StringComparison.OrdinalIgnoreCase)
               || Author.Contains(query, StringComparison.OrdinalIgnoreCase)
               || CategoryLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
               || InstalledVersion.Contains(query, StringComparison.OrdinalIgnoreCase)
               || LatestVersion.Contains(query, StringComparison.OrdinalIgnoreCase)
               || InstallStateLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
               || (Repository?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
               || Description.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static (ExtensionVersionState State, string Label, Brush Fg, Brush Bg) ResolveFrameworkState(FrameworkStatus fw, bool hasUpdate)
    {
        if (!fw.IsInstalled)
            return (ExtensionVersionState.NotInstalled, "Não instalado", BrushMuted, BrushMutedBg);
        if (fw.ServerLoadState == PluginServerLoadState.FailedToLoad)
            return (ExtensionVersionState.Failure, "Falha", BrushError, BrushErrorBg);
        if (fw.HasCompatibilityWarning)
            return (ExtensionVersionState.Failure, "Falha", BrushError, BrushErrorBg);
        if (fw.CheckOutcome == ExtensionCheckOutcome.Failed)
            return (ExtensionVersionState.Failure, "Falha na verificação", BrushError, BrushErrorBg);
        if (hasUpdate)
            return (ExtensionVersionState.UpdateAvailable, "Atualização disponível", BrushWarning, BrushWarningBg);
        if (!string.IsNullOrWhiteSpace(fw.AvailableVersion))
            return (ExtensionVersionState.UpToDate, "Atualizado", BrushSuccess, BrushSuccessBg);
        return (ExtensionVersionState.Unverified, "Não verificado", BrushMuted, BrushMutedBg);
    }

    private static (ExtensionVersionState State, string Label, Brush Fg, Brush Bg) ResolvePluginState(InstalledPluginInfo p)
    {
        if (p.IsQuarantined)
            return (ExtensionVersionState.Failure, "Falha · Quarentena", BrushError, BrushErrorBg);
        if (p.IsIncompatible || p.ServerLoadState == PluginServerLoadState.FailedToLoad)
            return (ExtensionVersionState.Failure, "Falha", BrushError, BrushErrorBg);
        if (!p.IsEnabled)
            return (ExtensionVersionState.Disabled, "Desativado", BrushMuted, BrushMutedBg);
        if (p.HasMissingDependency)
            return (ExtensionVersionState.Failure, "Falha · Dependência", BrushWarning, BrushWarningBg);
        if (p.AwaitingMaintenance || p.ActiveQueueState == PluginUpdateQueueState.AwaitingMaintenance)
            return (ExtensionVersionState.AwaitingMaintenance, "Aguardando manutenção", BrushWarning, BrushWarningBg);
        if (p.CheckOutcome == ExtensionCheckOutcome.Failed)
            return (ExtensionVersionState.Failure, "Falha na verificação", BrushError, BrushErrorBg);
        if (p.HasUpdateAvailable)
            return (ExtensionVersionState.UpdateAvailable, "Atualização disponível", BrushWarning, BrushWarningBg);
        if (!string.IsNullOrWhiteSpace(p.LatestAvailableVersion) && p.LastCheckedUtc.HasValue)
            return (ExtensionVersionState.UpToDate, "Atualizado", BrushSuccess, BrushSuccessBg);
        return (ExtensionVersionState.Unverified, "Não verificado", BrushMuted, BrushMutedBg);
    }

    private static (string Text, Brush Brush) ResolveUpdateColumn(
        bool isInstalled,
        bool hasUpdate,
        bool checkFailed,
        ExtensionVersionState versionState,
        string latestVersion,
        bool hasRemoteVersion,
        bool hasRepo,
        bool isPlugin)
    {
        if (checkFailed)
            return ("Falha na verificação", BrushError);
        if (hasUpdate)
            return ($"→ {latestVersion}", BrushWarning);
        if (versionState == ExtensionVersionState.UpToDate)
            return ("Em dia", BrushSuccess);
        if (!isInstalled && hasRemoteVersion)
            return (latestVersion, BrushInfo);
        if (isPlugin && !hasRepo)
            return ("Origem local", BrushMuted);
        return ("Não verificado", BrushMuted);
    }

    private static string MapServerLoadLabel(PluginServerLoadState state) => state switch
    {
        PluginServerLoadState.ConfirmedLoaded => "Carregado no servidor",
        PluginServerLoadState.Loading => "A carregar no servidor",
        PluginServerLoadState.ConfirmedNotLoaded => "Não carregado",
        PluginServerLoadState.FailedToLoad => "Falha no servidor",
        _ => "RCON não verificado"
    };

    private static string MapShortRconTag(PluginServerLoadState state) => state switch
    {
        PluginServerLoadState.ConfirmedLoaded => "RCON OK",
        PluginServerLoadState.Loading => "A carregar",
        PluginServerLoadState.ConfirmedNotLoaded => "Não carregado",
        PluginServerLoadState.FailedToLoad => "Falha RCON",
        _ => string.Empty
    };

    private static Brush MapServerLoadBrush(PluginServerLoadState state) => state switch
    {
        PluginServerLoadState.ConfirmedLoaded => BrushSuccess,
        PluginServerLoadState.Loading or PluginServerLoadState.ConfirmedNotLoaded => BrushWarning,
        PluginServerLoadState.FailedToLoad => BrushError,
        _ => BrushMuted
    };

    private static string? ResolveFrameworkErrorOrWarning(FrameworkStatus fw)
    {
        if (fw.ServerLoadState == PluginServerLoadState.FailedToLoad)
            return fw.ServerLoadDetail;
        if (fw.CheckOutcome == ExtensionCheckOutcome.Failed && !string.IsNullOrWhiteSpace(fw.CheckErrorMessage))
            return fw.CheckErrorMessage;
        if (fw.HasCompatibilityWarning)
            return fw.StatusMessage;
        return null;
    }

    private static string? ResolvePluginErrorOrWarning(InstalledPluginInfo p)
    {
        if (p.IsQuarantined)
            return $"Em quarentena: {p.QuarantineReason ?? "Versão falhou na validação pós-atualização."}";
        if (p.ServerLoadState == PluginServerLoadState.FailedToLoad)
            return p.ServerLoadDetail;
        if (p.CheckOutcome == ExtensionCheckOutcome.Failed && !string.IsNullOrWhiteSpace(p.CheckErrorMessage))
            return p.CheckErrorMessage;
        if (p.IsIncompatible || p.HasMissingDependency || !string.IsNullOrWhiteSpace(p.CompatibilityWarning))
            return p.CompatibilityWarning ?? "Dependência ou compatibilidade com problema.";
        if (p.ActiveQueueState is { } qs && !qs.IsTerminal() && !string.IsNullOrWhiteSpace(p.QueueStatusDetail))
            return $"{qs.ToDisplayLabel()}: {p.QueueStatusDetail}";
        return null;
    }
}
