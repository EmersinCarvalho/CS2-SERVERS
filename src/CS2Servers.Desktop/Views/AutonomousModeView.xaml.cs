using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;

namespace CS2Servers.Desktop.Views;

public enum AutonomousViewDisplayMode
{
    All,
    StartupOnly,
    TechnicalDiagnosticsOnly
}

public partial class AutonomousModeView : UserControl
{
    private bool applyingState;
    private AutonomousSettingsDto currentSettings = AutonomousSettingsStore.CreateDefaults();
    private AutonomousSettingsDto savedSettings = AutonomousSettingsStore.CreateDefaults();
    private AutonomousViewDisplayMode displayMode = AutonomousViewDisplayMode.All;
    private bool hasUnsavedChanges;

    public AutonomousModeView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateResponsiveColumns();
        ApplyDisplayMode();
        ApplyState(null, currentSettings, null, isWorkerModeEnabled: false);
    }

    public AutonomousViewDisplayMode DisplayMode
    {
        get => displayMode;
        set
        {
            if (displayMode == value) return;
            displayMode = value;
            ApplyDisplayMode();
            UpdateResponsiveColumns();
        }
    }

    public bool UseDeferredSave { get; set; }
    public bool HasUnsavedChanges => hasUnsavedChanges;
    public event Action? DirtyStateChanged;
    public event Action? TechnicalDetailsRequested;

    private void ApplyDisplayMode()
    {
        bool showStartup = displayMode is AutonomousViewDisplayMode.All or AutonomousViewDisplayMode.StartupOnly;
        bool showTech = displayMode is AutonomousViewDisplayMode.All or AutonomousViewDisplayMode.TechnicalDiagnosticsOnly;

        TelemetryWrapPanel.Visibility = showTech ? Visibility.Visible : Visibility.Collapsed;
        ServicesHealthCard.Visibility = showTech ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsBtn.Visibility = showTech ? Visibility.Visible : Visibility.Collapsed;

        StartWorkerBtn.Visibility = showStartup ? Visibility.Visible : Visibility.Collapsed;
        RestartWorkerBtn.Visibility = showStartup ? Visibility.Visible : Visibility.Collapsed;
        StopWorkerBtn.Visibility = showStartup ? Visibility.Visible : Visibility.Collapsed;
        StopAllBtn.Visibility = showStartup ? Visibility.Visible : Visibility.Collapsed;
        OpenLogsBtn.Visibility = showStartup ? Visibility.Visible : Visibility.Collapsed;
        TechnicalDetailsBtn.Visibility = displayMode == AutonomousViewDisplayMode.StartupOnly ? Visibility.Visible : Visibility.Collapsed;
        PrefsCard.Visibility = showStartup ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateResponsiveColumns()
    {
        if (displayMode == AutonomousViewDisplayMode.StartupOnly)
        {
            Grid.SetColumn(PrefsCard, 0);
            Grid.SetRow(PrefsCard, 0);
            GapCol.Width = new GridLength(0);
            HealthCol.Width = new GridLength(0);
            return;
        }

        if (displayMode == AutonomousViewDisplayMode.TechnicalDiagnosticsOnly)
        {
            Grid.SetColumn(ServicesHealthCard, 0);
            Grid.SetRow(ServicesHealthCard, 0);
            ServicesHealthCard.Margin = new Thickness(0);
            PrefsCol.Width = new GridLength(1, GridUnitType.Star);
            GapCol.Width = new GridLength(0);
            HealthCol.Width = new GridLength(0);
            return;
        }

        PrefsCol.Width = new GridLength(1, GridUnitType.Star);
        bool stacked = ActualWidth > 0 && ActualWidth < 680;
        if (stacked)
        {
            Grid.SetColumn(ServicesHealthCard, 0);
            Grid.SetRow(ServicesHealthCard, 1);
            ServicesHealthCard.Margin = new Thickness(0, 12, 0, 0);
            GapCol.Width = new GridLength(0);
            HealthCol.Width = new GridLength(0);
        }
        else
        {
            Grid.SetColumn(ServicesHealthCard, 2);
            Grid.SetRow(ServicesHealthCard, 0);
            ServicesHealthCard.Margin = new Thickness(0);
            GapCol.Width = new GridLength(16);
            HealthCol.Width = new GridLength(1, GridUnitType.Star);
        }
    }

    public event Func<AutonomousSettingsDto, Task>? SettingsSaveRequested;
    public event Func<bool, Task>? AutostartToggleRequested;
    public event Func<Task>? StartWorkerRequested;
    public event Func<Task>? RestartWorkerRequested;
    public event Func<Task>? StopWorkerRequested;
    public event Func<Task>? StopAllRequested;
    public event Func<Task>? DiagnosticsRequested;
    public event Action? OpenLogsRequested;

    public void ApplyState(
        WorkerStatusDto? status,
        AutonomousSettingsDto settings,
        double? ipcLatencyMs,
        bool isWorkerModeEnabled)
    {
        savedSettings = settings;
        if (!UseDeferredSave || !hasUnsavedChanges)
        {
            currentSettings = settings;
            ApplyCheckboxes(settings);
        }

        if (!isWorkerModeEnabled)
        {
            SetBadge("Modo local (sem Worker)", "StatusInfo", "StatusInfoSubtle");
            AutostartScopeText.Text = "A interface está em execução local (Worker não detetado ou desativado).";
            ApplyUnknownTelemetry();
            StartWorkerBtn.IsEnabled = false;
            RestartWorkerBtn.IsEnabled = false;
            StopWorkerBtn.IsEnabled = false;
            StopAllBtn.IsEnabled = false;
            DiagnosticsBtn.IsEnabled = false;
            MaintenanceWarningBanner.Visibility = Visibility.Collapsed;
            return;
        }

        if (status is { IsOnline: true })
        {
            SetBadge("Worker Online", "StatusSuccess", "StatusSuccessSubtle");
            AutostartScopeText.Text = $"Arranque automático: {status.AutostartScope}";
            VersionValueText.Text = $"v{status.Version} (IPC v{status.ProtocolVersion})";
            PidAndAccountText.Text = $"PID {status.ProcessId} · {status.WindowsAccount}";

            var up = TimeSpan.FromSeconds(Math.Max(0, status.UptimeSeconds));
            UptimeValueText.Text = $"{(int)up.TotalHours:00}:{up.Minutes:00}:{up.Seconds:00}";
            string cpu = status.CpuPercent is double c ? $"{c:F1}%" : "—";
            CpuRamValueText.Text = $"{cpu} · {status.PrivateMemoryMb:F1} MiB";
            LatencyValueText.Text = ipcLatencyMs is double ms ? $"{ms:F1} ms" : "Desconhecido";
            ManagedServersText.Text = $"{status.ManagedServersActive} ativo(s) / {status.ManagedServersTotal} total";
            LastActivityText.Text = status.LastActivityUtc is DateTimeOffset act
                ? $"Última atividade: {act.ToLocalTime():HH:mm:ss}"
                : "Última atividade: —";

            ServicesItemsControl.ItemsSource = status.Services;
            ServicesEmptyText.Visibility = status.Services.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (status.HasActiveNonInterruptibleMaintenance)
            {
                MaintenanceWarningText.Text = $"Manutenção não-interruptível em curso: {status.ActiveMaintenanceTitle ?? "Operação crítica"}. Evite parar o Worker durante esta operação.";
                MaintenanceWarningBanner.Visibility = Visibility.Visible;
            }
            else
            {
                MaintenanceWarningBanner.Visibility = Visibility.Collapsed;
            }

            StartWorkerBtn.IsEnabled = false;
            RestartWorkerBtn.IsEnabled = true;
            StopWorkerBtn.IsEnabled = true;
            StopAllBtn.IsEnabled = true;
            DiagnosticsBtn.IsEnabled = true;
        }
        else
        {
            SetBadge("Worker Offline", "StatusError", "StatusErrorSubtle");
            AutostartScopeText.Text = $"Worker desligado · {WindowsAutostartManager.LogonScopeDescription}";
            ApplyUnknownTelemetry();
            StartWorkerBtn.IsEnabled = true;
            RestartWorkerBtn.IsEnabled = false;
            StopWorkerBtn.IsEnabled = false;
            StopAllBtn.IsEnabled = false;
            DiagnosticsBtn.IsEnabled = false;
            MaintenanceWarningBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyUnknownTelemetry()
    {
        VersionValueText.Text = "Desconhecido";
        PidAndAccountText.Text = "Desconhecido";
        UptimeValueText.Text = "Desconhecido";
        CpuRamValueText.Text = "Desconhecido";
        LatencyValueText.Text = "Desconhecido";
        ManagedServersText.Text = "Desconhecido";
        LastActivityText.Text = "Última atividade: Desconhecido";
        ServicesItemsControl.ItemsSource = Array.Empty<WorkerServiceHealthDto>();
        ServicesEmptyText.Visibility = Visibility.Visible;
    }

    private void SetBadge(string text, string fgResource, string bgResource)
    {
        WorkerBadgeText.Text = text;
        if (TryFindResource(fgResource) is Brush fg)
        {
            WorkerBadgeText.Foreground = fg;
            WorkerBadgeBorder.BorderBrush = fg;
        }
        if (TryFindResource(bgResource) is Brush bg)
            WorkerBadgeBorder.Background = bg;
    }

    private void ApplyCheckboxes(AutonomousSettingsDto settings)
    {
        applyingState = true;
        try
        {
            StartWithWindowsCheck.IsChecked = settings.StartWithWindows;
            ContinueAfterUiCloseCheck.IsChecked = settings.ContinueAfterUiClose;
            RecoverWorkerCheck.IsChecked = settings.RecoverWorkerAfterFailure;
            RestoreServersCheck.IsChecked = settings.RestorePreviouslyActiveServers;
            AutoReconnectCheck.IsChecked = settings.AutoReconnectUi;
        }
        finally
        {
            applyingState = false;
        }
    }

    private AutonomousSettingsDto ReadDraftSettings() => currentSettings with
    {
        StartWithWindows = StartWithWindowsCheck.IsChecked == true,
        ContinueAfterUiClose = ContinueAfterUiCloseCheck.IsChecked == true,
        RecoverWorkerAfterFailure = RecoverWorkerCheck.IsChecked == true,
        RestorePreviouslyActiveServers = RestoreServersCheck.IsChecked == true,
        AutoReconnectUi = AutoReconnectCheck.IsChecked == true,
        UpdatedAtUtc = DateTimeOffset.UtcNow
    };

    private void RecomputeDirtyState()
    {
        bool dirty = StartWithWindowsCheck.IsChecked == true != savedSettings.StartWithWindows
            || ContinueAfterUiCloseCheck.IsChecked == true != savedSettings.ContinueAfterUiClose
            || RecoverWorkerCheck.IsChecked == true != savedSettings.RecoverWorkerAfterFailure
            || RestoreServersCheck.IsChecked == true != savedSettings.RestorePreviouslyActiveServers
            || AutoReconnectCheck.IsChecked == true != savedSettings.AutoReconnectUi;
        if (hasUnsavedChanges != dirty)
        {
            hasUnsavedChanges = dirty;
            DirtyStateChanged?.Invoke();
        }
    }

    public void DiscardChanges()
    {
        currentSettings = savedSettings;
        ApplyCheckboxes(savedSettings);
        if (hasUnsavedChanges)
        {
            hasUnsavedChanges = false;
            DirtyStateChanged?.Invoke();
        }
    }

    public async Task SavePendingChangesAsync()
    {
        if (!hasUnsavedChanges) return;
        bool autostartChanged = (StartWithWindowsCheck.IsChecked == true) != savedSettings.StartWithWindows;
        bool enableAutostart = StartWithWindowsCheck.IsChecked == true;
        var updated = ReadDraftSettings();

        if (autostartChanged && AutostartToggleRequested is not null)
            await AutostartToggleRequested(enableAutostart);
        if (SettingsSaveRequested is not null)
            await SettingsSaveRequested(updated);

        savedSettings = updated;
        currentSettings = updated;
        hasUnsavedChanges = false;
        DirtyStateChanged?.Invoke();
    }

    private async void OnAutostartCheckChanged(object sender, RoutedEventArgs e)
    {
        if (applyingState) return;
        if (UseDeferredSave)
        {
            currentSettings = ReadDraftSettings();
            RecomputeDirtyState();
            return;
        }
        bool enable = StartWithWindowsCheck.IsChecked == true;
        if (AutostartToggleRequested is not null)
            await AutostartToggleRequested(enable);
    }

    private async void OnSettingCheckChanged(object sender, RoutedEventArgs e)
    {
        if (applyingState) return;
        var updated = ReadDraftSettings();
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

    private void OnTechnicalDetailsClick(object sender, RoutedEventArgs e) => TechnicalDetailsRequested?.Invoke();

    private async void OnStartWorkerClick(object sender, RoutedEventArgs e)
    {
        if (StartWorkerRequested is not null) await StartWorkerRequested();
    }

    private async void OnRestartWorkerClick(object sender, RoutedEventArgs e)
    {
        if (RestartWorkerRequested is not null) await RestartWorkerRequested();
    }

    private async void OnStopWorkerClick(object sender, RoutedEventArgs e)
    {
        if (StopWorkerRequested is not null) await StopWorkerRequested();
    }

    private async void OnStopAllClick(object sender, RoutedEventArgs e)
    {
        if (StopAllRequested is not null) await StopAllRequested();
    }

    private async void OnDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        if (DiagnosticsRequested is not null) await DiagnosticsRequested();
    }

    private void OnOpenLogsClick(object sender, RoutedEventArgs e) => OpenLogsRequested?.Invoke();
}
