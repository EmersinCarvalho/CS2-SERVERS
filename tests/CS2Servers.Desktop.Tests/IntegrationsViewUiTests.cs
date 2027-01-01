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

    [Fact]
    public void IntegrationsView_CompactsHistory_AvoidsRedundantRebind_AndScalesAt800x600And1366x768() => RunSta(() =>
    {
        using var panel = new PanelViewModel();
        var baseTime = new DateTimeOffset(2026, 12, 27, 19, 24, 0, TimeSpan.Zero);
        SiteIntegrationsSnapshotDto MakeSnap(IReadOnlyList<SiteSyncHistoryEntryDto> history) => new(
            WorkerOnline: true,
            PublicIp: new PublicIpSnapshotDto("198.51.100.10", "198.51.100.10", ExternalReachabilityState.Unverified, "IP público válido", baseTime, false),
            DefaultHeartbeatTimeoutSeconds: 180,
            Sites:
            [
                new SiteIntegrationDto(
                    Id: "site-dotrak",
                    Name: "Dotrak",
                    ApiUrl: "https://api.mixcs2.pt/api/integrations/cs2-servers/sync",
                    InstallationId: "instalacao-principal",
                    HasCredential: true,
                    Enabled: true,
                    IsPaused: false,
                    HealthRule: SitePublishHealthRule.RequireCs2ReadyAndPublicIp,
                    HeartbeatIntervalSeconds: 60,
                    ConnectionState: SiteConnectionState.Active,
                    ConnectionStatusLabel: "Ligado",
                    LastSyncAtUtc: baseTime,
                    NextSyncAtUtc: baseTime.AddSeconds(60),
                    LastError: null,
                    ConsecutiveFailures: 0,
                    LastSequence: 100,
                    PublishedInstancesCount: 2,
                    Mappings:
                    [
                        new SiteInstanceMappingDto("server-a", "Servidor A", 4976, true, "198.51.100.10", 27019, "198.51.100.10:27019",
                            SitePublishedInstanceStatus.Online, true, true, ExternalReachabilityState.Unverified, "OK", baseTime, null, 27019, false),
                        new SiteInstanceMappingDto("server-b", "Servidor B", 7633, true, "198.51.100.10", 27015, "198.51.100.10:27015",
                            SitePublishedInstanceStatus.Offline, false, false, ExternalReachabilityState.Unavailable, "Parado", baseTime, null, 27015, false)
                    ],
                    History: history)
            ]);

        var view = new IntegrationsView(
            panel,
            _ => Task.FromResult(MakeSnap([])),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, null)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, null)),
            (_, _, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, null)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, null)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, null)));

        var historyList = (ItemsControl)view.FindName("SyncHistoryList");
        var fullBtn = (Button)view.FindName("OpenFullHistoryBtn");
        var historyCard = (Border)view.FindName("HistorySummaryCard");
        var sitesList = (ItemsControl)view.FindName("SitesCardsList");
        var mappingsList = (ItemsControl)view.FindName("MappingsList");

        // 0 events
        view.ApplySnapshot(MakeSnap([]));
        Assert.Empty(historyList.ItemsSource.Cast<object>());
        Assert.False(fullBtn.IsEnabled);

        // 5 events
        var five = Enumerable.Range(0, 5)
            .Select(i => new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-i), i == 2 ? "Pausa" : "Heartbeat", true, i == 2 ? null : 200, i == 2 ? "Pausado" : "2 aplicada(s)", 2, 0, 0))
            .ToArray();
        view.ApplySnapshot(MakeSnap(five));
        Assert.True(historyList.ItemsSource.Cast<object>().Count() <= 5);
        Assert.True(fullBtn.IsEnabled);

        // 50 events (24 consecutive heartbeats + failure + rest)
        var fifty = new List<SiteSyncHistoryEntryDto>();
        for (int i = 0; i < 24; i++)
            fifty.Add(new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-i), "Heartbeat", true, 200, "2 aplicada(s)", 2, 0, 0));
        fifty.Add(new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-24), "Heartbeat", false, 503, "Falha HTTP 503", 0, 0, 2));
        for (int i = 0; i < 25; i++)
            fifty.Add(new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-25 - i), "Heartbeat", true, 200, "2 aplicada(s)", 2, 0, 0));
        var snap50 = MakeSnap(fifty);
        view.ApplySnapshot(snap50);
        var rendered50 = historyList.ItemsSource.Cast<SiteHistoryRowViewModel>().ToArray();
        Assert.Equal(3, rendered50.Length);
        Assert.Contains("24 envios bem-sucedidos", rendered50[0].Summary, StringComparison.Ordinal);
        Assert.Contains("503", rendered50[1].Summary, StringComparison.Ordinal);

        // Re-applying identical snapshot must NOT rebind ItemsSource (avoids redundant rendering)
        var refBefore = historyList.ItemsSource;
        view.ApplySnapshot(snap50);
        Assert.Same(refBefore, historyList.ItemsSource);

        // 250 events: still compact (<= 5 rows) and small height at 800x600 & 1366x768
        var many = Enumerable.Range(0, 250)
            .Select(i => new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-i), "Heartbeat", true, 200, "2 aplicada(s)", 2, 0, 0))
            .ToArray();
        view.ApplySnapshot(MakeSnap(many));
        Assert.Single(historyList.ItemsSource.Cast<object>());

        foreach (var (w, h) in new[] { (800.0, 600.0), (1366.0, 768.0) })
        {
            double centralW = w >= 1100 ? w - 228 : w - 64;
            view.ApplyResponsiveLayout(centralW, h - 60);
            view.Measure(new Size(centralW, h - 60));
            view.Arrange(new Rect(0, 0, centralW, h - 60));
            view.UpdateLayout();

            Assert.True(sitesList.ActualHeight > 0, $"Sites card missing height at {w}x{h}");
            Assert.True(mappingsList.ActualHeight > 0, $"Mappings list missing height at {w}x{h}");
            Assert.True(historyCard.ActualHeight > 0 && historyCard.ActualHeight < 260, $"Compact history height {historyCard.ActualHeight} unexpected at {w}x{h}");
            Assert.True(view.DesiredSize.Width <= centralW + 2, $"Horizontal overflow {view.DesiredSize.Width} > {centralW} at {w}x{h}");
        }

        // Verify SiteSyncHistoryDialog grouped vs raw & filters
        var dlg = new SiteSyncHistoryDialog(owner: null, "Dotrak", fifty);
        var dlgList = FindDescendants<ListBox>(dlg).Single();
        var groupCheck = FindDescendants<CheckBox>(dlg).Single();
        var filterCombo = FindDescendants<ComboBox>(dlg).Single();
        var searchBox = FindDescendants<TextBox>(dlg).Single();

        Assert.Equal(3, dlgList.ItemsSource.Cast<object>().Count());
        groupCheck.IsChecked = false;
        Assert.Equal(50, dlgList.ItemsSource.Cast<object>().Count());
        filterCombo.SelectedIndex = 2; // Apenas falhas
        Assert.Single(dlgList.ItemsSource.Cast<object>());
        searchBox.Text = "503";
        Assert.Single(dlgList.ItemsSource.Cast<object>());
        searchBox.Text = "inexistente";
        Assert.Empty(dlgList.ItemsSource.Cast<object>());
        dlg.Close();

        view.Dispose();
    });

    [Fact]
    public void IntegrationsView_DisplaysSequenceDiagnosticsAndRecoverButton() => RunSta(() =>
    {
        using var panel = new PanelViewModel();
        var now = DateTimeOffset.UtcNow;
        var site = new SiteIntegrationDto(
            Id: "site-dotrak",
            Name: "Dotrak",
            ApiUrl: "https://api.mixcs2.pt/api/integrations/cs2-servers/sync",
            InstallationId: "instalacao-principal",
            HasCredential: true,
            Enabled: true,
            IsPaused: false,
            HealthRule: SitePublishHealthRule.RequireCs2ReadyAndPublicIp,
            HeartbeatIntervalSeconds: 60,
            ConnectionState: SiteConnectionState.Degraded,
            ConnectionStatusLabel: "Degradado",
            LastSyncAtUtc: now.AddMinutes(-2),
            NextSyncAtUtc: now.AddSeconds(30),
            LastError: "Enviado com avisos: 0 aplicada(s), 1 antiga(s)",
            ConsecutiveFailures: 0,
            LastSequence: 477,
            PublishedInstancesCount: 1,
            Mappings: [],
            History: [],
            LastSentSequence: 478,
            LastAcceptedSequence: 5539,
            LastConfirmedAtUtc: now.AddHours(-6),
            LastStaleReason: "sequence",
            LastFailureDetail: "Sequência antiga ignorada: recebida 478, última aceite 5539.");

        var snap = new SiteIntegrationsSnapshotDto(
            WorkerOnline: true,
            PublicIp: new PublicIpSnapshotDto("2.80.83.29", "2.80.83.29", ExternalReachabilityState.Unverified, "IP OK", now, false),
            DefaultHeartbeatTimeoutSeconds: 180,
            Sites: [site]);

        bool recoverCalled = false;
        var view = new IntegrationsView(
            panel,
            _ => Task.FromResult(snap),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", site, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", null, snap)),
            (_, _, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", site, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", site, snap)),
            (_, _) => Task.FromResult(new SiteSyncActionResultDto(true, "OK", site, snap)),
            (_, _) =>
            {
                recoverCalled = true;
                return Task.FromResult(new SiteSyncActionResultDto(true, "Recuperada", site, snap));
            });

        view.ApplySnapshot(snap);
        var list = (ItemsControl)view.FindName("SitesCardsList");
        var cards = list.ItemsSource!.Cast<SiteCardViewModel>().ToArray();
        Assert.Single(cards);
        Assert.Equal("#478", cards[0].LastSentSequenceText);
        Assert.Equal("#5539", cards[0].LastAcceptedSequenceText);
        Assert.Contains("5539", cards[0].ErrorText);

        var method = typeof(IntegrationsView).GetMethod("OnRecoverSiteSyncClick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(method);
        var btn = new Button { Tag = cards[0] };
        method!.Invoke(view, [btn, new RoutedEventArgs(Button.ClickEvent, btn)]);
        Assert.True(recoverCalled);

        view.Dispose();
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
