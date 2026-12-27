using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CS2Servers.Contracts;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class IntegrationsViewUiTests
{
    private static void RunSta(Action body)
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

                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                body();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            throw new Xunit.Sdk.XunitException($"STA IntegrationsViewUiTests failed: {failure}");
    }

    [Fact]
    public void PanelViewModel_NavSectionIntegrations_HidesRightPanelAndSetsMetadata()
    {
        using var panel = new PanelViewModel();
        panel.ActiveSection = NavSection.Integrations;

        Assert.True(panel.IsIntegrationsActive);
        Assert.True(panel.HideGlobalRightPanel);
        Assert.False(panel.IsGlobalRightPanelActive);
        Assert.Equal("Active", panel.IntegrationsNavTag);
        Assert.Equal("Integrações", panel.ActiveSectionTitle);
        Assert.Contains("Dotrak", panel.ActiveSectionSubtitle, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void IntegrationsView_RendersStarterDotrakCardAndPopulatedSiteDetails() => RunSta(() =>
    {
        using var panel = new PanelViewModel();
        var emptySnap = new SiteIntegrationsSnapshotDto(
            WorkerOnline: true,
            PublicIp: new PublicIpSnapshotDto(null, null, ExternalReachabilityState.Unavailable, "Ainda não verificado.", null, false),
            DefaultHeartbeatTimeoutSeconds: 180,
            Sites: []);

        var view = new IntegrationsView(
            panel,
            _ => Task.FromResult(emptySnap),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, emptySnap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, emptySnap)),
            (_, _, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, emptySnap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, emptySnap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, emptySnap)));

        view.ApplySnapshot(emptySnap);
        var emptyCard = (Border)view.FindName("EmptyDotrakCard");
        var detailPanel = (FrameworkElement)view.FindName("SelectedSiteDetailPanel");
        Assert.Equal(Visibility.Visible, emptyCard.Visibility);
        Assert.Equal(Visibility.Collapsed, detailPanel.Visibility);

        var site = new SiteIntegrationDto(
            Id: "site-dotrak",
            Name: "Dotrak",
            ApiUrl: "https://api.mixcs2.pt/api/integrations/cs2-servers/sync",
            InstallationId: "node-1",
            HasCredential: true,
            Enabled: true,
            IsPaused: false,
            HealthRule: SitePublishHealthRule.RequireCs2ReadyAndPublicIp,
            HeartbeatIntervalSeconds: 60,
            ConnectionState: SiteConnectionState.Active,
            ConnectionStatusLabel: "Ativo",
            LastSyncAtUtc: DateTimeOffset.UtcNow,
            NextSyncAtUtc: DateTimeOffset.UtcNow.AddSeconds(60),
            LastError: null,
            ConsecutiveFailures: 0,
            LastSequence: 4,
            PublishedInstancesCount: 1,
            Mappings:
            [
                new SiteInstanceMappingDto(
                    "lab-01", "Lab 01", 4976, true, "198.51.100.10", 27115, "198.51.100.10:27115",
                    SitePublishedInstanceStatus.Online, true, true, ExternalReachabilityState.Unverified,
                    "CS2 pronto", DateTimeOffset.UtcNow, null, ManagerInstancePort: 27115, RequiresIdMigration: false)
            ],
            History:
            [
                new SiteSyncHistoryEntryDto(DateTimeOffset.UtcNow, "Heartbeat", true, 200, "1 aplicada(s)", 1, 0, 0)
            ]);

        var populatedSnap = emptySnap with
        {
            PublicIp = new PublicIpSnapshotDto("198.51.100.10", "198.51.100.10", ExternalReachabilityState.Unverified, "IP público detetado", DateTimeOffset.UtcNow, false),
            Sites = [site]
        };

        view.ApplySnapshot(populatedSnap);
        Assert.Equal(Visibility.Collapsed, emptyCard.Visibility);
        Assert.Equal(Visibility.Visible, detailPanel.Visibility);
        Assert.Equal("198.51.100.10", ((TextBlock)view.FindName("PublicIpText")).Text);
        Assert.Single(((ItemsControl)view.FindName("MappingsList")).ItemsSource.Cast<object>());
        var firstMapping = ((ItemsControl)view.FindName("MappingsList")).ItemsSource.Cast<SiteMappingRowViewModel>().Single();
        Assert.Equal("ID Dotrak: 4976", firstMapping.DotrakIdLabel);
        Assert.Contains("lab-01", firstMapping.MappingSubtitle, StringComparison.Ordinal);
        Assert.Contains("27115", firstMapping.MappingSubtitle, StringComparison.Ordinal);
        Assert.Equal(Visibility.Collapsed, ((Border)view.FindName("LegacyMigrationWarningBanner")).Visibility);
        Assert.Single(((ItemsControl)view.FindName("SyncHistoryList")).ItemsSource.Cast<object>());
        view.Dispose();
    });

    [Fact]
    public void IntegrationsView_ShowsLegacyMigrationWarningBannerForLegacyMappings() => RunSta(() =>
    {
        using var panel = new PanelViewModel();
        var site = new SiteIntegrationDto(
            Id: "site-dotrak",
            Name: "Dotrak",
            ApiUrl: "https://api.mixcs2.pt/api/integrations/cs2-servers/sync",
            InstallationId: "node-1",
            HasCredential: true,
            Enabled: true,
            IsPaused: false,
            HealthRule: SitePublishHealthRule.RequireCs2ReadyAndPublicIp,
            HeartbeatIntervalSeconds: 60,
            ConnectionState: SiteConnectionState.Degraded,
            ConnectionStatusLabel: "Requer migração de ID",
            LastSyncAtUtc: null,
            NextSyncAtUtc: null,
            LastError: "Associações legadas (#1/#2) bloqueadas.",
            ConsecutiveFailures: 0,
            LastSequence: 0,
            PublishedInstancesCount: 0,
            Mappings:
            [
                new SiteInstanceMappingDto(
                    "server-2b67eb61538f", "Meu Servidor CS2", 1, true, null, 0, "—",
                    SitePublishedInstanceStatus.Offline, false, false, ExternalReachabilityState.Unavailable,
                    null, null, null, ManagerInstancePort: 27019, RequiresIdMigration: true)
            ],
            History: []);

        var snap = new SiteIntegrationsSnapshotDto(
            true,
            new PublicIpSnapshotDto(null, null, ExternalReachabilityState.Unavailable, "—", null, false),
            180,
            [site]);

        var view = new IntegrationsView(
            panel,
            _ => Task.FromResult(snap),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)));

        view.ApplySnapshot(snap);
        Assert.Equal(Visibility.Visible, ((Border)view.FindName("LegacyMigrationWarningBanner")).Visibility);
        var row = ((ItemsControl)view.FindName("MappingsList")).ItemsSource.Cast<SiteMappingRowViewModel>().Single();
        Assert.Contains("legado #1", row.DotrakIdLabel, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("server-2b67eb61538f", row.MappingSubtitle, StringComparison.Ordinal);
        Assert.Contains("27019", row.MappingSubtitle, StringComparison.Ordinal);
        view.Dispose();
    });

    [Fact]
    public void SiteIntegrationDialog_ShowsInlineErrorsForLegacyInvalidAndDuplicateDotrakIds() => RunSta(() =>
    {
        var dlg = new SiteIntegrationDialog(
            owner: null,
            availableInstances:
            [
                new IntegrationInstanceOption("server-2b67eb61538f", "Meu Servidor CS2", 27019),
                new IntegrationInstanceOption("server-71070503d9d8", "Meu Servidor CS2", 27015)
            ],
            existing: null);

        var cb1 = FindDescendants<CheckBox>(dlg).Single(c => System.Windows.Automation.AutomationProperties.GetAutomationId(c) == "SiteDlgEnable_server-2b67eb61538f");
        var cb2 = FindDescendants<CheckBox>(dlg).Single(c => System.Windows.Automation.AutomationProperties.GetAutomationId(c) == "SiteDlgEnable_server-71070503d9d8");
        var box1 = FindDescendants<TextBox>(dlg).Single(t => System.Windows.Automation.AutomationProperties.GetAutomationId(t) == "SiteDlgMap_server-2b67eb61538f");
        var box2 = FindDescendants<TextBox>(dlg).Single(t => System.Windows.Automation.AutomationProperties.GetAutomationId(t) == "SiteDlgMap_server-71070503d9d8");
        var err1 = FindDescendants<TextBlock>(dlg).Single(t => System.Windows.Automation.AutomationProperties.GetAutomationId(t) == "SiteDlgMapError_server-2b67eb61538f");
        var err2 = FindDescendants<TextBlock>(dlg).Single(t => System.Windows.Automation.AutomationProperties.GetAutomationId(t) == "SiteDlgMapError_server-71070503d9d8");

        // Starts blank (no legacy 1/2 suggestion)
        Assert.Equal(string.Empty, box1.Text);
        Assert.Equal(string.Empty, box2.Text);

        // Legacy ID #1 flagged inline
        cb1.IsChecked = true;
        box1.Text = "1";
        Assert.Equal(Visibility.Visible, err1.Visibility);
        Assert.Contains("legado", err1.Text, StringComparison.OrdinalIgnoreCase);

        // Duplicate 4-digit ID flagged on both rows
        cb2.IsChecked = true;
        box1.Text = "7633";
        box2.Text = "7633";
        Assert.Equal(Visibility.Visible, err1.Visibility);
        Assert.Equal(Visibility.Visible, err2.Visibility);
        Assert.Contains("duplicado", err1.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("duplicado", err2.Text, StringComparison.OrdinalIgnoreCase);

        // Distinct valid 4-digit IDs clear inline errors
        box2.Text = "4976";
        Assert.Equal(Visibility.Collapsed, err1.Visibility);
        Assert.Equal(Visibility.Collapsed, err2.Visibility);
        Assert.Empty(dlg.ValidateMappingsInline());
        dlg.Close();
    });

    [Fact]
    public void SiteIntegrationDialog_NeverRepopulatesExistingCredentialPasswordBox() => RunSta(() =>
    {
        var existing = new SiteIntegrationDto(
            Id: "site-dotrak",
            Name: "Dotrak",
            ApiUrl: "https://api.mixcs2.pt/api/integrations/cs2-servers/sync",
            InstallationId: "node-1",
            HasCredential: true,
            Enabled: true,
            IsPaused: false,
            HealthRule: SitePublishHealthRule.RequireCs2ReadyAndPublicIp,
            HeartbeatIntervalSeconds: 60,
            ConnectionState: SiteConnectionState.Active,
            ConnectionStatusLabel: "Ativo",
            LastSyncAtUtc: DateTimeOffset.UtcNow,
            NextSyncAtUtc: DateTimeOffset.UtcNow.AddSeconds(60),
            LastError: null,
            ConsecutiveFailures: 0,
            LastSequence: 1,
            PublishedInstancesCount: 1,
            Mappings: [],
            History: []);

        var dlg = new SiteIntegrationDialog(
            owner: null,
            availableInstances: [new IntegrationInstanceOption("lab-01", "Lab 01", 27115)],
            existing: existing);

        var pwBoxes = FindDescendants<PasswordBox>(dlg).ToArray();
        Assert.Single(pwBoxes);
        Assert.Equal(string.Empty, pwBoxes[0].Password);
        dlg.Close();
    });

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match)
            yield return match;

        if (root is ContentControl cc && cc.Content is DependencyObject contentObj)
        {
            foreach (var found in FindDescendants<T>(contentObj))
                yield return found;
        }
        else if (root is Panel panel)
        {
            foreach (UIElement child in panel.Children)
            {
                foreach (var found in FindDescendants<T>(child))
                    yield return found;
            }
        }
        else if (root is Border border && border.Child is DependencyObject borderChild)
        {
            foreach (var found in FindDescendants<T>(borderChild))
                yield return found;
        }
        else if (root is ScrollViewer sv && sv.Content is DependencyObject svChild)
        {
            foreach (var found in FindDescendants<T>(svChild))
                yield return found;
        }
        else if (root is TabControl tc)
        {
            foreach (object item in tc.Items)
            {
                if (item is TabItem ti && ti.Content is DependencyObject tabContent)
                {
                    foreach (var found in FindDescendants<T>(tabContent))
                        yield return found;
                }
            }
        }
    }
}
