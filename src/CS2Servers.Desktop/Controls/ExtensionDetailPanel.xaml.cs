using System.Windows;
using System.Windows.Controls;
using CS2Servers.Core.Extensions;
using CS2Servers.Desktop.ViewModels;

namespace CS2Servers.Desktop.Controls;

public partial class ExtensionDetailPanel : UserControl
{
    private ExtensionComponentItem? currentItem;
    private bool isBusy;

    public event Action? CloseRequested;
    public event Action<ExtensionComponentItem>? PrimaryActionRequested;
    public event Action<ExtensionComponentItem>? InstallOrReinstallFrameworkRequested;
    public event Action<ExtensionComponentItem>? RepairGameInfoRequested;
    public event Action<ExtensionComponentItem>? CheckSingleRequested;
    public event Action<ExtensionComponentItem>? CheckRconRequested;
    public event Action<ExtensionComponentItem>? ConfigureRequested;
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
    public event Action<ExtensionComponentItem>? UninstallRequested;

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

    public void SetBusy(bool busy)
    {
        isBusy = busy;
        ApplyActionEnabledState();
    }

    public void Bind(ExtensionComponentItem? item)
    {
        currentItem = item;
        if (item is null)
        {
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

        InstallStateBadge.Background = item.InstallStateBg;
        InstallStateText.Text = item.InstallStateLabel;
        InstallStateText.Foreground = item.InstallStateBrush;

        RconStateText.Text = item.ServerLoadLabel;
        RconStateText.Foreground = item.ServerLoadBrush;

        if (item.HasErrorOrWarning)
        {
            ErrorBanner.Visibility = Visibility.Visible;
            ErrorText.Text = item.ErrorOrWarningText;
            ErrorRepairGameInfoBtn.Visibility = item.CanRepairGameInfo ? Visibility.Visible : Visibility.Collapsed;
            ErrorOpenQueueBtn.Visibility = item.IsQuarantined || item.HasPendingQueueItem ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
            ErrorRepairGameInfoBtn.Visibility = Visibility.Collapsed;
            ErrorOpenQueueBtn.Visibility = Visibility.Collapsed;
        }

        DescriptionText.Text = item.Description;
        OriginText.Text = item.OriginLabel;
        ScopeText.Text = item.ScopeLabel;
        ScopeText.ToolTip = item.ScopeDetail;
        InstancesText.Text = item.AssociatedInstancesText;
        DependenciesText.Text = item.DependenciesText;

        InstalledVerText.Text = item.InstalledVersion;
        LatestVerText.Text = item.LatestVersion;
        LatestVerText.Foreground = item.LatestVersionBrush;

        bool hasDll = !string.IsNullOrWhiteSpace(item.InternalDllVersion);
        InternalDllRow.Visibility = hasDll ? Visibility.Visible : Visibility.Collapsed;
        if (hasDll) InternalDllText.Text = item.InternalDllVersion;

        LastCheckedText.Text = item.LastCheckedText;
        RconDetailText.Text = item.ServerLoadDetail;

        bool hasSha = !string.IsNullOrWhiteSpace(item.PackageSha256);
        ShaRow.Visibility = hasSha ? Visibility.Visible : Visibility.Collapsed;
        if (hasSha)
        {
            ShaText.Text = item.PackageSha256;
            ShaText.ToolTip = item.PackageSha256;
        }

        AutoUpdatePolicyText.Text = item.AutoUpdateLabel;
        AutoUpdatePolicyText.Foreground = item.AutoUpdateBrush;

        if (item.IsPlugin && item.Plugin is { } plugin)
        {
            PluginAutoUpdateButtons.Visibility = Visibility.Visible;
            bool isAuto = plugin.UpdatePolicy == PluginUpdatePolicy.Automatic;
            ToggleAutoUpdateBtn.Content = isAuto ? "Desativar auto-update" : "Ativar auto-update";
            ToggleAutoUpdateBtn.IsEnabled = item.HasRepository && !isBusy;
            PinVersionBtn.Content = plugin.UpdatePolicy == PluginUpdatePolicy.Pinned
                ? "Soltar versão fixa"
                : $"Fixar {item.InstalledVersion}";
            CancelQueueBtn.Visibility = item.HasPendingQueueItem ? Visibility.Visible : Visibility.Collapsed;
            AssociateRepoBtn.Visibility = !item.HasRepository ? Visibility.Visible : Visibility.Collapsed;
            RestoreBackupBtn.Visibility = item.HasPreviousBackup ? Visibility.Visible : Visibility.Collapsed;
            if (item.HasPreviousBackup)
                RestoreBackupBtn.Content = $"Restaurar v{item.PreviousBackupVersion}";
            ToggleEnableBtn.Visibility = Visibility.Visible;
            ToggleEnableBtn.Content = plugin.IsEnabled ? "Desativar" : "Ativar";
            ReinstallBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            PluginAutoUpdateButtons.Visibility = Visibility.Collapsed;
            AssociateRepoBtn.Visibility = Visibility.Collapsed;
            RestoreBackupBtn.Visibility = Visibility.Collapsed;
            ToggleEnableBtn.Visibility = Visibility.Collapsed;
            ReinstallBtn.Visibility = item.IsInstalled ? Visibility.Visible : Visibility.Collapsed;
        }

        ConfigSummaryText.Text = item.ConfigSummaryText;
        ConfigureBtn.Visibility = item.CanConfigure ? Visibility.Visible : Visibility.Collapsed;
        OpenUrlBtn.IsEnabled = item.HasOfficialUrl;
        OpenDirBtn.IsEnabled = item.HasDirectory;

        PrimaryActionBtn.Content = item.IsFrameworkOrExtension
            ? (!item.IsInstalled ? "Instalar" : (item.HasUpdateAvailable ? "Atualizar" : "Verificar"))
            : (item.HasUpdateAvailable ? "Atualizar" : (item.HasRepository && item.Plugin?.UpdatePolicy != PluginUpdatePolicy.Pinned ? "Verificar" : "Configurar"));

        if (TryFindResource(item.IsPrimaryActionHighlighted ? "PrimaryButton" : typeof(Button)) is Style btnStyle)
            PrimaryActionBtn.Style = btnStyle;

        CheckSingleBtn.Visibility = item.IsFrameworkOrExtension || item.HasRepository ? Visibility.Visible : Visibility.Collapsed;
        ApplyActionEnabledState();
    }

    private void ApplyActionEnabledState()
    {
        if (currentItem is null) return;
        bool active = !isBusy;
        PrimaryActionBtn.IsEnabled = active;
        CheckSingleBtn.IsEnabled = active && (currentItem.IsFrameworkOrExtension || currentItem.HasRepository);
        CheckRconBtn.IsEnabled = active;
        ReinstallBtn.IsEnabled = active && currentItem.IsFrameworkOrExtension && currentItem.IsInstalled;
        ToggleEnableBtn.IsEnabled = active && currentItem.IsPlugin;
        ToggleAutoUpdateBtn.IsEnabled = active && currentItem.IsPlugin && currentItem.HasRepository;
        PinVersionBtn.IsEnabled = active && currentItem.IsPlugin;
        CancelQueueBtn.IsEnabled = active && currentItem.HasPendingQueueItem;
        VersionHistoryBtn.IsEnabled = active && currentItem.IsPlugin;
        ConfigureBtn.IsEnabled = active && currentItem.CanConfigure;
        AssociateRepoBtn.IsEnabled = active && currentItem.IsPlugin && !currentItem.HasRepository;
        RestoreBackupBtn.IsEnabled = active && currentItem.HasPreviousBackup;
        UninstallBtn.IsEnabled = active && currentItem.IsInstalled;
        ErrorRepairGameInfoBtn.IsEnabled = active && currentItem.CanRepairGameInfo;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
    private void OnPrimaryActionClick(object sender, RoutedEventArgs e) { if (currentItem is not null) PrimaryActionRequested?.Invoke(currentItem); }
    private void OnReinstallClick(object sender, RoutedEventArgs e) { if (currentItem is not null) InstallOrReinstallFrameworkRequested?.Invoke(currentItem); }
    private void OnRepairGameInfoClick(object sender, RoutedEventArgs e) { if (currentItem is not null) RepairGameInfoRequested?.Invoke(currentItem); }
    private void OnCheckSingleClick(object sender, RoutedEventArgs e) { if (currentItem is not null) CheckSingleRequested?.Invoke(currentItem); }
    private void OnCheckRconClick(object sender, RoutedEventArgs e) { if (currentItem is not null) CheckRconRequested?.Invoke(currentItem); }
    private void OnConfigureClick(object sender, RoutedEventArgs e) { if (currentItem is not null) ConfigureRequested?.Invoke(currentItem); }
    private void OnToggleEnabledClick(object sender, RoutedEventArgs e) { if (currentItem is not null) ToggleEnabledRequested?.Invoke(currentItem); }
    private void OnToggleAutoUpdateClick(object sender, RoutedEventArgs e) { if (currentItem is not null) ToggleAutoUpdateRequested?.Invoke(currentItem); }
    private void OnPinVersionClick(object sender, RoutedEventArgs e) { if (currentItem is not null) PinVersionRequested?.Invoke(currentItem); }
    private void OnCancelQueueClick(object sender, RoutedEventArgs e) { if (currentItem is not null) CancelPendingQueueRequested?.Invoke(currentItem); }
    private void OnVersionHistoryClick(object sender, RoutedEventArgs e) { if (currentItem is not null) OpenVersionHistoryRequested?.Invoke(currentItem); }
    private void OnRestoreClick(object sender, RoutedEventArgs e) { if (currentItem is not null) RestorePreviousVersionRequested?.Invoke(currentItem); }
    private void OnAssociateRepoClick(object sender, RoutedEventArgs e) { if (currentItem is not null) AssociateRepoRequested?.Invoke(currentItem); }
    private void OnOpenUrlClick(object sender, RoutedEventArgs e) { if (currentItem is not null) OpenOfficialUrlRequested?.Invoke(currentItem); }
    private void OnOpenDirClick(object sender, RoutedEventArgs e) { if (currentItem is not null) OpenDirectoryRequested?.Invoke(currentItem); }
    private void OnOpenSettingsClick(object sender, RoutedEventArgs e) => OpenAutoUpdateSettingsRequested?.Invoke();
    private void OnOpenQueueClick(object sender, RoutedEventArgs e) => OpenQueueRequested?.Invoke();
    private void OnUninstallClick(object sender, RoutedEventArgs e) { if (currentItem is not null) UninstallRequested?.Invoke(currentItem); }
}
