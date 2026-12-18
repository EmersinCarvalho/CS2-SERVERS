using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Core.Updates;

namespace CS2Servers.Desktop.Views;

public sealed record ComponentMatrixRowView(
    string Name,
    string Policy,
    string VersionPair,
    string OriginAndNextCheck,
    string StateLabel,
    Brush StateBrush);

public partial class SettingsGovernanceView : UserControl
{
    private GovernanceSettingsDto? currentSettings;

    public SettingsGovernanceView()
    {
        InitializeComponent();
        MaintTzBox.Text = TimeZoneInfo.Local.Id;
    }

    public event Func<GovernanceSettingsDto, string?, Task>? SaveGovernanceRequested;
    public event Func<AutonomousOperationProfile, Task<AutonomousProfilePreviewDto?>>? PreviewProfileRequested;
    public event Func<ApplyAutonomousProfileRequest, Task<AutonomousProfilePreviewDto?>>? ApplyProfileRequested;
    public event Func<Task<GenericActionResponse?>>? TestExternalAlertRequested;
    public event Action<string>? NavigateModuleRequested;

    public void ApplySettings(GovernanceSettingsDto settings)
    {
        currentSettings = settings;

        SelectComboByTag(GovProfileCombo, settings.SelectedProfile.ToString());

        var m = settings.MaintenancePolicy;
        var days = new HashSet<DayOfWeek>(m.AllowedDaysOfWeek);
        DayMonChk.IsChecked = days.Contains(DayOfWeek.Monday);
        DayTueChk.IsChecked = days.Contains(DayOfWeek.Tuesday);
        DayWedChk.IsChecked = days.Contains(DayOfWeek.Wednesday);
        DayThuChk.IsChecked = days.Contains(DayOfWeek.Thursday);
        DayFriChk.IsChecked = days.Contains(DayOfWeek.Friday);
        DaySatChk.IsChecked = days.Contains(DayOfWeek.Saturday);
        DaySunChk.IsChecked = days.Contains(DayOfWeek.Sunday);

        MaintStartBox.Text = m.WindowStartLocal ?? "03:00";
        MaintEndBox.Text = m.WindowEndLocal ?? "06:00";
        MaintTzBox.Text = string.IsNullOrWhiteSpace(m.TimeZoneId) ? TimeZoneInfo.Local.Id : m.TimeZoneId;
        MaintMaxDeferBox.Text = m.MaxDeferMinutes.ToString(CultureInfo.InvariantCulture);
        SelectComboByTag(MaintPlayersPolicyCombo, m.ConnectedPlayersPolicy.ToString());
        MaintWarningsBox.Text = string.Join(", ", m.WarningScheduleSeconds);
        MaintTemplateBox.Text = m.WarningMessageTemplate;
        MaintOnlyEmptyChk.IsChecked = m.OnlyWhenNoHumanPlayers;
        MaintNeverZeroChk.IsChecked = m.NeverAssumeUnknownPlayersZero;
        MaintUrgentBypassChk.IsChecked = m.AllowUrgentSecurityBypass;

        var n = settings.NotificationRetention;
        NotifMaxRetainedBox.Text = n.MaxRetainedNotifications.ToString(CultureInfo.InvariantCulture);
        NotifRetentionDaysBox.Text = n.RetentionDays.ToString(CultureInfo.InvariantCulture);
        NotifBadgesChk.IsChecked = n.ShowDesktopToastBadges;

        var ext = settings.ExternalAlerts;
        AlertEnabledChk.IsChecked = ext.Enabled;
        AlertMinIntervalBox.Text = ext.MinIntervalSeconds.ToString(CultureInfo.InvariantCulture);
        AlertMaskedStatusText.Text = string.IsNullOrWhiteSpace(ext.MaskedWebhookDisplay)
            ? "Webhook: Não configurado"
            : $"Webhook: {ext.MaskedWebhookDisplay}";
        AlertCritChk.IsChecked = ext.NotifyCriticalAlerts;
        AlertFailChk.IsChecked = ext.NotifyServerFailures;
        AlertRecChk.IsChecked = ext.NotifyRecoveries;
        AlertUpdChk.IsChecked = ext.NotifyUpdatesCompleted;
        AlertRbChk.IsChecked = ext.NotifyRollbacks;
        AlertBkChk.IsChecked = ext.NotifyBackupFailures;

        if (!string.IsNullOrWhiteSpace(settings.WorkerLogRetentionPolicySummary))
            GovBackupRetentionSummary.Text = settings.WorkerLogRetentionPolicySummary;
    }

    public void ApplyComponentMatrix(ComponentUpdateStoreDocument? doc, SelfUpdateStatusDto? selfUpdate)
    {
        var rows = new List<ComponentMatrixRowView>();
        if (doc is not null)
        {
            foreach (var r in doc.Components)
            {
                string next = r.NextCheckUtc is DateTimeOffset n ? $"Próx: {n.ToLocalTime():dd/MM HH:mm}" : "Sem agendamento";
                string ver = $"{r.InstalledVersion ?? "—"} → {r.LatestAvailableVersion ?? "—"}";
                rows.Add(new ComponentMatrixRowView(
                    r.DisplayName,
                    r.Policy.ToString(),
                    ver,
                    $"{r.OfficialSource} · {next}",
                    r.State.ToDisplayLabel(),
                    ResolveStateBrush(r.State)));
            }
        }
        else
        {
            foreach (ManagedComponentKind k in Enum.GetValues<ManagedComponentKind>())
            {
                rows.Add(new ComponentMatrixRowView(
                    k.ToDisplayName(),
                    "Manual",
                    "— → —",
                    k.ToOfficialSource(),
                    "Sem dados",
                    ResolveBrush("TextTertiary")));
            }
        }

        // Component #8: Manager itself (Self-Update)
        string mgrPolicy = selfUpdate?.Policy.ToString() ?? "Manual";
        string mgrVer = selfUpdate is null
            ? $"v{CS2Servers.Core.AppMetadata.Version} → —"
            : $"v{selfUpdate.InstalledVersion} → {selfUpdate.AvailableVersion ?? "—"}";
        string mgrNext = selfUpdate?.NextCheckUtc is DateTimeOffset mn ? $"Próx: {mn.ToLocalTime():dd/MM HH:mm}" : (selfUpdate?.OfficialOriginLabel ?? "Canal oficial");
        string mgrState = selfUpdate is null ? "Desconhecido" : selfUpdate.PhaseMessage;
        Brush mgrBrush = ResolveBrush("AccentPrimary");
        rows.Add(new ComponentMatrixRowView("Próprio gestor (V2)", mgrPolicy, mgrVer, mgrNext, mgrState, mgrBrush));

        ComponentMatrixList.ItemsSource = rows;
    }

    public void SetVisibleSection(int sectionIndex)
    {
        bool showAll = sectionIndex == 0;
        SectionProfileCard.Visibility = showAll || sectionIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        SectionUpdatesCard.Visibility = showAll || sectionIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
        SectionMaintenanceCard.Visibility = showAll || sectionIndex == 5 ? Visibility.Visible : Visibility.Collapsed;
        SectionRecoveryBackupGrid.Visibility = showAll || sectionIndex == 6 || sectionIndex == 7 ? Visibility.Visible : Visibility.Collapsed;
        SectionRecoveryCard.Visibility = showAll || sectionIndex == 6 ? Visibility.Visible : Visibility.Collapsed;
        SectionBackupsCard.Visibility = showAll || sectionIndex == 7 ? Visibility.Visible : Visibility.Collapsed;
        SectionNotificationsCard.Visibility = showAll || sectionIndex == 8 ? Visibility.Visible : Visibility.Collapsed;
        SectionSecurityCard.Visibility = showAll || sectionIndex == 9 ? Visibility.Visible : Visibility.Collapsed;
    }

    public GovernanceSettingsDto BuildEditedSettings()
    {
        var days = new List<DayOfWeek>();
        if (DayMonChk.IsChecked == true) days.Add(DayOfWeek.Monday);
        if (DayTueChk.IsChecked == true) days.Add(DayOfWeek.Tuesday);
        if (DayWedChk.IsChecked == true) days.Add(DayOfWeek.Wednesday);
        if (DayThuChk.IsChecked == true) days.Add(DayOfWeek.Thursday);
        if (DayFriChk.IsChecked == true) days.Add(DayOfWeek.Friday);
        if (DaySatChk.IsChecked == true) days.Add(DayOfWeek.Saturday);
        if (DaySunChk.IsChecked == true) days.Add(DayOfWeek.Sunday);

        var warnings = MaintWarningsBox.Text
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : -1)
            .Where(v => v > 0)
            .Distinct()
            .OrderByDescending(v => v)
            .ToArray();
        if (warnings.Length == 0) warnings = [600, 300, 60, 30];

        var policyTag = (MaintPlayersPolicyCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var connPolicy = Enum.TryParse<ConnectedPlayersMaintenancePolicy>(policyTag, out var cp)
            ? cp
            : ConnectedPlayersMaintenancePolicy.DeferUntilEmpty;

        int maxDefer = int.TryParse(MaintMaxDeferBox.Text.Trim(), out int md) ? Math.Clamp(md, 0, 1440) : 120;
        int maxRet = int.TryParse(NotifMaxRetainedBox.Text.Trim(), out int mr) ? Math.Clamp(mr, 50, 5000) : 500;
        int retDays = int.TryParse(NotifRetentionDaysBox.Text.Trim(), out int rd) ? Math.Clamp(rd, 1, 365) : 30;
        int minInterval = int.TryParse(AlertMinIntervalBox.Text.Trim(), out int mi) ? Math.Clamp(mi, 5, 3600) : 30;

        var profileTag = (GovProfileCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var selectedProfile = Enum.TryParse<AutonomousOperationProfile>(profileTag, out var ap)
            ? ap
            : (currentSettings?.SelectedProfile ?? AutonomousOperationProfile.Manual);

        var maint = new MaintenancePolicyConfigDto(
            OnlyWhenNoHumanPlayers: MaintOnlyEmptyChk.IsChecked == true,
            NeverAssumeUnknownPlayersZero: MaintNeverZeroChk.IsChecked != false,
            RequireExplicitAuthorizationForDestructive: true,
            AllowedDaysOfWeek: days,
            WindowStartLocal: string.IsNullOrWhiteSpace(MaintStartBox.Text) ? null : MaintStartBox.Text.Trim(),
            WindowEndLocal: string.IsNullOrWhiteSpace(MaintEndBox.Text) ? null : MaintEndBox.Text.Trim(),
            TimeZoneId: string.IsNullOrWhiteSpace(MaintTzBox.Text) ? TimeZoneInfo.Local.Id : MaintTzBox.Text.Trim(),
            MaxDeferMinutes: maxDefer,
            ConnectedPlayersPolicy: connPolicy,
            AllowUrgentSecurityBypass: MaintUrgentBypassChk.IsChecked == true,
            MaxAttempts: currentSettings?.MaintenancePolicy.MaxAttempts ?? 3,
            BaseBackoffMinutes: currentSettings?.MaintenancePolicy.BaseBackoffMinutes ?? 15,
            MaxBackoffMinutes: currentSettings?.MaintenancePolicy.MaxBackoffMinutes ?? 120,
            WarningScheduleSeconds: warnings,
            WarningMessageTemplate: string.IsNullOrWhiteSpace(MaintTemplateBox.Text) ? "Servidor em manutencao em {time}." : MaintTemplateBox.Text.Trim());

        var notif = new NotificationRetentionSettingsDto(maxRet, retDays, NotifBadgesChk.IsChecked != false);
        var ext = new ExternalAlertSettingsDto(
            Enabled: AlertEnabledChk.IsChecked == true,
            ChannelType: "DiscordWebhook",
            ProtectedWebhookUrl: currentSettings?.ExternalAlerts.ProtectedWebhookUrl,
            MaskedWebhookDisplay: currentSettings?.ExternalAlerts.MaskedWebhookDisplay,
            NotifyCriticalAlerts: AlertCritChk.IsChecked == true,
            NotifyServerFailures: AlertFailChk.IsChecked == true,
            NotifyRecoveries: AlertRecChk.IsChecked == true,
            NotifyUpdatesCompleted: AlertUpdChk.IsChecked == true,
            NotifyRollbacks: AlertRbChk.IsChecked == true,
            NotifyBackupFailures: AlertBkChk.IsChecked == true,
            MinIntervalSeconds: minInterval);

        return new GovernanceSettingsDto(selectedProfile, maint, notif, ext, currentSettings?.WorkerLogRetentionPolicySummary);
    }

    public void ShowProfilePreview(AutonomousProfilePreviewDto preview)
    {
        GovProfilePreviewBox.Visibility = Visibility.Visible;
        GovProfilePreviewTitle.Text = $"{preview.TargetProfile}: {preview.Summary}";
        GovProfileDiffList.ItemsSource = preview.Changes;
    }

    private AutonomousOperationProfile GetSelectedProfile()
    {
        var tag = (GovProfileCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return Enum.TryParse<AutonomousOperationProfile>(tag, out var ap) ? ap : AutonomousOperationProfile.Manual;
    }

    private async void OnPreviewProfileClick(object sender, RoutedEventArgs e)
    {
        if (PreviewProfileRequested is null) return;
        try
        {
            var prev = await PreviewProfileRequested(GetSelectedProfile());
            if (prev is not null) ShowProfilePreview(prev);
        }
        catch (Exception ex) { GovFeedbackText.Text = $"Erro na pré-visualização: {ex.Message}"; }
    }

    private async void OnApplyProfileClick(object sender, RoutedEventArgs e)
    {
        if (PreviewProfileRequested is null || ApplyProfileRequested is null) return;
        var target = GetSelectedProfile();
        try
        {
            var prev = await PreviewProfileRequested(target);
            if (prev is null) return;
            ShowProfilePreview(prev);

            var msg = $"{prev.Summary}\n\nAlterações:\n" +
                      string.Join(Environment.NewLine, prev.Changes.Select(c => $"• [{c.Area}] {c.SettingName}: {c.BeforeValue} → {c.AfterValue}{(string.IsNullOrWhiteSpace(c.SecurityNote) ? "" : $" ({c.SecurityNote})")}"));
            if (MessageBox.Show(Window.GetWindow(this), msg, $"Confirmar perfil {target}", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            var applied = await ApplyProfileRequested(new ApplyAutonomousProfileRequest(target, Confirmed: true, "Aplicado nas Configurações"));
            if (applied is not null) ShowProfilePreview(applied);
            GovFeedbackText.Text = $"Perfil '{target}' aplicado.";
        }
        catch (Exception ex) { GovFeedbackText.Text = $"Erro ao aplicar perfil: {ex.Message}"; }
    }

    private async void OnSaveGovernanceClick(object sender, RoutedEventArgs e)
    {
        if (SaveGovernanceRequested is null) return;
        try
        {
            var edited = BuildEditedSettings();
            string? plainWebhook = string.IsNullOrWhiteSpace(AlertWebhookInputBox.Text) ? null : AlertWebhookInputBox.Text.Trim();
            await SaveGovernanceRequested(edited, plainWebhook);
            AlertWebhookInputBox.Text = "";
            GovFeedbackText.Text = "Configurações centrais guardadas.";
        }
        catch (Exception ex) { GovFeedbackText.Text = $"Erro ao guardar: {ex.Message}"; }
    }

    private async void OnTestAlertClick(object sender, RoutedEventArgs e)
    {
        if (TestExternalAlertRequested is null) return;
        GovFeedbackText.Text = "A testar canal Discord externo...";
        try
        {
            var resp = await TestExternalAlertRequested();
            GovFeedbackText.Text = resp?.Summary ?? "Pedido concluído.";
        }
        catch (Exception ex) { GovFeedbackText.Text = $"Falha no teste externo: {ex.Message}"; }
    }

    private void OnOpenAutomationsClick(object sender, RoutedEventArgs e) => NavigateModuleRequested?.Invoke("Automations");
    private void OnOpenCs2BaseClick(object sender, RoutedEventArgs e) => NavigateModuleRequested?.Invoke("Cs2Base");
    private void OnOpenExtensionsClick(object sender, RoutedEventArgs e) => NavigateModuleRequested?.Invoke("Extensions");
    private void OnOpenBackupsClick(object sender, RoutedEventArgs e) => NavigateModuleRequested?.Invoke("Backups");

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private Brush ResolveStateBrush(ComponentUpdateState state) => state switch
    {
        ComponentUpdateState.UpToDate or ComponentUpdateState.Restored => ResolveBrush("StatusSuccess"),
        ComponentUpdateState.Failed or ComponentUpdateState.Incompatible => ResolveBrush("StatusError"),
        ComponentUpdateState.UpdateAvailable or ComponentUpdateState.WaitingForMaintenance => ResolveBrush("StatusWarning"),
        _ => ResolveBrush("AccentPrimary")
    };

    private Brush ResolveBrush(string key) => TryFindResource(key) as Brush ?? Brushes.White;
}
