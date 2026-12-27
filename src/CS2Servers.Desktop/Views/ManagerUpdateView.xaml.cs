using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.SelfUpdate;

namespace CS2Servers.Desktop.Views;

public sealed record SelfUpdateHistoryItemView(
    string VersionLine,
    string Summary,
    string TimestampDisplay);

public partial class ManagerUpdateView : UserControl
{
    private bool applyingState;
    private SelfUpdateStatusDto? currentStatus;
    private SelfUpdateSettingsDto currentSettings = SelfUpdateSettingsStore.CreateDefaults();
    private SelfUpdateSettingsDto savedSettings = SelfUpdateSettingsStore.CreateDefaults();
    private bool workerConnected;
    private bool hasUnsavedChanges;

    public bool UseDeferredSave { get; set; }
    public bool HasUnsavedChanges => hasUnsavedChanges;
    public event Action? DirtyStateChanged;

    public ManagerUpdateView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateResponsiveColumns();
        ApplyState(null, isWorkerConnected: false);
    }

    public event Func<Task>? CheckNowRequested;
    public event Func<Task>? DownloadRequested;
    public event Func<string, Task>? ApplyRequested;
    public event Func<Task>? CancelRequested;
    public event Func<string?, Task>? RollbackRequested;
    public event Func<Task>? ClearQuarantineRequested;
    public event Func<SelfUpdateSettingsDto, Task>? SettingsSaveRequested;

    private void UpdateResponsiveColumns()
    {
        bool stacked = ActualWidth > 0 && ActualWidth < 680;
        if (stacked)
        {
            Grid.SetColumn(DetailsCard, 0);
            Grid.SetRow(DetailsCard, 1);
            DetailsCard.Margin = new Thickness(0, 12, 0, 0);
            GapCol.Width = new GridLength(0);
            DetailsCol.Width = new GridLength(0);
        }
        else
        {
            Grid.SetColumn(DetailsCard, 2);
            Grid.SetRow(DetailsCard, 0);
            DetailsCard.Margin = new Thickness(0);
            GapCol.Width = new GridLength(16);
            DetailsCol.Width = new GridLength(1, GridUnitType.Star);
        }
    }

    public void ApplyState(SelfUpdateStatusDto? status, bool isWorkerConnected, SelfUpdateSettingsDto? fallbackSettings = null)
    {
        currentStatus = status;
        workerConnected = isWorkerConnected;

        if (status is null)
        {
            savedSettings = fallbackSettings ?? SelfUpdateSettingsStore.CreateDefaults();
            if (!UseDeferredSave || !hasUnsavedChanges)
            {
                currentSettings = savedSettings;
                ApplySettingSelectors(currentSettings, isProductionChannelAuthenticated: false);
            }

            InstalledVersionText.Text = $"v{AppMetadata.Version}";
            AvailableVersionText.Text = "Desconhecido";
            OfficialOriginText.Text = "Origem: Aguardando sincronização com o Worker";
            LastCheckText.Text = currentSettings.LastCheckUtc is DateTimeOffset lc
                ? lc.ToLocalTime().ToString("dd/MM/yyyy HH:mm")
                : "Ainda não verificado";
            NextCheckText.Text = currentSettings.Policy == SelfUpdatePolicy.Manual
                ? "Manual"
                : (currentSettings.NextCheckUtc is DateTimeOffset nc ? nc.ToLocalTime().ToString("dd/MM/yyyy HH:mm") : "Pendente");
            RequiresStopText.Text = "Preservados (sem paragem prevista)";
            PhaseMessageText.Text = isWorkerConnected
                ? "A carregar estado do atualizador do gestor…"
                : "Ligue o Worker autónomo para consultar e aplicar atualizações do gestor.";
            ReleaseNotesText.Text = "Sem notas da versão disponíveis.";

            SetBadge(SignatureBadgeBorder, SignatureBadgeText, "Não verificado", "StatusWarning", "StatusWarningSubtle");
            SetBadge(OperationStateBadgeBorder, OperationStateBadgeText, isWorkerConnected ? "A sincronizar" : "Offline", "TextSecondary", "BgInput");

            ErrorBanner.Visibility = Visibility.Collapsed;
            QuarantineBanner.Visibility = Visibility.Collapsed;
            UpdateHistoryList(currentSettings.History);

            CheckNowBtn.IsEnabled = false;
            DownloadBtn.IsEnabled = false;
            ApplyBtn.IsEnabled = false;
            CancelBtn.IsEnabled = false;
            RollbackBtn.IsEnabled = false;
            ClearQuarantineBtn.IsEnabled = false;
            return;
        }

        savedSettings = new SelfUpdateSettingsDto(
            status.Policy,
            status.Channel,
            status.CheckIntervalHours,
            status.LastCheckUtc,
            status.NextCheckUtc,
            savedSettings.CachedETag,
            status.QuarantinedVersions,
            status.History,
            savedSettings.ConfiguredChannelUrl);

        if (!UseDeferredSave || !hasUnsavedChanges)
        {
            currentSettings = savedSettings;
            ApplySettingSelectors(currentSettings, status.IsProductionChannelAuthenticated);
        }

        InstalledVersionText.Text = $"v{status.InstalledVersion}";
        AvailableVersionText.Text = string.IsNullOrWhiteSpace(status.AvailableVersion)
            ? "Atualizado"
            : $"v{status.AvailableVersion}";
        OfficialOriginText.Text = $"Origem: {status.OfficialOriginLabel}";

        LastCheckText.Text = status.LastCheckUtc is DateTimeOffset last
            ? last.ToLocalTime().ToString("dd/MM/yyyy HH:mm")
            : "Ainda não verificado";
        NextCheckText.Text = status.Policy == SelfUpdatePolicy.Manual
            ? "Manual"
            : (status.NextCheckUtc is DateTimeOffset next ? next.ToLocalTime().ToString("dd/MM/yyyy HH:mm") : "Agendada no próximo ciclo");

        RequiresStopText.Text = status.RequiresServerStop
            ? "Requer paragem temporária dos servidores CS2"
            : "Servidores CS2 preservados durante atualização";
        PhaseMessageText.Text = string.IsNullOrWhiteSpace(status.PhaseMessage)
            ? FormatOperationState(status.OperationState)
            : status.PhaseMessage;
        ReleaseNotesText.Text = string.IsNullOrWhiteSpace(status.ReleaseNotes)
            ? "Sem notas da versão disponíveis."
            : status.ReleaseNotes;

        ApplySignatureBadge(status.SignatureStatus);
        ApplyOperationBadge(status.OperationState);

        if (status.OperationState == SelfUpdateOperationState.RecoveryRequired || !string.IsNullOrWhiteSpace(status.LastError))
        {
            ErrorText.Text = status.OperationState == SelfUpdateOperationState.RecoveryRequired
                ? $"Recuperação pendente de atualização interrompida: {status.LastError ?? status.PhaseMessage}"
                : status.LastError!;
            ErrorBanner.Visibility = Visibility.Visible;
        }
        else
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
        }

        if (status.QuarantinedVersions.Count > 0)
        {
            QuarantineText.Text = $"Versões em quarentena (bloqueadas por falha anterior): {string.Join(", ", status.QuarantinedVersions)}";
            QuarantineBanner.Visibility = Visibility.Visible;
        }
        else
        {
            QuarantineBanner.Visibility = Visibility.Collapsed;
        }

        UpdateHistoryList(status.History);

        bool inProgress = status.OperationState is SelfUpdateOperationState.Downloading
            or SelfUpdateOperationState.Verifying
            or SelfUpdateOperationState.WaitingForMaintenance
            or SelfUpdateOperationState.StoppingComponents
            or SelfUpdateOperationState.Applying
            or SelfUpdateOperationState.StartingWorker
            or SelfUpdateOperationState.Validating
            or SelfUpdateOperationState.RollingBack;

        bool isAvailableVersionQuarantined = !string.IsNullOrWhiteSpace(status.AvailableVersion) &&
            status.QuarantinedVersions.Contains(status.AvailableVersion, StringComparer.OrdinalIgnoreCase);

        bool hasValidSignatureAndTarget = !string.IsNullOrWhiteSpace(status.AvailableVersion) &&
            status.SignatureStatus == SignatureStatus.Valid &&
            !isAvailableVersionQuarantined;

        CheckNowBtn.IsEnabled = workerConnected && !inProgress;
        DownloadBtn.IsEnabled = workerConnected && !inProgress && hasValidSignatureAndTarget &&
            status.OperationState is SelfUpdateOperationState.Available or SelfUpdateOperationState.Failed;
        ApplyBtn.IsEnabled = workerConnected && !inProgress && hasValidSignatureAndTarget &&
            status.OperationState is SelfUpdateOperationState.Available or SelfUpdateOperationState.Prepared;
        CancelBtn.IsEnabled = workerConnected &&
            status.OperationState is SelfUpdateOperationState.Downloading or SelfUpdateOperationState.Verifying or SelfUpdateOperationState.Prepared or SelfUpdateOperationState.Available;
        RollbackBtn.IsEnabled = workerConnected && !inProgress && status.CanRollback;
        ClearQuarantineBtn.IsEnabled = workerConnected && !inProgress && status.QuarantinedVersions.Count > 0;
    }

    private void ApplySettingSelectors(SelfUpdateSettingsDto settings, bool isProductionChannelAuthenticated)
    {
        applyingState = true;
        try
        {
            SelectByTag(ChannelCombo, settings.Channel.ToString());
            SelectByTag(PolicyCombo, settings.Policy.ToString());
            SelectByTag(IntervalCombo, settings.CheckIntervalHours.ToString());

            AutomaticPolicyItem.IsEnabled = isProductionChannelAuthenticated;
            ChannelPolicyNoticeText.Visibility = isProductionChannelAuthenticated ? Visibility.Collapsed : Visibility.Visible;
        }
        finally
        {
            applyingState = false;
        }
    }

    private static void SelectByTag(ComboBox combo, string tag)
    {
        foreach (var obj in combo.Items)
        {
            if (obj is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0)
            combo.SelectedIndex = 0;
    }

    private void UpdateHistoryList(IReadOnlyList<SelfUpdateHistoryEntryDto> history)
    {
        var items = history
            .Take(8)
            .Select(h => new SelfUpdateHistoryItemView(
                $"{h.PreviousVersion} -> {h.TargetVersion} ({FormatOperationState(h.FinalState)})",
                h.Summary,
                h.TimestampUtc.ToLocalTime().ToString("dd/MM HH:mm")))
            .ToArray();
        HistoryItemsControl.ItemsSource = items;
        HistoryEmptyText.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplySignatureBadge(SignatureStatus status)
    {
        switch (status)
        {
            case SignatureStatus.Valid:
                SetBadge(SignatureBadgeBorder, SignatureBadgeText, "Assinatura válida", "StatusSuccess", "StatusSuccessSubtle");
                break;
            case SignatureStatus.ChannelNotConfigured:
                SetBadge(SignatureBadgeBorder, SignatureBadgeText, "Canal não configurado", "StatusWarning", "StatusWarningSubtle");
                break;
            case SignatureStatus.NotVerified:
                SetBadge(SignatureBadgeBorder, SignatureBadgeText, "Não verificado", "TextSecondary", "BgInput");
                break;
            case SignatureStatus.UntrustedKey:
                SetBadge(SignatureBadgeBorder, SignatureBadgeText, "Chave não confiável", "StatusError", "StatusErrorSubtle");
                break;
            case SignatureStatus.InvalidSignature:
                SetBadge(SignatureBadgeBorder, SignatureBadgeText, "Assinatura inválida", "StatusError", "StatusErrorSubtle");
                break;
            case SignatureStatus.MissingSignature:
                SetBadge(SignatureBadgeBorder, SignatureBadgeText, "Sem assinatura", "StatusError", "StatusErrorSubtle");
                break;
        }
    }

    private void ApplyOperationBadge(SelfUpdateOperationState state)
    {
        string label = FormatOperationState(state);
        switch (state)
        {
            case SelfUpdateOperationState.Completed:
            case SelfUpdateOperationState.Prepared:
                SetBadge(OperationStateBadgeBorder, OperationStateBadgeText, label, "StatusSuccess", "StatusSuccessSubtle");
                break;
            case SelfUpdateOperationState.Available:
            case SelfUpdateOperationState.Downloading:
            case SelfUpdateOperationState.Verifying:
            case SelfUpdateOperationState.WaitingForMaintenance:
            case SelfUpdateOperationState.StoppingComponents:
            case SelfUpdateOperationState.Applying:
            case SelfUpdateOperationState.StartingWorker:
            case SelfUpdateOperationState.Validating:
                SetBadge(OperationStateBadgeBorder, OperationStateBadgeText, label, "StatusInfo", "StatusInfoSubtle");
                break;
            case SelfUpdateOperationState.RollingBack:
            case SelfUpdateOperationState.RolledBack:
            case SelfUpdateOperationState.Quarantined:
                SetBadge(OperationStateBadgeBorder, OperationStateBadgeText, label, "StatusWarning", "StatusWarningSubtle");
                break;
            case SelfUpdateOperationState.Failed:
            case SelfUpdateOperationState.RecoveryRequired:
                SetBadge(OperationStateBadgeBorder, OperationStateBadgeText, label, "StatusError", "StatusErrorSubtle");
                break;
            default:
                SetBadge(OperationStateBadgeBorder, OperationStateBadgeText, label, "TextSecondary", "BgInput");
                break;
        }
    }

    public static string FormatOperationState(SelfUpdateOperationState state) => state switch
    {
        SelfUpdateOperationState.Idle => "Em espera",
        SelfUpdateOperationState.Available => "Atualização disponível",
        SelfUpdateOperationState.Downloading => "A descarregar",
        SelfUpdateOperationState.Verifying => "A verificar",
        SelfUpdateOperationState.Prepared => "Preparada",
        SelfUpdateOperationState.WaitingForMaintenance => "A aguardar manutenção",
        SelfUpdateOperationState.StoppingComponents => "A parar componentes",
        SelfUpdateOperationState.Applying => "A aplicar",
        SelfUpdateOperationState.StartingWorker => "A iniciar Worker",
        SelfUpdateOperationState.Validating => "A validar",
        SelfUpdateOperationState.Completed => "Concluída",
        SelfUpdateOperationState.RollingBack => "A reverter",
        SelfUpdateOperationState.RolledBack => "Revertida",
        SelfUpdateOperationState.Failed => "Falhou",
        SelfUpdateOperationState.Quarantined => "Em quarentena",
        SelfUpdateOperationState.RecoveryRequired => "Recuperação pendente",
        _ => state.ToString()
    };

    private void SetBadge(Border border, TextBlock label, string text, string fgResource, string bgResource)
    {
        label.Text = text;
        if (TryFindResource(fgResource) is Brush fg)
        {
            label.Foreground = fg;
            border.BorderBrush = fg;
        }
        if (TryFindResource(bgResource) is Brush bg)
            border.Background = bg;
    }

    private void RecomputeDirtyState()
    {
        bool dirty = currentSettings.Channel != savedSettings.Channel
            || currentSettings.Policy != savedSettings.Policy
            || currentSettings.CheckIntervalHours != savedSettings.CheckIntervalHours;
        if (hasUnsavedChanges != dirty)
        {
            hasUnsavedChanges = dirty;
            DirtyStateChanged?.Invoke();
        }
    }

    public void DiscardChanges()
    {
        currentSettings = savedSettings;
        ApplySettingSelectors(savedSettings, currentStatus?.IsProductionChannelAuthenticated ?? false);
        if (hasUnsavedChanges)
        {
            hasUnsavedChanges = false;
            DirtyStateChanged?.Invoke();
        }
    }

    public async Task SavePendingChangesAsync()
    {
        if (!hasUnsavedChanges) return;
        if (SettingsSaveRequested is not null)
            await SettingsSaveRequested(currentSettings);
        savedSettings = currentSettings;
        hasUnsavedChanges = false;
        DirtyStateChanged?.Invoke();
    }

    private async void OnSettingSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (applyingState) return;
        var channel = Enum.TryParse<UpdateChannel>((ChannelCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var ch)
            ? ch
            : currentSettings.Channel;
        var policy = Enum.TryParse<SelfUpdatePolicy>((PolicyCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var pol)
            ? pol
            : currentSettings.Policy;
        int interval = int.TryParse((IntervalCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int hrs)
            ? hrs
            : currentSettings.CheckIntervalHours;

        if (policy == SelfUpdatePolicy.Automatic && currentStatus is { IsProductionChannelAuthenticated: false })
        {
            applyingState = true;
            SelectByTag(PolicyCombo, currentSettings.Policy.ToString());
            applyingState = false;
            return;
        }

        var updated = currentSettings with
        {
            Channel = channel,
            Policy = policy,
            CheckIntervalHours = interval
        };
        currentSettings = updated;
        if (UseDeferredSave)
        {
            RecomputeDirtyState();
            return;
        }
        savedSettings = updated;
        if (SettingsSaveRequested is not null)
            await SettingsSaveRequested(updated);
    }

    private async void OnCheckNowClick(object sender, RoutedEventArgs e)
    {
        if (CheckNowRequested is not null) await CheckNowRequested();
    }

    private async void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        if (DownloadRequested is not null) await DownloadRequested();
    }

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (ApplyRequested is not null && !string.IsNullOrWhiteSpace(currentStatus?.AvailableVersion))
            await ApplyRequested(currentStatus.AvailableVersion);
    }

    private async void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (CancelRequested is not null) await CancelRequested();
    }

    private async void OnRollbackClick(object sender, RoutedEventArgs e)
    {
        if (RollbackRequested is not null) await RollbackRequested(currentStatus?.RollbackTargetVersion);
    }

    private async void OnClearQuarantineClick(object sender, RoutedEventArgs e)
    {
        if (ClearQuarantineRequested is not null) await ClearQuarantineRequested();
    }
}
