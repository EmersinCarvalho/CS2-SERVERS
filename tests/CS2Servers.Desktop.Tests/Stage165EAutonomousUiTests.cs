using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage165EAutonomousUiTests
{
    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Application.Current is null)
                {
                    try { _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown }; }
                    catch (InvalidOperationException) { }
                }

                bool hasDesignSystem = Application.Current!.Resources.MergedDictionaries
                    .Any(d => d.Source?.OriginalString.Contains("DesignSystem.xaml", StringComparison.OrdinalIgnoreCase) == true);
                if (!hasDesignSystem)
                {
                    Application.Current.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/CS2Servers.Desktop;component/Themes/DesignSystem.xaml", UriKind.Absolute)
                    });
                }

                action();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw failure;
    }

    [Fact]
    public void AutonomousModeView_BindsOnlineOfflineMaintenanceAndResponsive800x600Layout()
    {
        RunSta(() =>
        {
            var view = new AutonomousModeView();
            var settings = AutonomousSettingsStore.CreateDefaults() with
            {
                StartWithWindows = true,
                ContinueAfterUiClose = true,
                RecoverWorkerAfterFailure = true,
                RestorePreviouslyActiveServers = true,
                AutoReconnectUi = true
            };

            // 1. Offline Worker mode state
            view.ApplyState(null, settings, null, isWorkerModeEnabled: true);
            Assert.Equal("Worker Offline", view.WorkerBadgeText.Text);
            Assert.True(view.StartWorkerBtn.IsEnabled);
            Assert.False(view.StopWorkerBtn.IsEnabled);
            Assert.Equal("Desconhecido", view.VersionValueText.Text);
            Assert.Equal(Visibility.Collapsed, view.MaintenanceWarningBanner.Visibility);

            // 2. Online Worker + Active non-interruptible maintenance
            var onlineStatus = new WorkerStatusDto(
                true,
                "2.1.0",
                IpcProtocol.CurrentVersion,
                14520,
                1,
                "run01",
                "PC\\EmersonPc",
                "S-1-5-21-100",
                "C:\\profile",
                "C:\\lab",
                "c:\\lab\\cs2",
                DateTimeOffset.UtcNow.AddMinutes(-12),
                720,
                1.8,
                38.4,
                44.2,
                2,
                2,
                true,
                "Atualização AppID 730",
                DateTimeOffset.UtcNow,
                true,
                WindowsAutostartManager.LogonScopeDescription,
                [
                    new WorkerServiceHealthDto("Lifecycle", "Healthy", "2/2 ativos", DateTimeOffset.UtcNow),
                    new WorkerServiceHealthDto("Scheduler", "Healthy", "3 tarefas", DateTimeOffset.UtcNow)
                ]);

            view.ApplyState(onlineStatus, settings, 1.9, isWorkerModeEnabled: true);
            Assert.Equal("Worker Online", view.WorkerBadgeText.Text);
            Assert.False(view.StartWorkerBtn.IsEnabled);
            Assert.True(view.RestartWorkerBtn.IsEnabled);
            Assert.True(view.StopWorkerBtn.IsEnabled);
            Assert.True(view.StopAllBtn.IsEnabled);
            Assert.Equal(Visibility.Visible, view.MaintenanceWarningBanner.Visibility);
            Assert.Contains("Atualização AppID 730", view.MaintenanceWarningText.Text);
            Assert.Equal("2 ativo(s) / 2 total", view.ManagedServersText.Text);
            Assert.Equal($"{1.9:F1} ms", view.LatencyValueText.Text);
            Assert.True(view.StartWithWindowsCheck.IsChecked);

            // 3. Measure & arrange at compact 800x600 width (~540px content host) without overflow
            view.Measure(new Size(540, 800));
            view.Arrange(new Rect(0, 0, 540, view.DesiredSize.Height));
            Assert.True(view.DesiredSize.Width <= 540.5, $"DesiredWidth={view.DesiredSize.Width}");

            // 4. Verify key AutomationIds are present
            Assert.Equal("AutoWorkerStatusBadge", AutomationProperties.GetAutomationId(view.WorkerBadgeText));
            Assert.Equal("AutoToggleStartWithWindows", AutomationProperties.GetAutomationId(view.StartWithWindowsCheck));
            Assert.Equal("AutoStartWorkerBtn", AutomationProperties.GetAutomationId(view.StartWorkerBtn));
        });
    }

    [Fact]
    public void AutonomousModeView_ToggleCallbacksEmitUpdatedSettings()
    {
        RunSta(() =>
        {
            var view = new AutonomousModeView();
            view.ApplyState(null, AutonomousSettingsStore.CreateDefaults(), null, isWorkerModeEnabled: true);

            AutonomousSettingsDto? saved = null;
            bool? autostartArg = null;
            view.SettingsSaveRequested += dto => { saved = dto; return Task.CompletedTask; };
            view.AutostartToggleRequested += val => { autostartArg = val; return Task.CompletedTask; };

            view.AutoReconnectCheck.IsChecked = false;
            Assert.NotNull(saved);
            Assert.False(saved!.AutoReconnectUi);

            view.StartWithWindowsCheck.IsChecked = true;
            Assert.True(autostartArg);
        });
    }

    [Fact]
    public void CloseActionDialog_ConstructsAllFourChoicesWithMaintenanceBanner()
    {
        RunSta(() =>
        {
            var dlg = new CloseActionDialog(2, continueAfterUiCloseDefault: true, hasActiveMaintenance: true, "Backup completo em curso");
            dlg.Measure(new Size(600, 600));
            dlg.Arrange(new Rect(0, 0, 540, dlg.DesiredSize.Height));

            Assert.Equal(WorkerCloseChoice.Cancel, dlg.SelectedChoice);
            var ids = FindAllAutomationIds(dlg).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("CloseChoiceUiOnlyBtn", ids);
            Assert.Contains("CloseChoiceStopWorkerOnlyBtn", ids);
            Assert.Contains("CloseChoiceStopAllBtn", ids);
            Assert.Contains("CloseChoiceCancelBtn", ids);
        });
    }

    private static IEnumerable<string> FindAllAutomationIds(DependencyObject root)
    {
        string id = AutomationProperties.GetAutomationId(root);
        if (!string.IsNullOrEmpty(id))
            yield return id;

        if (root is ContentControl { Content: DependencyObject contentObj })
        {
            foreach (string childId in FindAllAutomationIds(contentObj))
                yield return childId;
        }
        else if (root is Panel panel)
        {
            foreach (UIElement child in panel.Children)
            {
                foreach (string childId in FindAllAutomationIds(child))
                    yield return childId;
            }
        }
    }
}
