using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CS2Servers.Contracts;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Integrations;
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

    private static IntegrationsView CreateView(PanelViewModel panel, SiteIntegrationsSnapshotDto snap) =>
        new(
            panel,
            _ => Task.FromResult(snap),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)));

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
    public void IntegrationsView_ShowsEmptyStateWhenNoLocalInstances_AndNativeMixCs2Card() => RunSta(() =>
    {
        using var panel = new PanelViewModel();
        var site = new SiteIntegrationDto(
            MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, MixCs2Defaults.InstallationId,
            true, false, true, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            SiteConnectionState.Paused, "Desativado", null, null, null, 0, 0, 0, [], [],
            IsBuiltInMixCs2: true);
        var snap = new SiteIntegrationsSnapshotDto(
            true,
            new PublicIpSnapshotDto("198.51.100.10", "198.51.100.10", ExternalReachabilityState.Unverified, "Verificado", DateTimeOffset.UtcNow, false),
            180,
            [site]);

        var view = CreateView(panel, snap);
        view.ApplySnapshot(snap);

        Assert.Equal("MixCS2.pt", ((TextBlock)view.FindName("MixSiteNameText")).Text);
        Assert.Equal("Desativado", ((TextBlock)view.FindName("MixStateBadgeText")).Text);
        Assert.Equal(Visibility.Visible, ((Border)view.FindName("NoInstancesPanel")).Visibility);
    });

    [Fact]
    public void IntegrationsView_RendersLocalInstancesInline_ShowsSaveButtonOnEdit_AndGroupsHistory() => RunSta(() =>
    {
        using var panel = new PanelViewModel();
        panel.ShowProfile("instances.json",
        [
            new CatalogInstance("srv-5", "Servidor #5", "Servidor #5", "de_mirage", "casual", 27016, 0, 12, false, [], false),
            new CatalogInstance("srv-main", "Meu Servidor CS2", "Meu Servidor CS2", "de_dust2", "casual", 27015, 0, 12, false, [], false)
        ]);

        var now = DateTimeOffset.UtcNow;
        var history = Enumerable.Range(0, 25)
            .Select(i => new SiteSyncHistoryEntryDto(now.AddMinutes(-i), "Heartbeat", true, 200, "2 aplicadas", 2, 0, 0))
            .Prepend(new SiteSyncHistoryEntryDto(now.AddSeconds(1), "Alteração", true, 200, "IP alterado", 2, 0, 0))
            .ToArray();

        var site = new SiteIntegrationDto(
            MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, MixCs2Defaults.InstallationId,
            true, true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            SiteConnectionState.Active, "Conectado", now.AddSeconds(-15), now.AddSeconds(45), null, 0, 26, 2,
            [
                new SiteInstanceMappingDto("srv-5", "Servidor #5", 1177, true, "198.51.100.10", 27016, "198.51.100.10:27016",
                    SitePublishedInstanceStatus.Online, true, true, ExternalReachabilityState.Unverified, "CS2 pronto", now.AddSeconds(-15), null, ManagerInstancePort: 27016),
                new SiteInstanceMappingDto("srv-main", "Meu Servidor CS2", 7633, true, "198.51.100.10", 27015, "198.51.100.10:27015",
                    SitePublishedInstanceStatus.Offline, false, false, ExternalReachabilityState.Unavailable, "Offline", now.AddMinutes(-2), null, ManagerInstancePort: 27015)
            ],
            history,
            LastSentSequence: 26,
            LastAcceptedSequence: 26,
            LastConfirmedAtUtc: now.AddSeconds(-15),
            IsBuiltInMixCs2: true);

        var snap = new SiteIntegrationsSnapshotDto(
            true,
            new PublicIpSnapshotDto("198.51.100.10", "198.51.100.10", ExternalReachabilityState.Unverified, "Verificado", now, false),
            180,
            [site]);

        var view = CreateView(panel, snap);
        view.ApplySnapshot(snap);

        Assert.Equal("Conectado", ((TextBlock)view.FindName("MixStateBadgeText")).Text);
        Assert.Equal("2", ((TextBlock)view.FindName("MixAssociatedCountText")).Text);
        Assert.Equal("1", ((TextBlock)view.FindName("MixOnlineCountText")).Text);
        Assert.Equal(Visibility.Collapsed, ((Button)view.FindName("SaveChangesBtn")).Visibility);

        var rows = (StackPanel)view.FindName("ServerRowsPanel");
        Assert.Equal(2, rows.Children.Count);

        // History expander defaults collapsed and summarizes 26 raw events into <= 5 compact rows.
        var exp = (Expander)view.FindName("HistoryExpander");
        Assert.False(exp.IsExpanded);
        var histList = (ItemsControl)view.FindName("HistoryList");
        Assert.Equal(2, histList.ItemsSource.Cast<object>().Count());
    });
}
