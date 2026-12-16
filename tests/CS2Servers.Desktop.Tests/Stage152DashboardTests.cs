using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Controls;
using CS2Servers.Desktop.Navigation;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage152DashboardTests
{
    private static CatalogInstance MakeInstance(string id, string name, string map, int port) =>
        new(id, name, id, map, "competitive", port, 12, 128, false, [], false);

    private static InstanceRuntimeSnapshot Snap(string id, InstanceLifecycleState state, string label) =>
        new(id, state, label, label, Guid.NewGuid(), 1, state == InstanceLifecycleState.Ready ? 1001 : null,
            DateTimeOffset.UtcNow, state == InstanceLifecycleState.Ready ? 27115 : null, 12,
            state == InstanceLifecycleState.Ready, false, null);

    private static InstanceObservationSnapshot Obs(string id, int? players, ObservationConfidence conf, string? map = null) =>
        new(id,
            TimeSpan.FromMinutes(4), ObservationConfidence.Confirmed,
            0.5, ObservationConfidence.Confirmed,
            1500, ObservationConfidence.Confirmed,
            new PlayerCountObservation(players, 12, conf, players.HasValue ? $"{players} / 12" : "Desconhecido"),
            WorkingSetMb: 1800,
            CurrentMap: map,
            CurrentMapConfidence: map is null ? ObservationConfidence.Unknown : ObservationConfidence.Confirmed,
            RconStatusText: conf == ObservationConfidence.Confirmed ? "Disponível" : "A aguardar");

    [Fact]
    public void Dashboard_SearchFiltersByNameIdMapConfirmedMapAndPort()
    {
        using var vm = new PanelViewModel();
        vm.ShowProfile("p.json",
        [
            MakeInstance("lab-01", "Arena Alpha", "de_mirage", 27115),
            MakeInstance("lab-02", "Arena Bravo", "de_dust2", 27125),
            MakeInstance("lab-03", "Retakes Charlie", "de_nuke", 27135)
        ]);

        vm.ApplyObservation(Obs("lab-02", 3, ObservationConfidence.Confirmed, "de_inferno"));

        vm.DashboardQuery = "27125";
        Assert.Equal(["lab-02"], vm.DashboardInstances.Select(x => x.Data.Id));

        vm.DashboardQuery = "de_inferno";
        Assert.Equal(["lab-02"], vm.DashboardInstances.Select(x => x.Data.Id));

        vm.DashboardQuery = "charlie";
        Assert.Equal(["lab-03"], vm.DashboardInstances.Select(x => x.Data.Id));

        vm.DashboardQuery = "inexistente";
        Assert.Empty(vm.DashboardInstances);
        Assert.True(vm.HasDashboardFilteredEmpty);
        Assert.Empty(vm.DashboardGridItems);

        vm.DashboardQuery = "";
        Assert.Equal(3, vm.DashboardInstances.Count);
        Assert.False(vm.HasDashboardFilteredEmpty);
        Assert.Equal(4, vm.DashboardGridItems.Count);
        Assert.IsType<AddServerCardTile>(vm.DashboardGridItems[^1]);
    }

    [Fact]
    public void Dashboard_FiltersByOperationalStatusAndSortsCorrectly()
    {
        using var vm = new PanelViewModel();
        vm.ShowProfile("p.json",
        [
            MakeInstance("s-c", "Charlie", "de_mirage", 27115),
            MakeInstance("s-a", "Alpha", "de_dust2", 27125),
            MakeInstance("s-b", "Bravo", "de_nuke", 27135),
            MakeInstance("s-d", "Delta", "de_anubis", 27145)
        ]);

        vm.ApplyLifecycleSnapshot(Snap("s-c", InstanceLifecycleState.Ready, "Servidor pronto"));
        vm.ApplyLifecycleSnapshot(Snap("s-a", InstanceLifecycleState.StartRequested, "Pedido aceite"));
        vm.ApplyLifecycleSnapshot(Snap("s-b", InstanceLifecycleState.Stopped, "Parado"));
        vm.ApplyLifecycleSnapshot(Snap("s-d", InstanceLifecycleState.Failed, "Falha"));

        vm.ApplyObservation(Obs("s-c", 6, ObservationConfidence.Confirmed));

        Assert.Equal(4, vm.TotalServersCount);
        Assert.Equal(1, vm.OnlineServersCount);
        Assert.Equal(1, vm.StartingServersCount);
        Assert.Equal(1, vm.AttentionServersCount);
        Assert.Equal(1, vm.OfflineServersCount);

        vm.DashboardStatusFilter = DashboardStatusFilter.Online;
        Assert.Equal(["s-c"], vm.DashboardInstances.Select(x => x.Data.Id));

        vm.DashboardStatusFilter = DashboardStatusFilter.Starting;
        Assert.Equal(["s-a"], vm.DashboardInstances.Select(x => x.Data.Id));

        vm.DashboardStatusFilter = DashboardStatusFilter.Attention;
        Assert.Equal(["s-d"], vm.DashboardInstances.Select(x => x.Data.Id));

        vm.DashboardStatusFilter = DashboardStatusFilter.Offline;
        Assert.Equal(["s-b"], vm.DashboardInstances.Select(x => x.Data.Id));

        vm.DashboardStatusFilter = DashboardStatusFilter.All;
        vm.DashboardSortMode = DashboardSortMode.Name;
        Assert.Equal(["Alpha", "Bravo", "Charlie", "Delta"], vm.DashboardInstances.Select(x => x.Data.Name));

        vm.DashboardSortMode = DashboardSortMode.Status;
        Assert.Equal(["s-c", "s-a", "s-d", "s-b"], vm.DashboardInstances.Select(x => x.Data.Id));

        vm.DashboardSortMode = DashboardSortMode.Players;
        Assert.Equal("s-c", vm.DashboardInstances[0].Data.Id);
    }

    [Fact]
    public void InstanceCard_NeverFakesOccupancyWhenPlayersAreUnknown()
    {
        var inst = new InstanceViewModel(MakeInstance("lab-01", "Lab 01", "de_mirage", 27115));
        inst.ApplyLifecycleSnapshot(Snap("lab-01", InstanceLifecycleState.Ready, "Servidor pronto"));

        Assert.Equal("Desconhecido / 12", inst.PlayersCompactText);
        Assert.False(inst.HasConfirmedOccupancy);
        Assert.Equal(0.0, inst.OccupancyRatio);
        Assert.False(inst.ShowStartAction);
        Assert.True(inst.ShowStopAction);
        Assert.True(inst.ShowRestartAction);

        inst.ApplyObservation(Obs("lab-01", 6, ObservationConfidence.Confirmed, "de_mirage"));
        Assert.Equal("6 / 12", inst.PlayersCompactText);
        Assert.True(inst.HasConfirmedOccupancy);
        Assert.Equal(0.5, inst.OccupancyRatio, 3);
    }

    [Fact]
    public void UiPreferencesStore_PersistsDashboardViewAndReadsLegacyStage151Json()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"cs2v2_uiprefs152_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "ui-preferences.json");
            File.WriteAllText(path, """
            {
              "Width": 1366,
              "Height": 768,
              "IsMaximized": false,
              "IsSidebarCollapsed": true,
              "IsRightPanelVisible": false,
              "ActiveSection": 0
            }
            """);

            var store = new UiPreferencesStore(path);
            var legacyLoaded = store.Load();
            Assert.Equal(DashboardViewMode.Grid, legacyLoaded.DashboardViewMode);
            Assert.Equal(DashboardStatusFilter.All, legacyLoaded.DashboardStatusFilter);
            Assert.Equal(DashboardSortMode.Name, legacyLoaded.DashboardSortMode);

            var updated = legacyLoaded with
            {
                DashboardViewMode = DashboardViewMode.List,
                DashboardStatusFilter = DashboardStatusFilter.Online,
                DashboardSortMode = DashboardSortMode.Players
            };
            store.Save(updated);

            var reloaded = store.Load();
            Assert.Equal(updated, reloaded);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task MapArtworkService_CachesBoundedVectorsAndHandlesCancelledDownload()
    {
        using var failingClient = new HttpClient(new FailingHttpHandler());
        using var service = new MapArtworkService(failingClient);

        Assert.Equal("de_mirage", MapArtworkService.ResolveMapKey("de_mirage", "de_dust2"));
        Assert.Equal("de_inferno", MapArtworkService.ResolveMapKey(null, "maps/de_inferno.vpk"));

        var mirageArt = service.GetVectorFallback("de_mirage");
        Assert.NotNull(mirageArt);
        Assert.True(mirageArt.IsFrozen);

        for (int i = 0; i < MapArtworkService.MaxCacheEntries + 15; i++)
            _ = service.GetVectorFallback($"custom_map_{i}");

        Assert.True(service.CachedCount <= MapArtworkService.MaxCacheEntries);

        var lib = new Dictionary<string, WorkshopItemMetadata>(StringComparer.Ordinal)
        {
            ["3070452391"] = new("3070452391", "Aim Botz", "uLLeticaL", "https://example.invalid/thumb.png", 100, null, false, [], 730)
        };

        var fallbackAfterFail = await service.GetArtworkAsync(null, "aim_botz", ["3070452391"], lib);
        Assert.NotNull(fallbackAfterFail);

        service.ClearCache();
        Assert.Equal(0, service.CachedCount);
    }

    [Fact]
    public void PanelViewModel_MergePersistedActivitiesOrdersAndCapsEntries()
    {
        using var vm = new PanelViewModel();
        var t0 = DateTimeOffset.UtcNow;
        var batch = Enumerable.Range(1, 16)
            .Select(i => new ActivityItem(t0.AddMinutes(i), i % 2 == 0 ? "Backup" : "Sistema", $"Msg {i}"))
            .ToArray();

        vm.MergePersistedActivities(batch);

        Assert.False(vm.HasNoRecentActivities);
        Assert.Equal(12, vm.ActivityFeed.Count);
        Assert.Equal("Msg 16", vm.ActivityFeed[0].Message);
        Assert.Equal("Msg 5", vm.ActivityFeed[^1].Message);
    }

    [Fact]
    public void DashboardControls_InstantiateAndBindCleanlyOnStaThread()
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

                var dict = new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/CS2Servers.Desktop;component/Themes/DesignSystem.xaml", UriKind.Absolute)
                };
                Application.Current!.Resources.MergedDictionaries.Add(dict);

                using var panel = new PanelViewModel();
                panel.ShowProfile("p.json", [MakeInstance("lab-01", "Laboratório 01", "de_mirage", 27115)]);
                var first = Assert.Single(panel.VisibleInstances);

                var kpi = new KpiMetricCard
                {
                    Title = "Total de servidores",
                    Value = panel.TotalServersCount.ToString(),
                    Subtitle = panel.TotalServersSubtitle,
                    ValueAutomationId = "DashTotalServers"
                };
                kpi.ApplyTemplate();

                var card = new ServerCardControl { DataContext = first };
                card.ApplyTemplate();
                Assert.NotNull(first.MapArtwork);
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
            throw new Xunit.Sdk.XunitException($"STA DashboardControls check failed: {failure}");
    }

    private sealed class FailingHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("Simulated offline network."));
    }
}
