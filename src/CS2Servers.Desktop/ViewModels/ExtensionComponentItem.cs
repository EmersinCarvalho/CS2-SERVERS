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
        ScopeLabel = "Base partilhada";
        ScopeDetail = "Framework da base partilhada. Não suporta âmbito por instância.";
        ScopeBadgeText = "Base partilhada";
        ScopeBadgeForeground = BrushMuted;
        ScopeBadgeBackground = BrushMutedBg;
        CanonicalPath = framework.InstallPath;
        EffectiveRuntimePath = null;
        CanManageScope = false;
        PluginInstances = [];
        AssignedInstanceIds = [];
        AssignedInstanceCount = 0;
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
        InstalledVersionTooltip = InstalledVersion;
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
        CardServerStatusText = MapCardServerStatusText(framework.ServerLoadState);
        CardServerStatusBrush = MapServerLoadBrush(framework.ServerLoadState);
        CardServerStatusBackground = MapServerLoadBg(framework.ServerLoadState);
        CardServerErrorText = ResolveCardServerError(framework.ServerLoadState, framework.ServerLoadDetail);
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

        HasLastCheckedTime = framework.LastCheckedAtUtc.HasValue;
        CardLastCheckedText = HasLastCheckedTime
            ? (fwCheckFailed
                ? $"Verificado: {framework.LastCheckedAtUtc!.Value.LocalDateTime:g} (falhou)"
                : $"Verificado: {framework.LastCheckedAtUtc!.Value.LocalDateTime:g}")
            : string.Empty;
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

        CardPrimaryActionLabel = !IsInstalled ? "Instalar" : "Detalhes";
        IsCardPrimaryHighlighted = !IsInstalled;
        PrimaryActionLabel = CardPrimaryActionLabel;
        IsPrimaryActionHighlighted = IsCardPrimaryHighlighted;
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
        string? configSummaryText = null,
        IReadOnlyList<InstalledPluginInfo>? perInstanceGroup = null)
    {
        PluginInstances = plugin.Scope == PluginScopeKind.PerInstance && perInstanceGroup is { Count: > 0 }
            ? perInstanceGroup
                .OrderBy(p => p.TargetInstanceId ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [plugin];

        var representative = PluginInstances[0];
        Plugin = representative;
        Category = ExtensionComponentCategory.Plugin;
        Id = plugin.Scope == PluginScopeKind.PerInstance && PluginInstances.Count > 1
            ? $"css-group:{representative.Name.ToLowerInvariant()}"
            : representative.Id;
        Name = representative.Name;
        CategoryLabel = "Plugin";
        IconGlyph = representative.Framework.Equals("Metamod", StringComparison.OrdinalIgnoreCase) ? "MM" : "PL";
        IconForeground = representative.Framework.Equals("Metamod", StringComparison.OrdinalIgnoreCase) ? BrushAccent : BrushInfo;
        IconBackground = representative.Framework.Equals("Metamod", StringComparison.OrdinalIgnoreCase) ? BrushAccentBg : BrushInfoBg;

        Author = string.IsNullOrWhiteSpace(representative.Author) ? "Desconhecido" : representative.Author;
        Repository = representative.GitHubRepository;
        OfficialUrl = representative.OfficialRepoUrl ?? (!string.IsNullOrWhiteSpace(representative.GitHubRepository) ? $"https://github.com/{representative.GitHubRepository}" : null);
        DirectoryPath = representative.DirectoryPath;
        OriginLabel = representative.SourceKind switch
        {
            PluginSourceKind.GitHubRelease when !string.IsNullOrWhiteSpace(representative.GitHubRepository) => $"GitHub · {representative.GitHubRepository}",
            PluginSourceKind.LocalZip => string.IsNullOrWhiteSpace(representative.SourceReference) ? "Ficheiro ZIP local" : $"ZIP local · {representative.SourceReference}",
            _ => !string.IsNullOrWhiteSpace(representative.GitHubRepository) ? $"GitHub · {representative.GitHubRepository}" : "Base CS2 local"
        };
        PluginScope = representative.Scope;
        AssignedInstanceIds = representative.Scope == PluginScopeKind.PerInstance
            ? PluginInstances
                .Select(p => p.TargetInstanceId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray()
            : [];
        AssignedInstanceCount = representative.Scope == PluginScopeKind.PerInstance
            ? Math.Max(1, PluginInstances.Count)
            : 0;
        TargetInstanceId = representative.Scope == PluginScopeKind.PerInstance && AssignedInstanceCount == 1
            ? representative.TargetInstanceId
            : (AssignedInstanceIds.Count > 0 ? AssignedInstanceIds[0] : null);
        IsLegacyUnmigrated = representative.IsLegacyUnmigrated;
        CanManageScope = string.Equals(representative.Framework, "CounterStrikeSharp", StringComparison.OrdinalIgnoreCase);
        CanonicalPath = representative.DirectoryPath;
        EffectiveRuntimePath = representative.Scope == PluginScopeKind.PerInstance && AssignedInstanceCount == 1 && !string.IsNullOrWhiteSpace(representative.TargetInstanceId)
            ? InstancePluginRuntimeMaterializer.GetRelativeCssBasePath(representative.TargetInstanceId) + $"/plugins/{representative.Name}"
            : (representative.Scope == PluginScopeKind.PerInstance && AssignedInstanceIds.Count > 1
                ? $"{AssignedInstanceCount} raízes isoladas via +css_basepath"
                : $"/addons/counterstrikesharp/plugins/{representative.Name}");

        (ScopeBadgeText, ScopeBadgeForeground, ScopeBadgeBackground, ScopeLabel, ScopeDetail) = representative.Scope switch
        {
            PluginScopeKind.Global => (
                "Global",
                BrushAccent,
                BrushAccentBg,
                "Global (todas as instâncias)",
                "Instalado na base partilhada e materializado em todas as instâncias geridas."),
            PluginScopeKind.PerInstance => (
                $"Por instância ({AssignedInstanceCount})",
                BrushInfo,
                BrushInfoBg,
                AssignedInstanceCount == 1 && !string.IsNullOrWhiteSpace(representative.TargetInstanceId)
                    ? $"Por instância · {representative.TargetInstanceId}"
                    : $"Por instância ({AssignedInstanceCount}): {string.Join(", ", AssignedInstanceIds)}",
                AssignedInstanceCount == 1 && !string.IsNullOrWhiteSpace(representative.TargetInstanceId)
                    ? $"Armazenado e configurado independentemente apenas para a instância '{representative.TargetInstanceId}'."
                    : $"Armazenado e configurado independentemente em {AssignedInstanceCount} instância(s): {string.Join(", ", AssignedInstanceIds)}."),
            _ => (
                "Legado (por migrar)",
                BrushWarning,
                BrushWarningBg,
                "Legado (por migrar)",
                "Plugin instalado antes do suporte a âmbito. Preservado na base partilhada até migração explícita para Global ou Por instância.")
        };

        AssociatedInstancesText = representative.Scope == PluginScopeKind.PerInstance && AssignedInstanceIds.Count > 0
            ? string.Join(", ", AssignedInstanceIds)
            : (string.IsNullOrWhiteSpace(associatedInstancesText)
                ? "Todas as instâncias da base V2"
                : associatedInstancesText!);
        ConfigSummaryText = string.IsNullOrWhiteSpace(configSummaryText)
            ? "Abrir editor para pesquisar ficheiros CFG/JSON/INI/TOML"
            : configSummaryText!;
        CanRepairGameInfo = false;
        CanConfigure = true;

        Description = string.IsNullOrWhiteSpace(representative.Description) ? "Plugin instalado na base CS2 partilhada." : representative.Description;
        Dependencies = representative.Dependencies;

        IsInstalled = true;
        IsEnabled = PluginInstances.Any(p => p.IsEnabled);

        var distinctVersions = PluginInstances
            .Select(p => p.DisplayVersion == "Desconhecida" ? "v?" : $"v{p.DisplayVersion}")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        InstalledVersion = distinctVersions.Length > 1
            ? $"{distinctVersions[0]} (+{distinctVersions.Length - 1})"
            : distinctVersions[0];
        InstalledVersionTooltip = PluginInstances.Count > 1
            ? string.Join("\n", PluginInstances.Select(p => $"{p.TargetInstanceId ?? p.Id}: {(p.DisplayVersion == "Desconhecida" ? "v?" : $"v{p.DisplayVersion}")}"))
            : InstalledVersion;

        bool anyCheckFailed = PluginInstances.Any(p => p.CheckOutcome == ExtensionCheckOutcome.Failed);
        var updateEntry = PluginInstances.FirstOrDefault(p => p.CheckOutcome != ExtensionCheckOutcome.Failed && p.HasUpdateAvailable);
        HasUpdateAvailable = updateEntry is not null;
        string? latestRaw = updateEntry?.LatestAvailableVersion ?? representative.LatestAvailableVersion;
        LatestVersion = anyCheckFailed && !HasUpdateAvailable
            ? "Falha na verificação"
            : (!string.IsNullOrWhiteSpace(latestRaw)
                ? $"v{latestRaw.TrimStart('v', 'V')}"
                : (HasRepository ? "Não verificado" : "Local"));
        IsQuarantined = PluginInstances.Any(p => p.IsQuarantined);
        HasFailure = anyCheckFailed
            || IsQuarantined
            || PluginInstances.Any(p => p.IsIncompatible || p.HasMissingDependency || p.ServerLoadState == PluginServerLoadState.FailedToLoad);

        ServerLoadState = ResolveGroupServerLoadState(PluginInstances);
        ServerLoadLabel = MapServerLoadLabel(ServerLoadState);
        ServerLoadBrush = MapServerLoadBrush(ServerLoadState);
        ServerLoadDetail = ResolveGroupServerLoadDetail(PluginInstances, ServerLoadState, representative.ServerLoadDetail);
        CardServerStatusText = MapCardServerStatusText(ServerLoadState);
        CardServerStatusBrush = MapServerLoadBrush(ServerLoadState);
        CardServerStatusBackground = MapServerLoadBg(ServerLoadState);
        CardServerErrorText = ResolveCardServerError(ServerLoadState, ServerLoadDetail);
        ShortRconTag = MapShortRconTag(ServerLoadState);
        HasRconIndicator = !string.IsNullOrEmpty(ShortRconTag);

        (VersionState, InstallStateLabel, InstallStateBrush, InstallStateBg) = ResolvePluginGroupState(PluginInstances);
        (UpdateColumnText, UpdateColumnBrush) = ResolveUpdateColumn(
            isInstalled: true,
            hasUpdate: HasUpdateAvailable,
            checkFailed: anyCheckFailed && !HasUpdateAvailable,
            versionState: VersionState,
            latestVersion: LatestVersion,
            hasRemoteVersion: !string.IsNullOrWhiteSpace(latestRaw),
            hasRepo: HasRepository,
            isPlugin: true);

        DateTimeOffset? latestCheckUtc = PluginInstances
            .Where(p => p.LastCheckedUtc.HasValue)
            .Select(p => p.LastCheckedUtc)
            .OrderByDescending(d => d)
            .FirstOrDefault();
        HasLastCheckedTime = latestCheckUtc.HasValue;
        CardLastCheckedText = HasLastCheckedTime
            ? (anyCheckFailed
                ? $"Verificado: {latestCheckUtc!.Value.LocalDateTime:g} (falhou)"
                : $"Verificado: {latestCheckUtc!.Value.LocalDateTime:g}")
            : string.Empty;
        LastCheckedText = latestCheckUtc.HasValue
            ? (anyCheckFailed
                ? $"{latestCheckUtc.Value.LocalDateTime:g} (falhou)"
                : latestCheckUtc.Value.LocalDateTime.ToString("g"))
            : "Não verificado";

        HasAutoUpdateActive = PluginInstances.Any(p => p.UpdatePolicy == PluginUpdatePolicy.Automatic);
        AutoUpdateLabel = representative.UpdatePolicy switch
        {
            PluginUpdatePolicy.Automatic => "Ativa",
            PluginUpdatePolicy.Pinned => string.IsNullOrWhiteSpace(representative.PinnedVersion) ? "Versão fixa" : $"Fixa (v{representative.PinnedVersion})",
            _ => "Manual"
        };
        AutoUpdateBrush = representative.UpdatePolicy switch
        {
            PluginUpdatePolicy.Automatic => BrushSuccess,
            PluginUpdatePolicy.Pinned => BrushAccent,
            _ => BrushMuted
        };

        InternalDllVersion = representative.InternalDllVersion;
        AssetUsed = representative.AssetUsed;
        PackageSha256 = representative.PackageSha256;

        CanUpdateNow = HasRepository && representative.UpdatePolicy != PluginUpdatePolicy.Pinned;
        CardPrimaryActionLabel = "Configurar";
        IsCardPrimaryHighlighted = false;
        PrimaryActionLabel = CardPrimaryActionLabel;
        IsPrimaryActionHighlighted = IsCardPrimaryHighlighted;
        IsPrimaryActionEnabled = true;
        SecondaryActionLabel = "Configurar";
        IsSecondaryActionEnabled = true;

        var prevBackup = representative.VersionHistory?.LastOrDefault(v => !string.IsNullOrWhiteSpace(v.BackupDirectory) && Directory.Exists(v.BackupDirectory));
        HasPreviousBackup = prevBackup is not null;
        PreviousBackupVersion = prevBackup?.ReleaseVersion;
        HasPendingQueueItem = PluginInstances.Any(p => p.ActiveQueueState is { } qs && !qs.IsTerminal());

        ErrorOrWarningText = ResolvePluginGroupErrorOrWarning(PluginInstances);
        HasErrorOrWarning = !string.IsNullOrWhiteSpace(ErrorOrWarningText);
        DiagnosticSummary = HasErrorOrWarning ? ErrorOrWarningText! : representative.ServerLoadDetail;
        DiagnosticBrush = IsQuarantined || PluginInstances.Any(p => p.IsIncompatible || p.ServerLoadState == PluginServerLoadState.FailedToLoad)
            ? BrushError
            : (HasErrorOrWarning ? BrushWarning : BrushMuted);
    }

    public FrameworkStatus? Framework { get; }
    public InstalledPluginInfo? Plugin { get; }
    public IReadOnlyList<InstalledPluginInfo> PluginInstances { get; }
    public IReadOnlyList<string> AssignedInstanceIds { get; }
    public int AssignedInstanceCount { get; }
    public bool HasMultipleAssignedInstances => PluginScope == PluginScopeKind.PerInstance && AssignedInstanceCount > 1;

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
    public string ScopeBadgeText { get; }
    public Brush ScopeBadgeForeground { get; }
    public Brush ScopeBadgeBackground { get; }
    public PluginScopeKind? PluginScope { get; }
    public string? TargetInstanceId { get; }
    public bool IsLegacyUnmigrated { get; }
    public bool CanManageScope { get; }
    public string CanonicalPath { get; }
    public string? EffectiveRuntimePath { get; }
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
    public string InstalledVersionTooltip { get; }
    public string LatestVersion { get; }
    public string LastCheckedText { get; }
    public bool HasLastCheckedTime { get; }
    public string CardLastCheckedText { get; }
    public bool ShowCardUpdateBadge => HasUpdateAvailable;
    public string CardUpdateText => HasUpdateAvailable ? $"Atualização: {LatestVersion}" : string.Empty;
    public string CardPrimaryActionLabel { get; }
    public bool IsCardPrimaryHighlighted { get; }
    public string CardPrimaryActionAutomationName => $"{CardPrimaryActionLabel} {Name}";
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
    public bool ShowCardServerStatus => IsInstalled;
    public string CardServerStatusText { get; }
    public Brush CardServerStatusBrush { get; }
    public Brush CardServerStatusBackground { get; }
    public string? CardServerErrorText { get; }
    public bool ShowCardServerError => !string.IsNullOrWhiteSpace(CardServerErrorText);
    public string InstallStateTooltip =>
        "Estado da versão no disco. Não confirma por si só que o componente carregou e funciona dentro do CS2.";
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
               || ScopeBadgeText.Contains(query, StringComparison.OrdinalIgnoreCase)
               || ScopeLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
               || (TargetInstanceId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
               || AssignedInstanceIds.Any(id => id.Contains(query, StringComparison.OrdinalIgnoreCase))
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

    private static PluginServerLoadState ResolveGroupServerLoadState(IReadOnlyList<InstalledPluginInfo> group)
    {
        if (group.Count == 1) return group[0].ServerLoadState;
        if (group.Any(p => p.ServerLoadState == PluginServerLoadState.FailedToLoad)) return PluginServerLoadState.FailedToLoad;
        if (group.Any(p => p.ServerLoadState == PluginServerLoadState.Loading)) return PluginServerLoadState.Loading;
        if (group.Any(p => p.ServerLoadState == PluginServerLoadState.ConfirmedLoaded)) return PluginServerLoadState.ConfirmedLoaded;
        if (group.Any(p => p.ServerLoadState == PluginServerLoadState.ConfirmedNotLoaded)) return PluginServerLoadState.ConfirmedNotLoaded;
        return PluginServerLoadState.Unknown;
    }

    private static (ExtensionVersionState State, string Label, Brush Fg, Brush Bg) ResolvePluginGroupState(IReadOnlyList<InstalledPluginInfo> group)
    {
        if (group.Count == 1) return ResolvePluginState(group[0]);
        if (group.Any(p => p.IsQuarantined))
            return (ExtensionVersionState.Failure, "Falha · Quarentena", BrushError, BrushErrorBg);
        if (group.Any(p => p.IsIncompatible || p.ServerLoadState == PluginServerLoadState.FailedToLoad))
            return (ExtensionVersionState.Failure, "Falha", BrushError, BrushErrorBg);
        if (group.All(p => !p.IsEnabled))
            return (ExtensionVersionState.Disabled, "Desativado", BrushMuted, BrushMutedBg);
        if (group.Any(p => p.HasMissingDependency))
            return (ExtensionVersionState.Failure, "Falha · Dependência", BrushWarning, BrushWarningBg);
        if (group.Any(p => p.AwaitingMaintenance || p.ActiveQueueState == PluginUpdateQueueState.AwaitingMaintenance))
            return (ExtensionVersionState.AwaitingMaintenance, "Aguardando manutenção", BrushWarning, BrushWarningBg);
        if (group.Any(p => p.CheckOutcome == ExtensionCheckOutcome.Failed))
            return (ExtensionVersionState.Failure, "Falha na verificação", BrushError, BrushErrorBg);
        if (group.Any(p => p.HasUpdateAvailable))
            return (ExtensionVersionState.UpdateAvailable, "Atualização disponível", BrushWarning, BrushWarningBg);
        if (group.All(p => !string.IsNullOrWhiteSpace(p.LatestAvailableVersion) && p.LastCheckedUtc.HasValue))
            return (ExtensionVersionState.UpToDate, "Atualizado", BrushSuccess, BrushSuccessBg);
        return (ExtensionVersionState.Unverified, "Não verificado", BrushMuted, BrushMutedBg);
    }

    private static string? ResolvePluginGroupErrorOrWarning(IReadOnlyList<InstalledPluginInfo> group)
    {
        if (group.Count == 1) return ResolvePluginErrorOrWarning(group[0]);
        var messages = new List<string>();
        foreach (var p in group)
        {
            string? msg = ResolvePluginErrorOrWarning(p);
            if (!string.IsNullOrWhiteSpace(msg))
            {
                string prefix = !string.IsNullOrWhiteSpace(p.TargetInstanceId) ? $"[{p.TargetInstanceId}] " : string.Empty;
                messages.Add(prefix + msg);
            }
        }
        return messages.Count == 0 ? null : string.Join("\n", messages);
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

    private static string MapCardServerStatusText(PluginServerLoadState state) => state switch
    {
        PluginServerLoadState.ConfirmedLoaded => "Servidor: Carregado",
        PluginServerLoadState.Loading => "Servidor: A carregar",
        PluginServerLoadState.ConfirmedNotLoaded => "Servidor: Não carregado",
        PluginServerLoadState.FailedToLoad => "Servidor: Falha ao carregar",
        _ => "Servidor: Não verificado"
    };

    private static Brush MapServerLoadBg(PluginServerLoadState state) => state switch
    {
        PluginServerLoadState.ConfirmedLoaded => BrushSuccessBg,
        PluginServerLoadState.Loading or PluginServerLoadState.ConfirmedNotLoaded => BrushWarningBg,
        PluginServerLoadState.FailedToLoad => BrushErrorBg,
        _ => BrushMutedBg
    };

    private static string? ResolveCardServerError(PluginServerLoadState state, string detail) =>
        state is PluginServerLoadState.FailedToLoad or PluginServerLoadState.ConfirmedNotLoaded && !string.IsNullOrWhiteSpace(detail)
            ? detail
            : null;

    private static string ResolveGroupServerLoadDetail(
        IReadOnlyList<InstalledPluginInfo> group,
        PluginServerLoadState state,
        string fallback)
    {
        var match = group.FirstOrDefault(p => p.ServerLoadState == state && !string.IsNullOrWhiteSpace(p.ServerLoadDetail));
        return match?.ServerLoadDetail ?? fallback;
    }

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
