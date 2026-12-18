using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Operations;
using CS2Servers.Desktop.Services;
using CS2Servers.Desktop.ViewModels;
using Xunit;

namespace CS2Servers.Desktop.Tests;

public sealed class Stage165CBridgeTests
{
    [Fact]
    public void PanelViewModel_ClearsStaleMetricsImmediatelyOnWorkerDisconnect_AndResyncsOnSnapshot()
    {
        var panel = new PanelViewModel();
        var inst = ProfileStore.ToInstance(ProfileStore.NewInstance()) with
        {
            Id = "lab-01",
            Name = "Lab 01",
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
            _ => InstanceRuntimeSnapshot.Initial("lab-01"),
            _ => new CS2Servers.Core.Observation.InstanceObservationSnapshot(
                "lab-01", null, CS2Servers.Core.Observation.ObservationConfidence.Unknown,
                null, CS2Servers.Core.Observation.ObservationConfidence.Unknown,
                null, CS2Servers.Core.Observation.ObservationConfidence.Unknown,
                new CS2Servers.Core.Observation.PlayerCountObservation(null, 12, CS2Servers.Core.Observation.ObservationConfidence.Unknown, "Desconhecido")),
            p => new CS2Servers.Core.Observation.LocalConnectionInfo("127.0.0.1", p, $"127.0.0.1:{p}", $"connect 127.0.0.1:{p}", $"steam://connect/127.0.0.1:{p}", true),
            _ => true,
            _ => null);

        var status = new WorkerStatusDto(
            true, "2.1.0", IpcProtocol.CurrentVersion, 9999, 1, "sess1", "USER", "S-1-5-21-1",
            "C:\\prof", "C:\\inst", "c:\\inst\\cs2", DateTimeOffset.UtcNow.AddMinutes(-5), 300,
            1.5, 42.0, 50.0, 1, 1, false, null, DateTimeOffset.UtcNow, false, "Logon", []);

        var snap = new OperationalSnapshotDto(
            status,
            CS2Servers.Core.Autonomous.AutonomousSettingsStore.CreateDefaults(),
            [new InstanceRuntimeDto("lab-01", "Ready", "Pronto", "Em execução", Guid.NewGuid().ToString("N"), 1, 4444, DateTimeOffset.UtcNow, 27115, 12, true, false, "ShouldRun", "Ok")],
            [new InstanceObservationDto("lab-01", "Ready", 4444, 120, 12.5, 2200, 1900, "Confirmed", "Confirmed", true, "de_mirage", 3, 12, DateTimeOffset.UtcNow)],
            null, null, null, null, null, null, ["[12:00:00] Worker iniciado."], DateTimeOffset.UtcNow);

        panel.ApplyWorkerOperationalSnapshot(snap, 2.3);
        Assert.True(panel.IsWorkerConnected);
        Assert.Equal($"{2.3:F1} ms", panel.WorkerIpcLatencyText);
        Assert.Equal(InstanceLifecycleState.Ready, panel.AllInstances[0].LifecycleState);
        Assert.Equal($"{12.5:F1}%", panel.AllInstances[0].CpuCompactText);
        Assert.Equal("3 / 12", panel.AllInstances[0].PlayersCompactText);

        // Disconnection must immediately clear stale live indicators (never keep "12,5%" / Ready frozen)
        panel.ApplyWorkerDisconnected("Worker offline");
        Assert.False(panel.IsWorkerConnected);
        Assert.Equal("Offline", panel.ManagerCpuText);
        Assert.Equal(InstanceLifecycleState.Unknown, panel.AllInstances[0].LifecycleState);
        Assert.Equal("Inativo", panel.AllInstances[0].CpuCompactText);
        Assert.Equal("Inativo", panel.AllInstances[0].MemoryCompactText);
        Assert.Equal("Desconhecido", panel.AllInstances[0].CpuText);
        Assert.Equal("Desconhecido", panel.AllInstances[0].MemoryText);
    }

    [Fact]
    public void WorkerBridgeService_ShouldUseWorkerMode_RespectsDisableEnvironmentVariable()
    {
        string? prev = Environment.GetEnvironmentVariable("CS2SERVERS_V2_DISABLE_WORKER");
        try
        {
            Environment.SetEnvironmentVariable("CS2SERVERS_V2_DISABLE_WORKER", "1");
            Assert.False(WorkerBridgeService.ShouldUseWorkerMode());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CS2SERVERS_V2_DISABLE_WORKER", prev);
        }
    }
}
