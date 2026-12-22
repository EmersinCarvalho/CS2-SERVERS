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

public sealed record PlayersPolicyOptionItem(string Key, string Label);

public sealed record InstancePolicyDisplayItem(string InstanceId, string DisplayName);

public sealed class InstancePolicyRowView
{
    public static readonly IReadOnlyList<PlayersPolicyOptionItem> SharedOptions =
    [
        new("Global", "Usar global"),
        new(nameof(ConnectedPlayersMaintenancePolicy.DeferUntilEmpty), "Aguardar esvaziar"),
        new(nameof(ConnectedPlayersMaintenancePolicy.WarnAndDefer), "Avisar e adiar"),
        new(nameof(ConnectedPlayersMaintenancePolicy.ExecuteOnSchedule), "Executar no horário"),
        new(nameof(ConnectedPlayersMaintenancePolicy.WarnAndProceedWhenUrgent), "Avisar e avançar"),
        new(nameof(ConnectedPlayersMaintenancePolicy.BlockAlways), "Bloquear sempre")
    ];

    public required string InstanceId { get; init; }
    public required string DisplayName { get; init; }
    public bool AutoStartWithManager { get; set; }
    public string MaintenanceWindowStartLocal { get; set; } = "";
    public string MaintenanceWindowEndLocal { get; set; } = "";
    public string PlayersPolicyKey { get; set; } = "Global";
    public bool NotifyOnFailure { get; set; } = true;
    public IReadOnlyList<PlayersPolicyOptionItem> PlayersPolicyOptions => SharedOptions;

    public InstanceOperationPolicyDto ToDto()
    {
        ConnectedPlayersMaintenancePolicy? ov = null;
        if (!string.Equals(PlayersPolicyKey, "Global", StringComparison.OrdinalIgnoreCase) &&
            Enum.TryParse<ConnectedPlayersMaintenancePolicy>(PlayersPolicyKey, out var parsed))
        {
            ov = parsed;
        }
        return new InstanceOperationPolicyDto(
            InstanceId,
            AutoStartWithManager,
            string.IsNullOrWhiteSpace(MaintenanceWindowStartLocal) ? null : MaintenanceWindowStartLocal.Trim(),
            string.IsNullOrWhiteSpace(MaintenanceWindowEndLocal) ? null : MaintenanceWindowEndLocal.Trim(),
            ov,
            NotifyOnFailure);
    }
}

public partial class SettingsGovernanceView : UserControl
{
    private GovernanceSettingsDto? currentSettings;
    private IReadOnlyList<InstancePolicyDisplayItem> knownInstances = [];
    private List<InstancePolicyRowView> instanceRows = [];
    private bool suppressingProfileSync;

    public SettingsGovernanceView()
    {
        InitializeComponent();
        MaintTzBox.Text = TimeZoneInfo.Local.Id;
    }

    public event Func<GovernanceSettingsDto, string?, Task>? SaveGovernanceRequested;
    public event Func<AutonomousOperationProfile, Task<AutonomousProfilePreviewDto?>>? PreviewProfileRequested;
    public event Func<ApplyAutonomousProfileRequest, Task<AutonomousProfilePreviewDto?>>? ApplyProfileRequested;
    public event Func<bool, string?, Task>? ToggleAutomationPauseRequested;
    public event Func<Task>? ConfirmPendingMaintenanceRequested;
    public event Func<Task<GenericActionResponse?>>? TestExternalAlertRequested;
    public event Action<string>? NavigateModuleRequested;

    public void ApplyInstances(IReadOnlyList<InstancePolicyDisplayItem> instances)
    {
        knownInstances = instances;
        RebuildInstancePolicyRows();
    }

    public void ApplySettings(GovernanceSettingsDto settings)
    {
        currentSettings = settings;

        suppressingProfileSync = true;
        try
        {
            SelectComboByTag(GovProfileCombo, settings.SelectedProfile.ToString());
            SyncProfileCards(settings.SelectedProfile);
            GovAutostartWithProfileChk.IsEnabled = settings.SelectedProfile != AutonomousOperationProfile.Manual;
        }
        finally
        {
            suppressingProfileSync = false;
        }

        // Update operational status, pause/resume, next scheduled action & deferral reason
        string profileLabel = ToFriendlyProfileName(settings.SelectedProfile);
        if (settings.IsAutomationPaused)
        {
            GovPauseStatusBadge.Text = $"Pausado · {profileLabel}";
            GovPauseStatusBadge.Foreground = ResolveBrush("StatusWarning");
            GovPauseStatusBadgeBorder.BorderBrush = ResolveBrush("StatusWarning");
            GovPauseStatusBadgeBorder.Background = ResolveBrush("StatusWarningSubtle");
            GovTogglePauseBtn.Content = "Retomar automações";
        }
        else
        {
            GovPauseStatusBadge.Text = $"Perfil ativo: {profileLabel}";
            GovPauseStatusBadge.Foreground = ResolveBrush("AccentPrimary");
            GovPauseStatusBadgeBorder.BorderBrush = ResolveBrush("AccentPrimary");
            GovPauseStatusBadgeBorder.Background = ResolveBrush("AccentPrimarySubtle");
            GovTogglePauseBtn.Content = "Pausar automações";
        }

        var sched = settings.ScheduleStatus;
        if (sched is not null)
        {
            GovNextScheduledText.Text = $"Próxima ação: {sched.NextScheduledActionLabel}";
            if (!string.IsNullOrWhiteSpace(sched.ActiveDeferralReason))
            {
                GovDeferralReasonText.Text = $"Adiamento: {sched.ActiveDeferralReason}";
                GovDeferralReasonText.Visibility = Visibility.Visible;
            }
            else if (sched.PendingConfirmationCount > 0)
            {
                GovDeferralReasonText.Text = $"A aguardar confirmação: {sched.PendingConfirmationSummary ?? $"{sched.PendingConfirmationCount} operação(ões)"}";
                GovDeferralReasonText.Visibility = Visibility.Visible;
            }
            else
            {
                GovDeferralReasonText.Text = "";
                GovDeferralReasonText.Visibility = Visibility.Collapsed;
            }

            GovConfirmPendingBtn.Visibility = sched.PendingConfirmationCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            GovConfirmPendingBtn.Content = sched.PendingConfirmationCount == 1
                ? "Confirmar pendente (1)"
                : $"Confirmar pendentes ({sched.PendingConfirmationCount})";
        }
        else
        {
            GovNextScheduledText.Text = settings.IsAutomationPaused
                ? "Próxima ação: Automações pausadas temporariamente"
                : settings.SelectedProfile == AutonomousOperationProfile.Manual
                    ? "Próxima ação: Sem agendamento automático (modo Manual)"
                    : "Próxima ação: Sem janela ou tarefa agendada";
            GovDeferralReasonText.Visibility = settings.IsAutomationPaused && !string.IsNullOrWhiteSpace(settings.AutomationPauseReason)
                ? Visibility.Visible
                : Visibility.Collapsed;
            GovDeferralReasonText.Text = settings.IsAutomationPaused ? $"Motivo da pausa: {settings.AutomationPauseReason}" : "";
            GovConfirmPendingBtn.Visibility = Visibility.Collapsed;
        }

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

        RebuildInstancePolicyRows();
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

        var selectedProfile = GetSelectedProfile();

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

        var instPolicies = instanceRows.Count > 0
            ? instanceRows.Select(r => r.ToDto()).ToArray()
            : currentSettings?.InstancePolicies;

        return new GovernanceSettingsDto(
            selectedProfile,
            maint,
            notif,
            ext,
            currentSettings?.WorkerLogRetentionPolicySummary,
            instPolicies,
            currentSettings?.IsAutomationPaused ?? false,
            currentSettings?.AutomationPausedAtUtc,
            currentSettings?.AutomationPauseReason,
            currentSettings?.HasExplicitProfileChoice ?? false,
            currentSettings?.ScheduleStatus);
    }

    public void ShowProfilePreview(AutonomousProfilePreviewDto preview)
    {
        GovProfilePreviewBox.Visibility = Visibility.Visible;
        GovProfilePreviewTitle.Text = $"{ToFriendlyProfileName(preview.TargetProfile)}: {preview.Summary}";
        GovAutoActionsList.ItemsSource = (preview.AutomaticActionsSummary ?? GetDefaultAutoSummary(preview.TargetProfile))
            .Select(s => $"• {s}").ToArray();
        GovManualActionsList.ItemsSource = (preview.ManualActionsSummary ?? GetDefaultManualSummary(preview.TargetProfile))
            .Select(s => $"• {s}").ToArray();
        GovProfileDiffList.ItemsSource = preview.Changes;
        GovAutostartWithProfileChk.IsEnabled = preview.TargetProfile != AutonomousOperationProfile.Manual;
        if (preview.TargetProfile == AutonomousOperationProfile.Manual)
            GovAutostartWithProfileChk.IsChecked = false;
    }

    public IReadOnlyList<InstanceOperationPolicyDto> BuildInstancePolicies() =>
        instanceRows.Select(r => r.ToDto()).ToArray();

    private void RebuildInstancePolicyRows()
    {
        var savedMap = (currentSettings?.InstancePolicies ?? [])
            .ToDictionary(p => p.InstanceId, p => p, StringComparer.OrdinalIgnoreCase);

        var sourceList = knownInstances.Count > 0
            ? knownInstances
            : savedMap.Keys.Select(id => new InstancePolicyDisplayItem(id, id)).ToArray();

        instanceRows = sourceList.Select(inst =>
        {
            savedMap.TryGetValue(inst.InstanceId, out var p);
            return new InstancePolicyRowView
            {
                InstanceId = inst.InstanceId,
                DisplayName = inst.DisplayName,
                AutoStartWithManager = p?.AutoStartWithManager ?? false,
                MaintenanceWindowStartLocal = p?.MaintenanceWindowStartLocal ?? "",
                MaintenanceWindowEndLocal = p?.MaintenanceWindowEndLocal ?? "",
                PlayersPolicyKey = p?.ConnectedPlayersPolicyOverride?.ToString() ?? "Global",
                NotifyOnFailure = p?.NotifyOnFailure ?? true
            };
        }).ToList();

        GovInstancePoliciesList.ItemsSource = instanceRows;
        GovNoInstancesText.Visibility = instanceRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private AutonomousOperationProfile GetSelectedProfile()
    {
        var tag = (GovProfileCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return Enum.TryParse<AutonomousOperationProfile>(tag, out var ap)
            ? ap
            : (currentSettings?.SelectedProfile ?? AutonomousOperationProfile.Manual);
    }

    private void SyncProfileCards(AutonomousOperationProfile profile)
    {
        ProfileManualCardBtn.IsChecked = profile == AutonomousOperationProfile.Manual;
        ProfileAssistedCardBtn.IsChecked = profile == AutonomousOperationProfile.Assisted;
        ProfileAutoCardBtn.IsChecked = profile == AutonomousOperationProfile.ConservativeAutonomous;
    }

    private async void OnProfileCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag &&
            Enum.TryParse<AutonomousOperationProfile>(tag, out var target))
        {
            suppressingProfileSync = true;
            try { SelectComboByTag(GovProfileCombo, target.ToString()); }
            finally { suppressingProfileSync = false; }
            await ShowQuickLocalOrRemotePreviewAsync(target);
        }
    }

    private async void OnProfileComboSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (suppressingProfileSync || !IsLoaded) return;
        var target = GetSelectedProfile();
        SyncProfileCards(target);
        await ShowQuickLocalOrRemotePreviewAsync(target);
    }

    private async Task ShowQuickLocalOrRemotePreviewAsync(AutonomousOperationProfile target)
    {
        if (PreviewProfileRequested is not null)
        {
            try
            {
                var prev = await PreviewProfileRequested(target);
                if (prev is not null)
                {
                    ShowProfilePreview(prev);
                    return;
                }
            }
            catch { }
        }

        // Local immediate preview before saving (also works when Worker is offline)
        ShowProfilePreview(new AutonomousProfilePreviewDto(
            target,
            "Pré-visualização antes de guardar.",
            RequiresConfirmation: true,
            [],
            GetDefaultAutoSummary(target),
            GetDefaultManualSummary(target)));
    }

    private async void OnPreviewProfileClick(object sender, RoutedEventArgs e)
    {
        var target = GetSelectedProfile();
        await ShowQuickLocalOrRemotePreviewAsync(target);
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

            var msg = $"{prev.Summary}\n\n" +
                      "Ações automáticas:\n" + string.Join(Environment.NewLine, (prev.AutomaticActionsSummary ?? GetDefaultAutoSummary(target)).Select(a => $"• {a}")) +
                      "\n\nAlterações:\n" +
                      string.Join(Environment.NewLine, prev.Changes.Select(c => $"• [{c.Area}] {c.SettingName}: {c.BeforeValue} → {c.AfterValue}{(string.IsNullOrWhiteSpace(c.SecurityNote) ? "" : $" ({c.SecurityNote})")}"));
            if (MessageBox.Show(Window.GetWindow(this), msg, $"Confirmar perfil {ToFriendlyProfileName(target)}", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            bool? autostart = target == AutonomousOperationProfile.Manual
                ? false
                : GovAutostartWithProfileChk.IsChecked == true ? true : null;

            var applied = await ApplyProfileRequested(new ApplyAutonomousProfileRequest(
                target,
                Confirmed: true,
                $"Aplicado nas Definições ({ToFriendlyProfileName(target)})",
                ApplyWindowsAutostart: autostart,
                InstancePolicies: BuildInstancePolicies()));
            if (applied is not null) ShowProfilePreview(applied);
            GovFeedbackText.Text = $"Perfil '{ToFriendlyProfileName(target)}' guardado e aplicado.";
        }
        catch (Exception ex) { GovFeedbackText.Text = $"Erro ao aplicar perfil: {ex.Message}"; }
    }

    private async void OnTogglePauseClick(object sender, RoutedEventArgs e)
    {
        if (ToggleAutomationPauseRequested is null) return;
        bool currentlyPaused = currentSettings?.IsAutomationPaused == true;
        bool nextPaused = !currentlyPaused;
        try
        {
            await ToggleAutomationPauseRequested(nextPaused, nextPaused ? "Pausado temporariamente nas Definições" : null);
            GovFeedbackText.Text = nextPaused ? "Automações pausadas temporariamente." : "Automações retomadas.";
        }
        catch (Exception ex) { GovFeedbackText.Text = $"Erro ao alterar pausa: {ex.Message}"; }
    }

    private async void OnConfirmPendingClick(object sender, RoutedEventArgs e)
    {
        if (ConfirmPendingMaintenanceRequested is null) return;
        try
        {
            await ConfirmPendingMaintenanceRequested();
            GovFeedbackText.Text = "Operações pendentes confirmadas para execução.";
        }
        catch (Exception ex) { GovFeedbackText.Text = $"Erro ao confirmar pendentes: {ex.Message}"; }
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
            GovFeedbackText.Text = "Configurações guardadas.";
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

    public static string ToFriendlyProfileName(AutonomousOperationProfile profile) => profile switch
    {
        AutonomousOperationProfile.Manual => "Manual",
        AutonomousOperationProfile.Assisted => "Semiautomático",
        AutonomousOperationProfile.ConservativeAutonomous => "Automático",
        AutonomousOperationProfile.Custom => "Personalizado",
        _ => profile.ToString()
    };

    private static IReadOnlyList<string> GetDefaultAutoSummary(AutonomousOperationProfile p) => p switch
    {
        AutonomousOperationProfile.Assisted =>
        [
            "Opcionalmente arrancar o Worker com o Windows (HKCU Run).",
            "Arrancar automaticamente apenas as instâncias selecionadas.",
            "Verificar atualizações e preparar manutenção."
        ],
        AutonomousOperationProfile.ConservativeAutonomous =>
        [
            "Arrancar com o Windows e manter servidores ativos sem janela aberta.",
            "Arrancar e recuperar instâncias selecionadas após falha.",
            "Aplicar atualizações e manutenção na janela configurada respeitando jogadores."
        ],
        _ => ["Nenhuma ação automática será executada."]
    };

    private static IReadOnlyList<string> GetDefaultManualSummary(AutonomousOperationProfile p) => p switch
    {
        AutonomousOperationProfile.Assisted =>
        [
            "Confirmar antes de instalar atualizações.",
            "Confirmar antes de reiniciar servidores ativos."
        ],
        AutonomousOperationProfile.ConservativeAutonomous =>
        [
            "Plugins em modo Manual/Pinned exigem intervenção explícita.",
            "Atualização automática do próprio gestor bloqueada sem canal autenticado."
        ],
        _ =>
        [
            "Iniciar, parar e reiniciar servidores.",
            "Verificar e aplicar atualizações da base CS2, frameworks e plugins.",
            "Executar manutenção e backups."
        ]
    };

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
