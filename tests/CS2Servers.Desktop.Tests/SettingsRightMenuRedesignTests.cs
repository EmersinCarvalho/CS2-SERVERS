using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class SettingsRightMenuRedesignTests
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
    public void SettingsSearchCatalog_Has10Sections_AndMatchesOptionsIgnoringAccents()
    {
        Assert.Equal(10, SettingsSearchCatalog.Sections.Count);
        Assert.Empty(SettingsSearchCatalog.Search("   "));
        Assert.Empty(SettingsSearchCatalog.Search("xyznonexistenttoken"));

        var webhookHits = SettingsSearchCatalog.Search("webhook");
        Assert.Contains(webhookHits, h => h.Section == SettingsSectionId.Alerts);

        var perfilHits = SettingsSearchCatalog.Search("semiautomatico");
        Assert.Contains(perfilHits, h => h.Section == SettingsSectionId.OperationProfiles);

        var diagHits = SettingsSearchCatalog.Search("pid");
        Assert.Contains(diagHits, h => h.Section == SettingsSectionId.Diagnostics);

        var dpapiHits = SettingsSearchCatalog.Search("DPAPI");
        Assert.Contains(dpapiHits, h => h.Section == SettingsSectionId.Security);
    }

    [Fact]
    public void PanelViewModel_HidesGlobalRightPanelOnSettings()
    {
        using var panel = new PanelViewModel();
        panel.ActiveSection = NavSection.Dashboard;
        Assert.False(panel.HideGlobalRightPanel);

        panel.ActiveSection = NavSection.Settings;
        Assert.True(panel.HideGlobalRightPanel);
    }

    [Fact]
    public void AutonomousModeView_SeparatesStartupAndTechnicalDiagnostics_AndSupportsDeferredSave()
    {
        RunSta(() =>
        {
            var defaults = AutonomousSettingsStore.CreateDefaults();
            var view = new AutonomousModeView
            {
                DisplayMode = AutonomousViewDisplayMode.StartupOnly,
                UseDeferredSave = true
            };
            view.ApplyState(null, defaults, null, isWorkerModeEnabled: true);

            Assert.Equal(Visibility.Collapsed, Assert.IsType<WrapPanel>(view.FindName("TelemetryWrapPanel")).Visibility);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(view.FindName("ServicesHealthCard")).Visibility);
            Assert.Equal(Visibility.Visible, Assert.IsType<Button>(view.FindName("TechnicalDetailsBtn")).Visibility);
            Assert.Equal(Visibility.Visible, Assert.IsType<Border>(view.FindName("PrefsCard")).Visibility);

            bool techRequested = false;
            view.TechnicalDetailsRequested += () => techRequested = true;
            Assert.IsType<Button>(view.FindName("TechnicalDetailsBtn")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(techRequested);

            // Deferred save: editing marks dirty without immediately invoking Save
            bool saveCalled = false;
            view.SettingsSaveRequested += _ => { saveCalled = true; return Task.CompletedTask; };
            bool dirtyNotified = false;
            view.DirtyStateChanged += () => dirtyNotified = true;

            var chk = Assert.IsType<CheckBox>(view.FindName("ContinueAfterUiCloseCheck"));
            chk.IsChecked = !defaults.ContinueAfterUiClose;
            Assert.True(view.HasUnsavedChanges);
            Assert.True(dirtyNotified);
            Assert.False(saveCalled);

            // Refresh while dirty preserves user draft
            view.ApplyState(null, defaults, null, isWorkerModeEnabled: true);
            Assert.Equal(!defaults.ContinueAfterUiClose, chk.IsChecked);

            // Discard restores baseline
            view.DiscardChanges();
            Assert.False(view.HasUnsavedChanges);
            Assert.Equal(defaults.ContinueAfterUiClose, chk.IsChecked);

            // TechnicalDiagnosticsOnly shows telemetry & services in Column 0 (Star width), hides startup buttons/prefs
            var diagView = new AutonomousModeView { DisplayMode = AutonomousViewDisplayMode.TechnicalDiagnosticsOnly };
            Assert.Equal(Visibility.Visible, Assert.IsType<WrapPanel>(diagView.FindName("TelemetryWrapPanel")).Visibility);
            var servicesCard = Assert.IsType<Border>(diagView.FindName("ServicesHealthCard"));
            Assert.Equal(Visibility.Visible, servicesCard.Visibility);
            Assert.Equal(0, Grid.GetColumn(servicesCard));
            Assert.True(Assert.IsType<ColumnDefinition>(diagView.FindName("PrefsCol")).Width.IsStar);
            Assert.Equal(0, Assert.IsType<ColumnDefinition>(diagView.FindName("HealthCol")).Width.Value);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(diagView.FindName("PrefsCard")).Visibility);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<Button>(diagView.FindName("TechnicalDetailsBtn")).Visibility);
        });
    }

    [Fact]
    public void ManagerUpdateView_DeferredSave_TracksDirtyAndDiscards()
    {
        RunSta(() =>
        {
            var view = new ManagerUpdateView { UseDeferredSave = true };
            view.ApplyState(null, isWorkerConnected: false);
            Assert.False(view.HasUnsavedChanges);

            bool saveCalled = false;
            view.SettingsSaveRequested += _ => { saveCalled = true; return Task.CompletedTask; };
            var combo = Assert.IsType<ComboBox>(view.FindName("ChannelCombo"));
            combo.SelectedIndex = 1; // Preview
            Assert.True(view.HasUnsavedChanges);
            Assert.False(saveCalled);

            view.DiscardChanges();
            Assert.False(view.HasUnsavedChanges);
            Assert.Equal(0, combo.SelectedIndex);
        });
    }

    [Fact]
    public void SettingsGovernanceView_UnifiedSaveBar_PreservesDraftAcrossSections_AndAdaptsToMultiDpiWidths()
    {
        RunSta(() =>
        {
            var view = new SettingsGovernanceView { UseUnifiedSaveBar = true };
            var baseline = new GovernanceSettingsDto(
                AutonomousOperationProfile.Manual,
                new MaintenancePolicyConfigDto(
                    true, true, true, [DayOfWeek.Monday], "03:00", "05:00", TimeZoneInfo.Utc.Id, 120,
                    ConnectedPlayersMaintenancePolicy.DeferUntilEmpty, false, 3, 15, 120, [300, 60], "Manutencao em {time}"),
                new NotificationRetentionSettingsDto(500, 30, true),
                new ExternalAlertSettingsDto());

            view.ApplySettings(baseline);
            Assert.False(view.HasUnsavedChanges);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<Button>(view.FindName("GovApplyProfileBtn")).Visibility);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<Button>(view.FindName("GovSaveMaintBtn")).Visibility);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<Button>(view.FindName("GovSaveAlertsBtn")).Visibility);

            // Switch to Alerts, edit retention days -> dirty
            view.SetVisibleSettingsSection(SettingsSectionId.Alerts);
            var daysBox = Assert.IsType<TextBox>(view.FindName("NotifRetentionDaysBox"));
            daysBox.Text = "45";
            Assert.True(view.HasUnsavedChanges);

            // Switch to Maintenance and back to Alerts -> draft preserved
            view.SetVisibleSettingsSection(SettingsSectionId.Maintenance);
            Assert.True(view.HasUnsavedChanges);
            view.SetVisibleSettingsSection(SettingsSectionId.Alerts);
            Assert.Equal("45", daysBox.Text);

            // Discard restores 30
            view.DiscardChanges();
            Assert.False(view.HasUnsavedChanges);
            Assert.Equal("30", daysBox.Text);

            // Multi-DPI effective widths for 800x600 & 1366x768 @ 100%, 125%, 150%
            var profileGrid = Assert.IsType<UniformGrid>(view.FindName("ProfileCardsGrid"));
            var maint1 = Assert.IsType<UniformGrid>(view.FindName("MaintRow1Grid"));
            foreach (double width in new[] { 800.0, 640.0, 533.0, 1366.0, 1093.0, 911.0 })
            {
                view.ApplyResponsiveLayout(width);
                view.Measure(new Size(width, 900));
                view.Arrange(new Rect(0, 0, width, view.DesiredSize.Height));
                if (width < 620)
                {
                    Assert.Equal(1, profileGrid.Columns);
                    Assert.Equal(0, Assert.IsType<RadioButton>(view.FindName("ProfileManualCardBtn")).Margin.Left);
                    Assert.Equal(0, Assert.IsType<RadioButton>(view.FindName("ProfileAssistedCardBtn")).Margin.Left);
                    Assert.Equal(0, Assert.IsType<RadioButton>(view.FindName("ProfileAutoCardBtn")).Margin.Left);
                }
                else Assert.Equal(3, profileGrid.Columns);
                if (width < 480) Assert.Equal(1, maint1.Columns);
                else if (width < 720) Assert.Equal(2, maint1.Columns);
                else Assert.Equal(4, maint1.Columns);
            }
        });
    }
}
