using CS2Servers.Contracts;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;
using CS2Servers.Desktop.ViewModels;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage171DashboardPresentationTests
{
    private static DashboardUpdateSummary UpdateSummary(int components = 0, int items = 0) => new(
        "Atualizado (123456)", ComponentUpdateState.UpToDate, "Atualizado", ComponentUpdateState.UpToDate,
        "Atualizado", ComponentUpdateState.UpToDate, "Atualizado", ComponentUpdateState.UpToDate,
        components, false, null, false, null, DateTimeOffset.UtcNow, "Verificado", items);

    [Fact]
    public void UpdatesConsolidateOnlyWhenAllFiveComponentsAreConfirmed()
    {
        using var panel = new PanelViewModel { IsWorkerModeEnabled = true, IsWorkerConnected = true };
        panel.ApplyUpdateSummary(UpdateSummary());
        Assert.False(panel.ShellAllUpdated);
        Assert.Equal(ShellStatus.Unknown, panel.ShellUpdateRows.Single(x => x.Label == "Gestor").Status);

        var manager = new SelfUpdateStatusDto("2.2.0", "Lab", null, UpdateChannel.Stable, "Lab", true,
            SelfUpdatePolicy.Manual, 6, SignatureStatus.Valid, SelfUpdateOperationState.Idle,
            "Verificado", null, false, DateTimeOffset.UtcNow, null, null, [], false, null, [], null);
        panel.ApplySelfUpdateStatus(manager);
        Assert.True(panel.ShellAllUpdated);

        panel.ApplyUpdateSummary(UpdateSummary(2, 6) with { WorkshopState = ComponentUpdateState.UpdateAvailable });
        panel.ApplySelfUpdateStatus(manager with { AvailableVersion = "2.3.0", OperationState = SelfUpdateOperationState.Available });
        Assert.False(panel.ShellAllUpdated);
        Assert.Equal(7, panel.ShellPendingUpdates);

        panel.ApplyUpdateSummary(UpdateSummary() with { VerifiedFrameworksState = ComponentUpdateState.Failed });
        Assert.Equal(ShellStatus.Failure, panel.ShellUpdateRows.Single(x => x.Label == "Frameworks").Status);

        panel.ApplyWorkerDisconnected("Sem ligação");
        Assert.All(panel.ShellUpdateRows, row => Assert.Equal(ShellStatus.Unavailable, row.Status));
        Assert.False(panel.ShellHasPendingUpdates);
        Assert.Equal("Indisponível", panel.ShellUpdatesValue);
    }

    [Fact]
    public void MaintenanceAndCriticalHealthHaveDistinctIndicators()
    {
        using var panel = new PanelViewModel();
        var summary = new SystemHealthSummaryDto(SystemHealthState.MaintenanceInProgress,
            "Em manutenção", "Operação em curso", 0, 0, 0, 0, "Automations", DateTimeOffset.UtcNow);
        panel.ApplySystemHealth(summary);
        panel.ApplyUpdateSummary(UpdateSummary() with { IsMaintenanceActive = true, ActiveMaintenanceText = "Em curso" });
        Assert.Equal("Manutenção", panel.ShellHealthLabel);
        Assert.Equal("Manutenção", panel.ShellAlertValue);
        Assert.Equal(ShellStatus.Busy, panel.ShellHealthStatus);
        Assert.False(panel.ShellAllUpdated);

        panel.ApplySystemHealth(summary with { State = SystemHealthState.CriticalFailure });
        Assert.Equal(ShellStatus.Failure, panel.ShellHealthStatus);
    }

    [Fact]
    public void CardsKeepUnknownPopulationDistinctFromConfirmedZeroAndUseRuntimeCapacity()
    {
        using var panel = new PanelViewModel();
        var catalog = new CatalogInstance("srv", "Laboratório", "srv", "de_mirage", "casual", 27841, 12, 64, false, [], false);
        panel.ShowProfile("profile.json", [catalog]);
        var server = Assert.Single(panel.AllInstances);
        panel.ApplyLifecycleSnapshot(new InstanceRuntimeSnapshot("srv", InstanceLifecycleState.Unknown, "Desconhecido", "Sem dados",
            null, 0, null, null, null, null, false, false, null));

        Assert.Equal("—", panel.ShellOfflineValue);
        Assert.Equal("— / 12", server.CardPlayersLabel);
        Assert.False(server.CardHasOccupancy);

        var snapshot = new InstanceRuntimeSnapshot("srv", InstanceLifecycleState.Ready, "Servidor pronto", "Ativo",
            Guid.NewGuid(), 1, 1234, DateTimeOffset.UtcNow, 27841, 10, true, true, null);
        panel.ApplyLifecycleSnapshot(snapshot);
        panel.ApplyObservation(new InstanceObservationSnapshot("srv", TimeSpan.FromMinutes(3), ObservationConfidence.Confirmed,
            null, ObservationConfidence.Unknown, null, ObservationConfidence.Unknown,
            new PlayerCountObservation(4, 10, ObservationConfidence.Confirmed, "4 / 10"),
            CurrentMap: "de_dust2", CurrentMapConfidence: ObservationConfidence.Confirmed));
        Assert.Equal("4 / 10", server.CardPlayersLabel);
        Assert.Equal(40, server.CardOccupancy);
        Assert.Equal("de_dust2", server.CardMapLabel);
        Assert.Equal(ShellStatus.Healthy, server.CardStatus);

        panel.ApplyLifecycleSnapshot(snapshot with { State = InstanceLifecycleState.Stopped, StatusLabel = "Parado", ConfirmedSlots = null });
        Assert.Equal("0 / 12", server.CardPlayersLabel);
        Assert.Equal("1", panel.ShellOfflineValue);
        Assert.False(server.CardHasOccupancy);
    }

    [Fact]
    public void RecentActivityShowsTheLatestFiveInDescendingOrder()
    {
        using var panel = new PanelViewModel();
        var now = DateTimeOffset.UtcNow;
        panel.MergePersistedActivities(Enumerable.Range(1, 7).Select(i => new ActivityItem(now.AddMinutes(i), "Backup", $"Backup {i}")));

        Assert.Equal(7, panel.ActivityFeed.Count);
        Assert.Equal(new[] { "Backup 7", "Backup 6", "Backup 5", "Backup 4", "Backup 3" },
            panel.DashboardRecentActivities.Select(x => x.Message));
    }
}

