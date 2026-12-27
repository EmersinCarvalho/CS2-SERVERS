using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Core.Extensions;
using CS2Servers.Desktop.ViewModels;

namespace CS2Servers.Desktop.Controls;

public partial class ExtensionDetailPanel : UserControl
{
    private static readonly Brush BrushSuccess = Freeze(0x34, 0xD3, 0x99);
    private static readonly Brush BrushWarning = Freeze(0xFB, 0xBF, 0x24);
    private static readonly Brush BrushPrimary = Freeze(0xF1, 0xF5, 0xF9);

    private static Brush Freeze(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private ExtensionComponentItem? currentItem;
    private InstalledPluginInfo? activePlugin;
    private IReadOnlyList<ScopeInstanceOption> scopeOptions = [];
    private IReadOnlyList<FrameworkStatus> frameworkStatuses = [];
    private IReadOnlyList<PluginConfigFileInfo> discoveredConfigs = [];
    private readonly List<(ScopeInstanceOption Option, CheckBox Box)> scopeCheckBoxes = [];
    private bool suppressScopeEvents;
    private bool suppressInstanceSelect;
    private bool isBusy;

    public event Action? CloseRequested;
    public event Action<ExtensionComponentItem>? PrimaryActionRequested;
    public event Action<ExtensionComponentItem>? InstallOrReinstallFrameworkRequested;
    public event Action<ExtensionComponentItem>? RepairGameInfoRequested;
    public event Action<ExtensionComponentItem>? CheckSingleRequested;
    public event Action<ExtensionComponentItem>? CheckRconRequested;
    public event Action<ExtensionComponentItem, PluginConfigFileInfo?>? ConfigureRequested;
    public event Action<ExtensionComponentItem>? ToggleEnabledRequested;
    public event Action<ExtensionComponentItem>? ToggleAutoUpdateRequested;
    public event Action<ExtensionComponentItem>? PinVersionRequested;
    public event Action<ExtensionComponentItem>? CancelPendingQueueRequested;
    public event Action<ExtensionComponentItem>? OpenVersionHistoryRequested;
    public event Action<ExtensionComponentItem>? RestorePreviousVersionRequested;
    public event Action<ExtensionComponentItem>? AssociateRepoRequested;
    public event Action<ExtensionComponentItem>? OpenOfficialUrlRequested;
    public event Action<ExtensionComponentItem>? OpenDirectoryRequested;
    public event Action? OpenAutoUpdateSettingsRequested;
    public event Action? OpenQueueRequested;
    public event Action<InstalledPluginInfo, PluginScopeSelection>? SaveScopeRequested;
    public event Action<ExtensionComponentItem>? UninstallRequested;
    public event Action<InstalledPluginInfo>? FocusedPluginInstanceChanged;

    public ExtensionDetailPanel()
    {
        InitializeComponent();
    }

    public bool ShowCloseButton
    {
        get => CloseBtn.Visibility == Visibility.Visible;
        set => CloseBtn.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    public ExtensionComponentItem? CurrentItem => currentItem;
    public InstalledPluginInfo? ActivePluginInstance => activePlugin;

    public void SetBusy(bool busy)
    {
        isBusy = busy;
        ApplyActionEnabledState();
    }

    public void Bind(
        ExtensionComponentItem? item,
        IReadOnlyList<ScopeInstanceOption>? availableScopeOptions = null,
        IReadOnlyList<FrameworkStatus>? frameworks = null,
        IReadOnlyList<PluginConfigFileInfo>? configs = null)
    {
        currentItem = item;
        scopeOptions = availableScopeOptions ?? [];
        frameworkStatuses = frameworks ?? [];
        discoveredConfigs = configs ?? [];

        if (item is null)
        {
            activePlugin = null;
            RootGrid.Visibility = Visibility.Collapsed;
            return;
        }

        RootGrid.Visibility = Visibility.Visible;
        IconBorder.Background = item.IconBackground;
        IconText.Text = item.IconGlyph;
        IconText.Foreground = item.IconForeground;
        NameText.Text = item.Name;
        CategoryText.Text = item.CategoryLabel;
        AuthorText.Text = item.Author;

        // Multi-instance selector for grouped PerInstance plugins
        suppressInstanceSelect = true;
        try
        {
            if (item.HasMultipleAssignedInstances)
            {
                InstanceSelectorPanel.Visibility = Visibility.Visible;
                var selectorItems = item.PluginInstances
                    .Select(p => new InstanceSelectorItem(p, p.TargetInstanceId ?? p.Id))
                    .ToArray();
                DetailInstanceSelector.ItemsSource = selectorItems;
                var match = activePlugin is not null
                    ? selectorItems.FirstOrDefault(s => string.Equals(s.Plugin.Id, activePlugin.Id, StringComparison.OrdinalIgnoreCase))
                    : null;
                DetailInstanceSelector.SelectedItem = match ?? selectorItems[0];
                activePlugin = (DetailInstanceSelector.SelectedItem as InstanceSelectorItem)?.Plugin ?? item.Plugin;
            }
            else
            {
                InstanceSelectorPanel.Visibility = Visibility.Collapsed;
                DetailInstanceSelector.ItemsSource = null;
                activePlugin = item.Plugin;
            }
        }
        finally
        {
            suppressInstanceSelect = false;
        }

        BindBodyForCurrentSelection(item, activePlugin);
        BindScopeEditor(activePlugin);
        BindDiscoveredConfigs(discoveredConfigs, item.CanConfigure);
        ApplyResponsiveColumns(ActualWidth > 0 ? ActualWidth : 780);
        ApplyActionEnabledState();
    }

    public void UpdateDiscoveredConfigs(IReadOnlyList<PluginConfigFileInfo> configs)
    {
        discoveredConfigs = configs;
        BindDiscoveredConfigs(discoveredConfigs, currentItem?.CanConfigure ?? false);
        ApplyActionEnabledState();
    }

    private sealed record InstanceSelectorItem(InstalledPluginInfo Plugin, string Label)
    {
        public override string ToString() => Label;
    }

    private void OnInstanceSelectorChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressInstanceSelect || currentItem is null) return;
        if (DetailInstanceSelector.SelectedItem is InstanceSelectorItem selected)
        {
            activePlugin = selected.Plugin;
            BindBodyForCurrentSelection(currentItem, activePlugin);
            ApplyActionEnabledState();
            FocusedPluginInstanceChanged?.Invoke(selected.Plugin);
        }
    }

    private void BindBodyForCurrentSelection(ExtensionComponentItem item, InstalledPluginInfo? focusedPlugin)
    {
        var displayItem = focusedPlugin is not null && item.HasMultipleAssignedInstances
            ? new ExtensionComponentItem(focusedPlugin, item.AssociatedInstancesText, item.ConfigSummaryText)
            : item;

        InstallStateBadge.Background = displayItem.InstallStateBg;
        InstallStateText.Text = displayItem.InstallStateLabel;
        InstallStateText.Foreground = displayItem.InstallStateBrush;

        RconStateText.Text = displayItem.ServerLoadLabel;
        RconStateText.Foreground = displayItem.ServerLoadBrush;

        if (displayItem.HasErrorOrWarning)
        {
            ErrorBanner.Visibility = Visibility.Visible;
            ErrorText.Text = displayItem.ErrorOrWarningText;
            ErrorRepairGameInfoBtn.Visibility = displayItem.CanRepairGameInfo ? Visibility.Visible : Visibility.Collapsed;
            ErrorOpenQueueBtn.Visibility = displayItem.IsQuarantined || displayItem.HasPendingQueueItem ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
            ErrorRepairGameInfoBtn.Visibility = Visibility.Collapsed;
            ErrorOpenQueueBtn.Visibility = Visibility.Collapsed;
        }

        DescriptionText.Text = displayItem.Description;
        OriginText.Text = displayItem.OriginLabel;
        ScopeBadge.Background = item.ScopeBadgeBackground;
        ScopeBadgeText.Text = item.ScopeBadgeText;
        ScopeBadgeText.Foreground = item.ScopeBadgeForeground;
        ScopeText.Text = item.PluginScope == PluginScopeKind.PerInstance && item.AssignedInstanceIds.Count > 0
            ? string.Join(", ", item.AssignedInstanceIds)
            : (item.PluginScope == PluginScopeKind.Global ? "todas as instâncias" : string.Empty);
        ScopeText.Visibility = string.IsNullOrWhiteSpace(ScopeText.Text) ? Visibility.Collapsed : Visibility.Visible;
        ScopeText.ToolTip = item.ScopeDetail;

        bool hasRuntimePath = !string.IsNullOrWhiteSpace(displayItem.EffectiveRuntimePath);
        EffectivePathRow.Visibility = hasRuntimePath ? Visibility.Visible : Visibility.Collapsed;
        if (hasRuntimePath)
            EffectivePathText.Text = displayItem.EffectiveRuntimePath;
        InstancesText.Text = item.AssociatedInstancesText;
        DependenciesText.Text = displayItem.DependenciesText;

        InstalledVerText.Text = displayItem.InstalledVersion;
        InstalledVerText.ToolTip = displayItem.InstalledVersionTooltip;
        LatestVerText.Text = displayItem.LatestVersion;
        LatestVerText.Foreground = displayItem.LatestVersionBrush;

        bool hasDll = !string.IsNullOrWhiteSpace(displayItem.InternalDllVersion);
        InternalDllRow.Visibility = hasDll ? Visibility.Visible : Visibility.Collapsed;
        if (hasDll) InternalDllText.Text = displayItem.InternalDllVersion;

        LastCheckedText.Text = displayItem.LastCheckedText;
        RconDetailText.Text = displayItem.ServerLoadDetail;

        bool hasSha = !string.IsNullOrWhiteSpace(displayItem.PackageSha256);
        ShaRow.Visibility = hasSha ? Visibility.Visible : Visibility.Collapsed;
        if (hasSha)
        {
            ShaText.Text = displayItem.PackageSha256;
            ShaText.ToolTip = displayItem.PackageSha256;
        }

        AutoUpdatePolicyText.Text = displayItem.AutoUpdateLabel;
        AutoUpdatePolicyText.Foreground = displayItem.AutoUpdateBrush;

        if (displayItem.IsPlugin && displayItem.Plugin is { } plugin)
        {
            AutoUpdateSection.Visibility = Visibility.Visible;
            PluginAutoUpdateButtons.Visibility = Visibility.Visible;
            bool isAuto = plugin.UpdatePolicy == PluginUpdatePolicy.Automatic;
            ToggleAutoUpdateBtn.Content = isAuto ? "Desativar auto-update" : "Ativar auto-update";
            PinVersionBtn.Content = plugin.UpdatePolicy == PluginUpdatePolicy.Pinned
                ? "Soltar versão fixa"
                : $"Fixar {displayItem.InstalledVersion}";
            CancelQueueBtn.Visibility = displayItem.HasPendingQueueItem ? Visibility.Visible : Visibility.Collapsed;
            AssociateRepoBtn.Visibility = !displayItem.HasRepository ? Visibility.Visible : Visibility.Collapsed;
            RestoreBackupBtn.Visibility = displayItem.HasPreviousBackup ? Visibility.Visible : Visibility.Collapsed;
            if (displayItem.HasPreviousBackup)
                RestoreBackupBtn.Content = $"Restaurar v{displayItem.PreviousBackupVersion}";
            ToggleEnableBtn.Visibility = Visibility.Visible;
            ToggleEnableBtn.Content = plugin.IsEnabled ? "Desativar" : "Ativar";
            ReinstallBtn.Visibility = Visibility.Collapsed;
            RepairGameInfoBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            AutoUpdateSection.Visibility = Visibility.Visible;
            PluginAutoUpdateButtons.Visibility = Visibility.Collapsed;
            AssociateRepoBtn.Visibility = Visibility.Collapsed;
            RestoreBackupBtn.Visibility = Visibility.Collapsed;
            ToggleEnableBtn.Visibility = Visibility.Collapsed;
            ReinstallBtn.Visibility = displayItem.IsInstalled ? Visibility.Visible : Visibility.Collapsed;
            RepairGameInfoBtn.Visibility = displayItem.CanRepairGameInfo ? Visibility.Visible : Visibility.Collapsed;
        }

        OpenUrlBtn.IsEnabled = displayItem.HasOfficialUrl;
        OpenDirBtn.IsEnabled = displayItem.HasDirectory;

        // Footer primary button preserves update/verify/install actions even though card shows Detalhes/Configurar
        bool hasActionHighlight = displayItem.IsFrameworkOrExtension
            ? (!displayItem.IsInstalled || displayItem.HasUpdateAvailable)
            : displayItem.HasUpdateAvailable;
        PrimaryActionBtn.Content = displayItem.IsFrameworkOrExtension
            ? (!displayItem.IsInstalled ? "Instalar" : (displayItem.HasUpdateAvailable ? "Atualizar" : "Verificar"))
            : (displayItem.HasUpdateAvailable ? "Atualizar" : (displayItem.HasRepository && displayItem.Plugin?.UpdatePolicy != PluginUpdatePolicy.Pinned ? "Verificar" : "Configurar"));
        PrimaryActionBtn.Visibility = displayItem.IsPlugin && !displayItem.HasUpdateAvailable && (!displayItem.HasRepository || displayItem.Plugin?.UpdatePolicy == PluginUpdatePolicy.Pinned) && discoveredConfigs.Count == 0
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (TryFindResource(hasActionHighlight ? "PrimaryButton" : typeof(Button)) is Style btnStyle)
            PrimaryActionBtn.Style = btnStyle;

        CheckSingleBtn.Visibility = displayItem.IsFrameworkOrExtension || displayItem.HasRepository ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BindScopeEditor(InstalledPluginInfo? plugin)
    {
        if (currentItem is null || !currentItem.CanManageScope || plugin is null)
        {
            ScopeSection.Visibility = Visibility.Collapsed;
            scopeCheckBoxes.Clear();
            ScopeInstancesPanel.Children.Clear();
            return;
        }

        ScopeSection.Visibility = Visibility.Visible;
        suppressScopeEvents = true;
        try
        {
            if (plugin.IsLegacyUnmigrated)
            {
                ScopeLegacyHint.Visibility = Visibility.Visible;
                ScopeLegacyHint.Text = $"'{plugin.Name}' está na base partilhada como Legado (por migrar). Ao migrar para Por instância, a cópia partilhada é removida com backup para não carregar noutros servidores.";
                SaveScopeBtn.Content = "Migrar âmbito";
            }
            else
            {
                ScopeLegacyHint.Visibility = Visibility.Collapsed;
                SaveScopeBtn.Content = "Guardar âmbito";
            }

            ScopeGlobalRadio.IsChecked = plugin.Scope is PluginScopeKind.Global or PluginScopeKind.LegacyShared;
            ScopePerInstanceRadio.IsChecked = plugin.Scope == PluginScopeKind.PerInstance;

            ScopeInstancesPanel.Children.Clear();
            scopeCheckBoxes.Clear();
            foreach (var opt in scopeOptions)
            {
                string suffix = opt.IsActive ? " · Ativo" : " · Parado";
                var cb = new CheckBox
                {
                    Content = $"{opt.InstanceName} ({opt.InstanceId}){suffix}",
                    Foreground = TryFindResource("TextPrimary") as Brush ?? BrushPrimary,
                    IsChecked = opt.IsCurrentlyAssigned,
                    Margin = new Thickness(0, 2.5, 0, 2.5)
                };
                cb.Checked += (_, _) => UpdateScopeImpact();
                cb.Unchecked += (_, _) => UpdateScopeImpact();
                scopeCheckBoxes.Add((opt, cb));
                ScopeInstancesPanel.Children.Add(cb);
            }

            if (scopeOptions.Count == 0)
            {
                ScopeInstancesPanel.Children.Add(new TextBlock
                {
                    Text = "Nenhuma instância configurada neste perfil V2.",
                    Foreground = TryFindResource("TextSecondary") as Brush ?? Brushes.Gray,
                    FontSize = 11.5
                });
            }
        }
        finally
        {
            suppressScopeEvents = false;
        }

        UpdateScopeImpact();
    }

    private void OnScopeModeChanged(object sender, RoutedEventArgs e)
    {
        if (suppressScopeEvents) return;
        UpdateScopeImpact();
    }

    private void UpdateScopeImpact()
    {
        if (currentItem is null || !currentItem.CanManageScope || activePlugin is null)
            return;

        bool isPerInst = ScopePerInstanceRadio.IsChecked == true;
        ScopeInstancesBox.Visibility = isPerInst ? Visibility.Visible : Visibility.Collapsed;

        var selectedIds = scopeCheckBoxes.Where(x => x.Box.IsChecked == true).Select(x => x.Option.InstanceId).ToArray();
        var allIds = scopeOptions.Select(o => o.InstanceId).ToArray();
        var activeIds = scopeOptions.Where(o => o.IsActive).Select(o => o.InstanceId).ToArray();

        string[] impactIds;
        if (isPerInst && activePlugin.Scope == PluginScopeKind.PerInstance)
        {
            var currentSet = scopeOptions.Where(o => o.IsCurrentlyAssigned).Select(o => o.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var selectedSet = selectedIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            impactIds = selectedIds.Where(id => !currentSet.Contains(id))
                .Concat(currentSet.Where(id => !selectedSet.Contains(id)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        else if (!isPerInst && activePlugin.Scope == PluginScopeKind.LegacyShared)
        {
            impactIds = [];
        }
        else
        {
            impactIds = isPerInst ? selectedIds : allIds;
        }

        var report = PluginManagerService.EvaluateScopeImpact(
            frameworkStatuses,
            isPerInst ? PluginScopeKind.PerInstance : PluginScopeKind.Global,
            impactIds,
            allIds,
            activeIds);

        ScopeDepsText.Text = report.Dependencies.SummaryText;
        ScopeDepsText.Foreground = report.Dependencies.AllSatisfied ? BrushSuccess : BrushWarning;

        if (isPerInst && selectedIds.Length == 0)
        {
            ScopeImpactText.Text = "Selecione pelo menos uma instância.";
            SaveScopeBtn.IsEnabled = false;
            return;
        }

        ScopeImpactText.Text = report.ActiveInstancesRequiringRestart.Count > 0
            ? $"{report.Summary}\nReinício necessário ao guardar: {string.Join(", ", report.ActiveInstancesRequiringRestart)}."
            : report.Summary;
        SaveScopeBtn.IsEnabled = !isBusy;
    }

    private void BindDiscoveredConfigs(IReadOnlyList<PluginConfigFileInfo> configs, bool canConfigure)
    {
        if (configs.Count > 0)
        {
            ConfigEmptyText.Visibility = Visibility.Collapsed;
            DiscoveredConfigsList.Visibility = Visibility.Visible;
            DiscoveredConfigsList.ItemsSource = configs;
            ConfigureBtn.Visibility = canConfigure ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            DiscoveredConfigsList.ItemsSource = null;
            DiscoveredConfigsList.Visibility = Visibility.Collapsed;
            ConfigEmptyText.Visibility = Visibility.Visible;
            ConfigureBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void OnPanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0)
            ApplyResponsiveColumns(e.NewSize.Width);
    }

    private void ApplyResponsiveColumns(double width)
    {
        bool twoColumns = width >= 660;
        if (twoColumns)
        {
            LeftColumnDef.Width = new GridLength(1.05, GridUnitType.Star);
            GapColumnDef.Width = new GridLength(16);
            RightColumnDef.Width = new GridLength(0.95, GridUnitType.Star);
            Grid.SetRow(RightColumnPanel, 0);
            Grid.SetColumn(RightColumnPanel, 2);
        }
        else
        {
            LeftColumnDef.Width = new GridLength(1, GridUnitType.Star);
            GapColumnDef.Width = new GridLength(0);
            RightColumnDef.Width = new GridLength(0);
            Grid.SetRow(RightColumnPanel, 1);
            Grid.SetColumn(RightColumnPanel, 0);
        }
    }

    private ExtensionComponentItem? ActionTargetItem =>
        activePlugin is not null && currentItem is not null && currentItem.HasMultipleAssignedInstances
            ? new ExtensionComponentItem(activePlugin, currentItem.AssociatedInstancesText, currentItem.ConfigSummaryText)
            : currentItem;

    private void ApplyActionEnabledState()
    {
        if (currentItem is null) return;
        bool active = !isBusy;
        PrimaryActionBtn.IsEnabled = active;
        CheckSingleBtn.IsEnabled = active && (currentItem.IsFrameworkOrExtension || currentItem.HasRepository);
        CheckRconBtn.IsEnabled = active;
        ReinstallBtn.IsEnabled = active && currentItem.IsFrameworkOrExtension && currentItem.IsInstalled;
        RepairGameInfoBtn.IsEnabled = active && currentItem.CanRepairGameInfo;
        ToggleEnableBtn.IsEnabled = active && currentItem.IsPlugin;
        ToggleAutoUpdateBtn.IsEnabled = active && currentItem.IsPlugin && currentItem.HasRepository;
        PinVersionBtn.IsEnabled = active && currentItem.IsPlugin;
        CancelQueueBtn.IsEnabled = active && currentItem.HasPendingQueueItem;
        VersionHistoryBtn.IsEnabled = active && currentItem.IsPlugin;
        ConfigureBtn.IsEnabled = active && currentItem.CanConfigure && discoveredConfigs.Count > 0;
        AssociateRepoBtn.IsEnabled = active && currentItem.IsPlugin && !currentItem.HasRepository;
        RestoreBackupBtn.IsEnabled = active && currentItem.HasPreviousBackup;
        UninstallBtn.IsEnabled = active && currentItem.IsInstalled;
        ErrorRepairGameInfoBtn.IsEnabled = active && currentItem.CanRepairGameInfo;
        DetailInstanceSelector.IsEnabled = active;

        if (currentItem.CanManageScope)
        {
            ScopeGlobalRadio.IsEnabled = active;
            ScopePerInstanceRadio.IsEnabled = active;
            foreach (var (_, cb) in scopeCheckBoxes)
                cb.IsEnabled = active;
            bool isPerInst = ScopePerInstanceRadio.IsChecked == true;
            bool hasSelection = scopeCheckBoxes.Any(x => x.Box.IsChecked == true);
            SaveScopeBtn.IsEnabled = active && (!isPerInst || hasSelection);
        }
    }

    private void OnSaveScopeClick(object sender, RoutedEventArgs e)
    {
        if (activePlugin is null) return;
        PluginScopeSelection target;
        if (ScopePerInstanceRadio.IsChecked == true)
        {
            var ids = scopeCheckBoxes.Where(x => x.Box.IsChecked == true).Select(x => x.Option.InstanceId).ToArray();
            if (ids.Length == 0)
            {
                ScopeImpactText.Text = "Selecione pelo menos uma instância.";
                return;
            }
            target = PluginScopeSelection.ForInstances(ids);
        }
        else
        {
            target = PluginScopeSelection.Global;
        }
        SaveScopeRequested?.Invoke(activePlugin, target);
    }

    private void OnEditDiscoveredConfigClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PluginConfigFileInfo cfg } && ActionTargetItem is { } item)
            ConfigureRequested?.Invoke(item, cfg);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private void OnPrimaryActionClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) PrimaryActionRequested?.Invoke(item); }
    private void OnReinstallClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) InstallOrReinstallFrameworkRequested?.Invoke(item); }
    private void OnRepairGameInfoClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) RepairGameInfoRequested?.Invoke(item); }
    private void OnCheckSingleClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) CheckSingleRequested?.Invoke(item); }
    private void OnCheckRconClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) CheckRconRequested?.Invoke(item); }
    private void OnConfigureClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) ConfigureRequested?.Invoke(item, null); }
    private void OnToggleEnabledClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) ToggleEnabledRequested?.Invoke(item); }
    private void OnToggleAutoUpdateClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) ToggleAutoUpdateRequested?.Invoke(item); }
    private void OnPinVersionClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) PinVersionRequested?.Invoke(item); }
    private void OnCancelQueueClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) CancelPendingQueueRequested?.Invoke(item); }
    private void OnVersionHistoryClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) OpenVersionHistoryRequested?.Invoke(item); }
    private void OnRestoreClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) RestorePreviousVersionRequested?.Invoke(item); }
    private void OnAssociateRepoClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) AssociateRepoRequested?.Invoke(item); }
    private void OnOpenUrlClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) OpenOfficialUrlRequested?.Invoke(item); }
    private void OnOpenDirClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) OpenDirectoryRequested?.Invoke(item); }
    private void OnOpenSettingsClick(object sender, RoutedEventArgs e) => OpenAutoUpdateSettingsRequested?.Invoke();
    private void OnOpenQueueClick(object sender, RoutedEventArgs e) => OpenQueueRequested?.Invoke();
    private void OnUninstallClick(object sender, RoutedEventArgs e) { if (ActionTargetItem is { } item) UninstallRequested?.Invoke(item); }
}