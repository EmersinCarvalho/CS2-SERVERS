using System.Windows;
using System.Windows.Controls;
using CS2Servers.Contracts;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class OperationProfilesUiTests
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
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void SettingsGovernanceView_ShowsProfileCards_PreSavePreview_Pause_NextAction_AndInstancePolicies()
    {
        RunSta(() =>
        {
            var view = new SettingsGovernanceView();
            view.ApplyInstances(
            [
                new InstancePolicyDisplayItem("lab-01", "Laboratório 01"),
                new InstancePolicyDisplayItem("lab-02", "Laboratório 02")
            ]);

            var settings = new GovernanceSettingsDto(
                AutonomousOperationProfile.Assisted,
                new MaintenancePolicyConfigDto(
                    true, true, true, [DayOfWeek.Monday], "03:00", "05:00", TimeZoneInfo.Utc.Id, 120,
                    ConnectedPlayersMaintenancePolicy.WarnAndDefer, false, 3, 15, 120, [300, 60], "Manutencao em {time}"),
                new NotificationRetentionSettingsDto(500, 30, true),
                new ExternalAlertSettingsDto(),
                "Retenção 30 dias",
                InstancePolicies:
                [
                    new InstanceOperationPolicyDto("lab-01", AutoStartWithManager: true, "04:00", "05:00", ConnectedPlayersMaintenancePolicy.ExecuteOnSchedule, NotifyOnFailure: false)
                ],
                IsAutomationPaused: true,
                AutomationPausedAtUtc: DateTimeOffset.UtcNow,
                AutomationPauseReason: "Torneio em curso",
                HasExplicitProfileChoice: true,
                ScheduleStatus: new OperationScheduleStatusDto(
                    AutonomousOperationProfile.Assisted,
                    true,
                    "Torneio em curso",
                    DateTimeOffset.UtcNow.AddHours(2),
                    "Automações pausadas temporariamente",
                    "Modo Semiautomático: aguarda confirmação.",
                    PendingConfirmationCount: 2,
                    PendingConfirmationSummary: "2 operações pendentes"));

            view.ApplySettings(settings);

            Assert.True(Assert.IsType<RadioButton>(view.FindName("ProfileAssistedCardBtn")).IsChecked);
            Assert.Contains("Pausado", Assert.IsType<TextBlock>(view.FindName("GovPauseStatusBadge")).Text);
            Assert.Equal("Retomar automações", Assert.IsType<Button>(view.FindName("GovTogglePauseBtn")).Content);
            Assert.Equal(Visibility.Visible, Assert.IsType<Button>(view.FindName("GovConfirmPendingBtn")).Visibility);
            Assert.Equal(Visibility.Visible, Assert.IsType<TextBlock>(view.FindName("GovDeferralReasonText")).Visibility);
            Assert.Contains("aguarda confirmação", Assert.IsType<TextBlock>(view.FindName("GovDeferralReasonText")).Text);

            var edited = view.BuildEditedSettings();
            Assert.Equal(ConnectedPlayersMaintenancePolicy.WarnAndDefer, edited.MaintenancePolicy.ConnectedPlayersPolicy);
            Assert.NotNull(edited.InstancePolicies);
            Assert.Equal(2, edited.InstancePolicies!.Count);
            var p1 = edited.InstancePolicies.First(p => p.InstanceId == "lab-01");
            Assert.True(p1.AutoStartWithManager);
            Assert.Equal("04:00", p1.MaintenanceWindowStartLocal);
            Assert.Equal(ConnectedPlayersMaintenancePolicy.ExecuteOnSchedule, p1.ConnectedPlayersPolicyOverride);
            Assert.False(p1.NotifyOnFailure);

            // Preview shows automatic and manual summaries before saving
            view.ShowProfilePreview(new AutonomousProfilePreviewDto(
                AutonomousOperationProfile.ConservativeAutonomous,
                "Automático selecionado",
                true,
                [],
                ["Atualizar base na janela"],
                ["Plugins Manual mantêm confirmação"]));
            Assert.Equal(Visibility.Visible, Assert.IsType<Border>(view.FindName("GovProfilePreviewBox")).Visibility);
            Assert.Single(Assert.IsType<ItemsControl>(view.FindName("GovAutoActionsList")).Items);
            Assert.Single(Assert.IsType<ItemsControl>(view.FindName("GovManualActionsList")).Items);

            // Pause toggle & Confirm pending events fire cleanly
            bool pauseEventFired = false;
            bool confirmEventFired = false;
            view.ToggleAutomationPauseRequested += (p, _) => { pauseEventFired = !p; return Task.CompletedTask; };
            view.ConfirmPendingMaintenanceRequested += () => { confirmEventFired = true; return Task.CompletedTask; };

            Assert.IsType<Button>(view.FindName("GovTogglePauseBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.IsType<Button>(view.FindName("GovConfirmPendingBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(pauseEventFired);
            Assert.True(confirmEventFired);
        });
    }
}
