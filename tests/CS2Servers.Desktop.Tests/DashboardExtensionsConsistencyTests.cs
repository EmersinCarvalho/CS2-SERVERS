using CS2Servers.Contracts;
using CS2Servers.Core.Updates;
using CS2Servers.Desktop.ViewModels;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class DashboardExtensionsConsistencyTests
{
    private static DashboardUpdateSummary AllUpToDateSummary() => new(
        "Atualizado (27459479)", ComponentUpdateState.UpToDate,
        "2 atualizado(s)", ComponentUpdateState.UpToDate,
        "Atualizado (1 instalado(s))", ComponentUpdateState.UpToDate,
        "Atualizado (0 itens)", ComponentUpdateState.UpToDate,
        0, false, null, false, null, DateTimeOffset.UtcNow, "Última verificação: agora",
        ConfirmedPendingItemsCount: 0,
        VerifiedFrameworksState: ComponentUpdateState.UpToDate,
        WorkshopHasAvailabilityWarning: false);

    [Fact]
    public void StandardizedIndicators_MatchAllFiveStatesAndBusy()
    {
        using var panel = new PanelViewModel { IsWorkerModeEnabled = true, IsWorkerConnected = true };
        panel.ApplyUpdateSummary(AllUpToDateSummary());

        Assert.Equal(ShellStatus.Healthy, panel.ShellUpdateRows.Single(r => r.Label == "Base CS2").Status);
        Assert.Equal(ShellStatus.Healthy, panel.ShellUpdateRows.Single(r => r.Label == "Frameworks").Status);
        Assert.Equal(ShellStatus.Healthy, panel.ShellUpdateRows.Single(r => r.Label == "Plugins").Status);
        Assert.Equal(ShellStatus.Healthy, panel.ShellUpdateRows.Single(r => r.Label == "Workshop").Status);
        Assert.Equal(0, panel.ShellPendingUpdates);
        Assert.False(panel.ShellHasPendingUpdates);

        // Attention
        panel.ApplyUpdateSummary(AllUpToDateSummary() with
        {
            PluginsState = ComponentUpdateState.UpdateAvailable,
            PendingUpdatesCount = 1,
            ConfirmedPendingItemsCount = 1
        });
        Assert.Equal(ShellStatus.Attention, panel.ShellUpdateRows.Single(r => r.Label == "Plugins").Status);
        Assert.Equal(1, panel.ShellPendingUpdates);

        // Unknown
        panel.ApplyUpdateSummary(AllUpToDateSummary() with
        {
            PluginsState = ComponentUpdateState.Unknown
        });
        Assert.Equal(ShellStatus.Unknown, panel.ShellUpdateRows.Single(r => r.Label == "Plugins").Status);

        // Failure
        panel.ApplyUpdateSummary(AllUpToDateSummary() with
        {
            PluginsState = ComponentUpdateState.Failed
        });
        Assert.Equal(ShellStatus.Failure, panel.ShellUpdateRows.Single(r => r.Label == "Plugins").Status);

        // Busy indicator while checking
        panel.ApplyUpdateSummary(AllUpToDateSummary());
        panel.IsCheckingUpdates = true;
        Assert.Equal(ShellStatus.Busy, panel.ShellUpdateRows.Single(r => r.Label == "Frameworks").Status);
        Assert.Equal(ShellStatus.Busy, panel.ShellUpdateRows.Single(r => r.Label == "Plugins").Status);
        Assert.Equal("Em curso", panel.ShellUpdatesValue);
        panel.IsCheckingUpdates = false;
        Assert.Equal(ShellStatus.Healthy, panel.ShellUpdateRows.Single(r => r.Label == "Frameworks").Status);
    }

    [Fact]
    public void ManagerUpdate_SameVersionAsInstalled_IsNeverCountedAsPending()
    {
        using var panel = new PanelViewModel { IsWorkerModeEnabled = true, IsWorkerConnected = true };
        panel.ApplyUpdateSummary(AllUpToDateSummary());

        var sameVersionAvailable = new SelfUpdateStatusDto(
            "2.2.4", "Stable", "2.2.4", UpdateChannel.Stable, "Lab", true,
            SelfUpdatePolicy.Manual, 6, SignatureStatus.Valid, SelfUpdateOperationState.Available,
            "Verificado", null, false, DateTimeOffset.UtcNow, null, null, [], false, null, [], null);

        panel.ApplySelfUpdateStatus(sameVersionAvailable);
        Assert.Equal(0, panel.ShellPendingUpdates);
        Assert.False(panel.ShellHasPendingUpdates);
        Assert.Equal(ShellStatus.Healthy, panel.ShellUpdateRows.Single(r => r.Label == "Gestor").Status);
        Assert.True(panel.ShellAllUpdated);
    }
}
