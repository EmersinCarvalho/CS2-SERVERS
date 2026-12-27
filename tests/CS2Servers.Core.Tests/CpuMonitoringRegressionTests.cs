using CS2Servers.Core;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class CpuMonitoringRegressionTests
{
    private sealed class DummyPortProbe : IPortProbe
    {
        public bool IsPortInUse(int port) => false;
    }

    private sealed class DummyInspector : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => null;
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    [Fact]
    public async Task SampleManager_FirstSampleIsUnavailable_SecondSampleReturnsRealPercentage()
    {
        var now = new DateTimeOffset(2026, 12, 23, 18, 0, 0, TimeSpan.Zero);
        await using var lifecycle = new InstanceLifecycleManager(() => null, portProbe: new DummyPortProbe(), processInspector: new DummyInspector());
        await using var observation = new InstanceObservationService(lifecycle, () => null, () => now);

        var emitted = new List<ManagerHealthMetrics>();
        observation.ManagerMetricsUpdated += emitted.Add;

        // First sample has no baseline delta -> must be null (unavailable), never faked as 0%.
        observation.SampleActiveInstancesAndManager([]);
        var first = observation.GetLastManagerMetrics();
        Assert.Null(first.CpuPercent);
        Assert.True(first.PrivateMemoryMb > 0);
        Assert.Single(emitted);

        // If elapsed time is <= 10 ms, still unavailable.
        now = now.AddMilliseconds(5);
        observation.SampleActiveInstancesAndManager([]);
        Assert.Null(observation.GetLastManagerMetrics().CpuPercent);

        // Second valid sample (> 10 ms) returns a real finite percentage in [0, 100].
        now = now.AddSeconds(1);
        observation.SampleActiveInstancesAndManager([]);
        var second = observation.GetLastManagerMetrics();
        Assert.NotNull(second.CpuPercent);
        Assert.InRange(second.CpuPercent!.Value, 0.0, 100.0);
        Assert.Equal(3, emitted.Count);
    }

    [Fact]
    public async Task SampleManager_MonotonicClock_ComputesRealPercentageWithoutCustomClock()
    {
        await using var lifecycle = new InstanceLifecycleManager(() => null, portProbe: new DummyPortProbe(), processInspector: new DummyInspector());
        await using var observation = new InstanceObservationService(lifecycle, () => null);

        observation.SampleActiveInstancesAndManager([]);
        Assert.Null(observation.GetLastManagerMetrics().CpuPercent);

        await Task.Delay(50);
        observation.SampleActiveInstancesAndManager([]);
        var second = observation.GetLastManagerMetrics();
        Assert.NotNull(second.CpuPercent);
        Assert.InRange(second.CpuPercent!.Value, 0.0, 100.0);
    }
}
