using System.Globalization;
using CS2Servers.Contracts;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.ViewModels;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class CpuMonitoringPresentationTests
{
    private static PanelViewModel CreatePanelWithInstance(string id = "srv-01")
    {
        var panel = new PanelViewModel();
        var inst = ProfileStore.ToInstance(ProfileStore.NewInstance()) with
        {
            Id = id,
            Name = "Servidor Teste",
            Map = "de_mirage",
            GameMode = "casual",
            Port = 27115,
            MaxPlayers = 12,
            StartAutomatically = false,
            Tickrate = 64
        };
        panel.ShowProfile(
            "profile-test.json",
            [inst],
            _ => InstanceRuntimeSnapshot.Initial(id),
            _ => new InstanceObservationSnapshot(
                id, null, ObservationConfidence.Unknown,
                null, ObservationConfidence.Unknown,
                null, ObservationConfidence.Unknown,
                new PlayerCountObservation(null, 12, ObservationConfidence.Unknown, "Desconhecido")),
            p => new LocalConnectionInfo("127.0.0.1", p, $"127.0.0.1:{p}", $"connect 127.0.0.1:{p}", $"steam://connect/127.0.0.1:{p}", true),
            _ => true,
            _ => null);
        return panel;
    }

    private static WorkerStatusDto CreateStatus(double? cpuPercent, bool isOnline = true, int pid = 4321, double privMb = 48.5) =>
        new(
            isOnline, "2.2.7", IpcProtocol.CurrentVersion, pid, 1, "sess-cpu", "USER", "S-1-5-21-1",
            "C:\\prof", "C:\\inst", "c:\\inst\\cs2", DateTimeOffset.UtcNow.AddMinutes(-2), 120,
            cpuPercent, privMb, privMb + 10, 1, 0, false, null, DateTimeOffset.UtcNow, false, "Logon", []);

    [Fact]
    public void ApplyWorkerStatus_DistinguishesUnavailableFromZeroPercentAndRealValue()
    {
        using var panel = CreatePanelWithInstance();

        // 1. Initial Worker snapshot with CpuPercent = null -> "—" and progress bar collapsed
        panel.ApplyWorkerStatus(CreateStatus(cpuPercent: null), roundTripMs: 1.8);
        Assert.Equal("—", panel.ManagerCpuText);
        Assert.Null(panel.ShellCpuPercent);
        Assert.Equal("CPU (Worker)", panel.ManagerCpuLabel);
        Assert.Equal("RAM (Worker)", panel.ManagerRamLabel);
        Assert.Equal("Latência IPC", panel.ManagerLatencyLabel);
        Assert.Equal("Gestor · Worker (PID 4321)", panel.ManagerMetricsScopeText);
        Assert.Contains("Não representa a CPU global do Windows", panel.ManagerMetricsText, StringComparison.Ordinal);

        // 2. Subsequent WorkerStatusChanged event with genuine 0.0% -> displays "0.0%" / "0,0%" and keeps progress bar at 0
        panel.ApplyWorkerStatus(CreateStatus(cpuPercent: 0.0), roundTripMs: 1.5);
        Assert.Equal($"{0.0:F1}%", panel.ManagerCpuText);
        Assert.Equal(0.0, panel.ShellCpuPercent);

        // 3. Subsequent update with real non-zero percentage
        panel.ApplyWorkerStatus(CreateStatus(cpuPercent: 1.4), roundTripMs: 1.2);
        Assert.Equal($"{1.4:F1}%", panel.ManagerCpuText);
        Assert.Equal(1.4, panel.ShellCpuPercent);

        // 4. Worker disconnect clears live CPU and shows Offline scope
        panel.ApplyWorkerDisconnected("Worker offline");
        Assert.Equal("Offline", panel.ManagerCpuText);
        Assert.Null(panel.ShellCpuPercent);
        Assert.Equal("Gestor · Worker offline", panel.ManagerMetricsScopeText);
    }

    [Fact]
    public void ActiveServersMetricsSummary_AggregatesConfirmedValuesAndResetsOnDisconnect()
    {
        using var panel = CreatePanelWithInstance("srv-01");
        panel.ApplyWorkerStatus(CreateStatus(cpuPercent: 0.8), roundTripMs: 1.1);
        Assert.False(panel.HasActiveServersMetrics);

        // Server comes online without confirmed CPU sample yet -> shows CPU — (never fakes 0%)
        panel.ApplyLifecycleSnapshot(new InstanceRuntimeSnapshot(
            "srv-01", InstanceLifecycleState.Ready, "Pronto", "Em execução",
            Guid.NewGuid(), 1, 9001, DateTimeOffset.UtcNow, 27115, 12, true, false, null));
        Assert.True(panel.HasActiveServersMetrics);
        Assert.Equal("CPU — · RAM —", panel.ActiveServersMetricsSummaryText);

        // Confirmed CS2 observation arrives
        panel.ApplyObservation(new InstanceObservationSnapshot(
            "srv-01", TimeSpan.FromMinutes(2), ObservationConfidence.Confirmed,
            14.3, ObservationConfidence.Confirmed,
            2048.0, ObservationConfidence.Confirmed,
            new PlayerCountObservation(2, 12, ObservationConfidence.Confirmed, "2 / 12"),
            2200.0, "de_mirage", ObservationConfidence.Confirmed, "OK"));
        Assert.Equal($"CPU {14.3:F1}% · RAM {2048.0.ToString("F0", CultureInfo.CurrentCulture)} MiB", panel.ActiveServersMetricsSummaryText);

        // Worker disconnect clears active servers summary
        panel.ApplyWorkerDisconnected("Worker offline");
        Assert.False(panel.HasActiveServersMetrics);
        Assert.Equal("—", panel.ActiveServersMetricsSummaryText);
    }

    [Fact]
    public void LocalMode_DefaultScopeLabelsReflectManagerInsteadOfWorker()
    {
        using var panel = CreatePanelWithInstance();
        Assert.Equal("CPU (Gestor)", panel.ManagerCpuLabel);
        Assert.Equal("RAM (Gestor)", panel.ManagerRamLabel);
        Assert.Equal("Latência UI", panel.ManagerLatencyLabel);
        Assert.Equal("Gestor · A aguardar", panel.ManagerMetricsScopeText);
    }
}
