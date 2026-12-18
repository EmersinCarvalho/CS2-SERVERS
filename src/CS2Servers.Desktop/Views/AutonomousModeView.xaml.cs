using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;

namespace CS2Servers.Desktop.Views;

public partial class AutonomousModeView : UserControl
{
    private bool applyingState;
    private AutonomousSettingsDto currentSettings = AutonomousSettingsStore.CreateDefaults();

    public AutonomousModeView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateResponsiveColumns();
        ApplyState(null, currentSettings, null, isWorkerModeEnabled: false);
    }

    private void UpdateResponsiveColumns()
    {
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
        currentSettings = settings;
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

    private async void OnAutostartCheckChanged(object sender, RoutedEventArgs e)
    {
        if (applyingState) return;
        bool enable = StartWithWindowsCheck.IsChecked == true;
        if (AutostartToggleRequested is not null)
            await AutostartToggleRequested(enable);
    }

    private async void OnSettingCheckChanged(object sender, RoutedEventArgs e)
    {
        if (applyingState) return;
        var updated = currentSettings with
        {
            StartWithWindows = StartWithWindowsCheck.IsChecked == true,
            ContinueAfterUiClose = ContinueAfterUiCloseCheck.IsChecked == true,
            RecoverWorkerAfterFailure = RecoverWorkerCheck.IsChecked == true,
            RestorePreviouslyActiveServers = RestoreServersCheck.IsChecked == true,
            AutoReconnectUi = AutoReconnectCheck.IsChecked == true,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        currentSettings = updated;
        if (SettingsSaveRequested is not null)
            await SettingsSaveRequested(updated);
    }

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
