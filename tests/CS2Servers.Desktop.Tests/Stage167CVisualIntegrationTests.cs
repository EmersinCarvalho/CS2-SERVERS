using System.Windows;
using System.Windows.Controls;
using CS2Servers.Contracts;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.SelfUpdate;
using CS2Servers.Core.Updates;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.ViewModels;
using CS2Servers.Desktop.Views;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage167CVisualIntegrationTests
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
    public void PanelViewModel_SystemHealthStates_Notifications_And_HistoryNav_UpdateProperly()
    {
        using var panel = new PanelViewModel();

        foreach (SystemHealthState st in Enum.GetValues<SystemHealthState>())
        {
            var dto = new SystemHealthSummaryDto(
                st,
                $"Estado {st}",
                $"Motivo {st}",
                ActiveCriticalCount: st == SystemHealthState.CriticalFailure ? 1 : 0,
                ActiveErrorCount: 0,
                ActiveWarningCount: st == SystemHealthState.OperationalWithWarnings ? 2 : 0,
                UnreadNotificationsCount: 3,
                RecommendedTarget: "Automations",
                DataCapturedAtUtc: DateTimeOffset.UtcNow);

            panel.ApplySystemHealth(dto, isDataFresh: st != SystemHealthState.Unknown);
            Assert.Equal(st, panel.SystemHealthState);
            Assert.Equal($"Estado {st}", panel.SystemHealthTitle);
            Assert.Equal(3, panel.UnreadNotificationsCount);
            Assert.True(panel.HasUnreadNotifications);
        }

        panel.ApplyNotificationSummary(new NotificationQueryResponse([], 0, 0, 0, 0, 0, 1, 50, 1));
        Assert.Equal(0, panel.UnreadNotificationsCount);
        Assert.False(panel.HasUnreadNotifications);

        panel.ActiveSection = NavSection.History;
        Assert.True(panel.IsHistoryActive);
        Assert.Equal("Active", panel.HistoryNavTag);
        Assert.Equal("Histórico Unificado", panel.ActiveSectionTitle);

        panel.ApplyWorkerDisconnected("Worker parado para teste");
        Assert.Equal(SystemHealthState.Unknown, panel.SystemHealthState);
        Assert.Equal("Worker parado para teste", panel.DashboardWorkerSubtitle);
        Assert.Equal("Worker desligado", panel.DashboardUpdatesSubtitle);
    }

    [Fact]
    public void NotificationCenterView_RendersBadges_And_WiresActions()
    {
        RunSta(() =>
        {
            var view = new NotificationCenterView();
            NotificationQueryRequest? queried = null;
            string? readId = null;
            bool markAllCalled = false;
            string? openedModule = null;

            view.QueryRequested += q => { queried = q; return Task.CompletedTask; };
            view.MarkReadRequested += id => { readId = id; return Task.CompletedTask; };
            view.MarkAllReadRequested += () => { markAllCalled = true; return Task.CompletedTask; };
            view.OpenModuleRequested += m => openedModule = m;

            var item = new NotificationItemDto(
                Id: "n-1",
                Title: "Crash CS2 lab-01",
                Description: "Saída inesperada com código -1",
                Source: NotificationSource.AutoRecovery,
                Category: NotificationCategory.Critical,
                DeduplicationKey: "crash-lab01",
                FirstOccurrenceUtc: DateTimeOffset.UtcNow.AddMinutes(-5),
                LastOccurrenceUtc: DateTimeOffset.UtcNow,
                OccurrenceCount: 2,
                InstanceOrComponentId: "lab-01",
                CorrelationId: "corr-99",
                IsRead: false,
                IsArchived: false,
                ResolutionState: AlertResolutionState.Active,
                ResolvedAtUtc: null,
                TargetModule: "Automations");

            view.ApplyResponse(new NotificationQueryResponse([item], 1, 1, 1, 0, 0, 1, 80, 1, ActiveProblemsCount: 1));
            var badge = Assert.IsType<TextBlock>(view.FindName("UnreadBadgeText"));
            Assert.Contains("1 não lida", badge.Text);
            var activeBadge = Assert.IsType<TextBlock>(view.FindName("ActiveProblemsText"));
            Assert.Contains("1 problema ativo", activeBadge.Text);

            var list = Assert.IsType<ListBox>(view.FindName("NotificationsList"));
            Assert.Single(list.Items);
            var vm = Assert.IsType<NotificationListItemView>(list.Items[0]!);
            Assert.Equal("× 2", vm.OccurrenceBadge);
            Assert.Equal(Visibility.Visible, vm.MarkReadVisibility);
            Assert.Equal("Automations", vm.TargetModule);

            var markAllBtn = Assert.IsType<Button>(view.FindName("MarkAllReadBtn"));
            markAllBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(markAllCalled);
            Assert.Null(queried);
            Assert.Null(readId);
            Assert.Null(openedModule);
        });
    }

    [Fact]
    public void HistoryView_ParsesFilters_And_AppliesPagination()
    {
        RunSta(() =>
        {
            var view = new HistoryView(
                _ => Task.FromResult(new UnifiedHistoryQueryResponse([], 0, 1, 25, 1)),
                _ => Task.FromResult(new HistoryExportResponse("csv", 0, "empty.csv", "")),
                _ => { });

            var fromBox = Assert.IsType<TextBox>(view.FindName("FromDateBox"));
            var instanceBox = Assert.IsType<TextBox>(view.FindName("InstanceBox"));
            var searchBox = Assert.IsType<TextBox>(view.FindName("SearchBox"));
            fromBox.Text = "2026-01-15";
            instanceBox.Text = "lab-01";
            searchBox.Text = "backup";

            var q = view.BuildCurrentFilter(page: 2);
            Assert.NotNull(q.FromUtc);
            Assert.Equal("lab-01", q.InstanceId);
            Assert.Equal("backup", q.SearchText);
            Assert.Equal(2, q.Page);
            Assert.Equal(25, q.PageSize);

            view.ApplyResponse(new UnifiedHistoryQueryResponse(
                [new UnifiedHistoryItemDto("h1", DateTimeOffset.UtcNow, "Backup", "Manual", "Backups", null, null, null, 2.5, "Succeeded", null, "c1", "BackupMetadata", "Backup OK")],
                TotalCount: 30,
                Page: 2,
                PageSize: 25,
                TotalPages: 2));

            var pageInfo = Assert.IsType<TextBlock>(view.FindName("PageStatusText"));
            Assert.Contains("Página 2 de 2", pageInfo.Text);
            var list = Assert.IsType<ListBox>(view.FindName("HistoryList"));
            Assert.Single(list.Items);
        });
    }

    [Fact]
    public void SettingsGovernanceView_RoundTripsSettings_And_Renders8ComponentMatrix()
    {
        RunSta(() =>
        {
            var view = new SettingsGovernanceView();
            var settings = new GovernanceSettingsDto(
                AutonomousOperationProfile.Assisted,
                new MaintenancePolicyConfigDto(
                    true, true, true,
                    [DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday],
                    "02:30", "05:30", TimeZoneInfo.Utc.Id, 90,
                    ConnectedPlayersMaintenancePolicy.WarnAndProceedWhenUrgent,
                    true, 4, 15, 120, [300, 60], "Manutencao em {time}"),
                new NotificationRetentionSettingsDto(250, 14, true),
                new ExternalAlertSettingsDto(true, "DiscordWebhook", null, "https://discord.com/api/webhooks/1234/****", true, true, false, true, true, true, 45),
                "Retenção 14 dias");

            view.ApplySettings(settings);
            var roundTripped = view.BuildEditedSettings();
            Assert.Equal(AutonomousOperationProfile.Assisted, roundTripped.SelectedProfile);
            Assert.Equal("02:30", roundTripped.MaintenancePolicy.WindowStartLocal);
            Assert.Equal(ConnectedPlayersMaintenancePolicy.WarnAndProceedWhenUrgent, roundTripped.MaintenancePolicy.ConnectedPlayersPolicy);
            Assert.Equal(250, roundTripped.NotificationRetention.MaxRetainedNotifications);
            Assert.Equal(45, roundTripped.ExternalAlerts.MinIntervalSeconds);

            var doc = new ComponentUpdateStoreDocument(
                1,
                new Dictionary<string, BaseUpdateSettings>(),
                Enum.GetValues<ManagedComponentKind>()
                    .Select(k => ComponentUpdateRecord.CreateInitial(k, "base-1", @"C:\Lab\cs2"))
                    .ToArray(),
                []);
            view.ApplyComponentMatrix(doc, null);
            var matrix = Assert.IsType<ItemsControl>(view.FindName("ComponentMatrixList"));
            Assert.Equal(8, matrix.Items.Count); // 7 Core components + Próprio gestor (V2)

            view.SetVisibleSection(5);
            Assert.Equal(Visibility.Visible, Assert.IsType<Border>(view.FindName("SectionMaintenanceCard")).Visibility);
            Assert.Equal(Visibility.Collapsed, Assert.IsType<Border>(view.FindName("SectionNotificationsCard")).Visibility);

            view.ShowProfilePreview(new AutonomousProfilePreviewDto(
                AutonomousOperationProfile.ConservativeAutonomous,
                "Resumo teste",
                true,
                [new AutonomousProfileDiffEntryDto("Updater", "Próprio gestor", "Manual", "Manual", "Bloqueado sem canal autenticado")]));
            Assert.Equal(Visibility.Visible, Assert.IsType<Border>(view.FindName("GovProfilePreviewBox")).Visibility);
        });
    }

    [Theory]
    [InlineData(800, 600)]
    [InlineData(1366, 768)]
    public void UiPreferences_SupportsMinimumAndLaptopResolutions_WithHistorySection(double width, double height)
    {
        var prefs = new UiPreferences(width, height, false, false, true, NavSection.History);
        var clamped = UiPreferences.ClampToBounds(prefs, new Rect(0, 0, 1920, 1080));
        Assert.Equal(width, clamped.Width);
        Assert.Equal(height, clamped.Height);
        Assert.Equal(NavSection.History, clamped.ActiveSection);
    }

    [Fact]
    public void DiagnosticsView_AppliesSanitizedReport_And_OfflineFallback()
    {
        RunSta(() =>
        {
            var view = new DiagnosticsView();
            view.ApplyReport(null, "Worker offline");
            var txt = Assert.IsType<TextBox>(view.FindName("DiagReportTextBox"));
            Assert.Contains("Worker offline", txt.Text);

            var report = new CentralDiagnosticsReportDto(
                DateTimeOffset.UtcNow,
                "2.1.0",
                "2.1.0",
                "2.1.0",
                1,
                true,
                "Ativo",
                "HKCU Run",
                @"C:\Data",
                [@"C:\Lab\cs2 · Verificada"],
                "C:\\ 120.0 GiB livres",
                "Metamod 2.0",
                "Manutenção: 0",
                "Canal oficial não autenticado",
                [],
                [],
                "Relatório central sanitizado OK");

            view.ApplyReport(report);
            Assert.Equal("Relatório central sanitizado OK", txt.Text);
            Assert.Contains("Desktop v2.1.0", Assert.IsType<TextBlock>(view.FindName("DiagVersionsText")).Text);
        });
    }

    [Fact]
    public void DesignSystem_ContainsAllKeysReferencedByNewViews()
    {
        RunSta(() =>
        {
            var dict = Application.Current!.Resources;
            string[] requiredKeys =
            [
                "AccentPrimary", "AccentPrimarySubtle",
                "BgCard", "BgInput", "BgSidebar",
                "BorderDefault", "BorderSubtle",
                "CaptionText", "CardBorder", "FieldLabel",
                "Icon", "PrimaryButton", "SectionHeadingText",
                "StatusSuccess", "StatusError", "StatusWarning",
                "TextPrimary", "TextSecondary", "TextTertiary"
            ];
            foreach (string key in requiredKeys)
                Assert.NotNull(dict[key]);
        });
    }

    [Fact]
    public void PanelViewModel_ApplyWorkerOperationalSnapshot_ParsesTopLevelBackupArray()
    {
        using var panel = new PanelViewModel();
        var worker = new WorkerStatusDto(
            true, "2.1.0", 1, 1001, 1, "r1", "Tester", "S-1", @"C:\Data", "", null,
            DateTimeOffset.UtcNow, 10, 0.5, 25, 40, 0, 0, false, null, null, false, "HKCU", []);
        string backupJson = """[{"Id":"b1","Name":"lab-cfg","CreatedAtUtc":"2026-06-01T10:30:00Z"}]""";
        var snap = new OperationalSnapshotDto(
            worker,
            CS2Servers.Core.Autonomous.AutonomousSettingsStore.CreateDefaults(),
            [], [], null, null, null, null, null,
            BackupCatalogJson: backupJson,
            RecentActivities: [],
            CapturedAtUtc: DateTimeOffset.UtcNow);

        panel.ApplyWorkerOperationalSnapshot(snap, 2.5);
        Assert.Equal("lab-cfg", panel.DashboardLastBackupSubtitle);
        Assert.NotEqual("Desconhecido", panel.DashboardLastBackupSummaryText);
    }
}
