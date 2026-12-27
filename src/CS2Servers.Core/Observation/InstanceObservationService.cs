using System.Collections.Concurrent;
using System.Diagnostics;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Observation;

public sealed record InstanceObservationSnapshot(
    string InstanceId,
    TimeSpan? Uptime,
    ObservationConfidence UptimeConfidence,
    double? CpuPercent,
    ObservationConfidence CpuConfidence,
    double? MemoryMb,
    ObservationConfidence MemoryConfidence,
    PlayerCountObservation Players,
    double? WorkingSetMb = null,
    string? CurrentMap = null,
    ObservationConfidence CurrentMapConfidence = ObservationConfidence.Unknown,
    string RconStatusText = "Sem verificação");

public sealed record ManagerHealthMetrics(
    double? CpuPercent,
    double PrivateMemoryMb,
    DateTimeOffset SampledAtUtc);

public sealed class InstanceObservationService : IAsyncDisposable
{
    private readonly InstanceLifecycleManager lifecycle;
    private readonly Func<string?> resolveLogsRoot;
    private readonly Func<DateTimeOffset> clock;
    private readonly ConcurrentDictionary<string, InstanceLogStore> logStores = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, InstanceObservationSnapshot> observations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> configuredMaxSlots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> rconStatuses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (TimeSpan Cpu, DateTimeOffset Wall, int Pid)> prevCpuSamples = new(StringComparer.Ordinal);

    private readonly bool useMonotonicWallClock;
    private readonly object managerSync = new();
    private (TimeSpan Cpu, DateTimeOffset Wall, long Timestamp)? prevManagerSample;
    private ManagerHealthMetrics lastManagerMetrics = new(null, 0, DateTimeOffset.UtcNow);
    private bool disposed;

    public event Action<InstanceObservationSnapshot>? ObservationUpdated;
    public event Action<string, InstanceLogSnapshot>? LogBatchReady;
    public event Action<ManagerHealthMetrics>? ManagerMetricsUpdated;

    public InstanceObservationService(
        InstanceLifecycleManager lifecycle,
        Func<string?> resolveLogsRoot,
        Func<DateTimeOffset>? clock = null)
    {
        this.lifecycle = lifecycle;
        this.resolveLogsRoot = resolveLogsRoot;
        this.useMonotonicWallClock = clock is null;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);

        this.lifecycle.OutputReceived += OnOutputReceived;
        this.lifecycle.SnapshotChanged += OnSnapshotChanged;
    }

    public void RegisterInstanceCapacity(string instanceId, int maxSlots) =>
        configuredMaxSlots[instanceId] = maxSlots;

    public InstanceLogStore GetOrCreateLogStore(string instanceId) =>
        logStores.GetOrAdd(instanceId, id =>
        {
            string? root = resolveLogsRoot();
            string? logPath = string.IsNullOrWhiteSpace(root)
                ? null
                : ServerConfigGenerator.GetInstanceLogsDirectory(root, id) is string dir
                    ? Path.Combine(dir, "server.log")
                    : null;
            return new InstanceLogStore(logPath);
        });

    public InstanceObservationSnapshot GetObservation(string instanceId)
    {
        int maxSlots = configuredMaxSlots.GetValueOrDefault(instanceId, 12);
        return observations.TryGetValue(instanceId, out var existing)
            ? existing
            : CreateUnknownObservation(instanceId, maxSlots);
    }

    public ManagerHealthMetrics GetLastManagerMetrics()
    {
        lock (managerSync) return lastManagerMetrics;
    }

    public void RecordRconTelemetry(string instanceId, bool succeeded, string statusLabel, ServerStatusTelemetry? telemetry)
    {
        if (disposed || string.IsNullOrWhiteSpace(instanceId)) return;
        string rconLabel = succeeded ? $"Confirmado ({statusLabel})" : statusLabel;
        rconStatuses[instanceId] = rconLabel;

        var store = GetOrCreateLogStore(instanceId);
        if (telemetry is not null)
        {
            if (!string.IsNullOrWhiteSpace(telemetry.Map))
                store.UpdateConfirmedMap(telemetry.Map);
            if (telemetry.Humans.HasValue)
                store.UpdateConfirmedPlayerCount(telemetry.Humans.Value, telemetry.Bots);
        }

        var snap = lifecycle.GetSnapshot(instanceId);
        bool active = snap.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready;
        int maxSlots = configuredMaxSlots.GetValueOrDefault(instanceId, 12);
        var current = GetObservation(instanceId);
        var (curMap, mapConf) = store.GetMapObservation(active);
        var players = store.GetPlayerObservation(maxSlots, active);

        var updated = current with
        {
            Players = players,
            CurrentMap = curMap,
            CurrentMapConfidence = mapConf,
            RconStatusText = active ? rconLabel : "Inativo"
        };
        if (current != updated)
        {
            observations[instanceId] = updated;
            ObservationUpdated?.Invoke(updated);
        }
    }

    public void FlushLogNotifications(string? searchQueryForSelected = null, string? selectedInstanceId = null)
    {
        if (!string.IsNullOrEmpty(selectedInstanceId))
        {
            if (logStores.TryGetValue(selectedInstanceId, out var selectedStore) && selectedStore.ConsumeChangedFlag())
                LogBatchReady?.Invoke(selectedInstanceId, selectedStore.GetSnapshot(searchQueryForSelected));
            return;
        }

        foreach (var (id, store) in logStores)
        {
            if (store.ConsumeChangedFlag())
                LogBatchReady?.Invoke(id, store.GetSnapshot(null));
        }
    }

    public void SampleActiveInstancesAndManager(IEnumerable<string> trackedInstanceIds)
    {
        if (disposed) return;
        var now = clock();

        foreach (string id in trackedInstanceIds)
        {
            var snap = lifecycle.GetSnapshot(id);
            int maxSlots = configuredMaxSlots.GetValueOrDefault(id, 12);
            bool active = snap.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready;

            if (!active || snap.ProcessId is not int pid || !snap.IsIdentityConfirmed)
            {
                prevCpuSamples.TryRemove(id, out _);
                var cleared = CreateUnknownObservation(id, maxSlots);
                if (!observations.TryGetValue(id, out var prev) || prev != cleared)
                {
                    observations[id] = cleared;
                    ObservationUpdated?.Invoke(cleared);
                }
                continue;
            }

            TimeSpan? uptime = snap.StartedAtUtc is DateTimeOffset started ? now - started : null;
            if (uptime < TimeSpan.Zero) uptime = TimeSpan.Zero;
            var uptimeConf = uptime.HasValue ? ObservationConfidence.Confirmed : ObservationConfidence.Unknown;

            var metrics = ReadProcessMetrics(id, pid);
            double? cpuPct = null;
            var cpuConf = ObservationConfidence.Unknown;
            double? memMb = null;
            double? wsMb = null;
            var memConf = ObservationConfidence.Unknown;

            if (metrics is not null)
            {
                memMb = metrics.PrivateMemoryBytes > 0
                    ? metrics.PrivateMemoryBytes / (1024.0 * 1024.0)
                    : metrics.WorkingSetBytes / (1024.0 * 1024.0);
                wsMb = metrics.WorkingSetBytes > 0
                    ? metrics.WorkingSetBytes / (1024.0 * 1024.0)
                    : memMb;
                memConf = ObservationConfidence.Confirmed;

                if (prevCpuSamples.TryGetValue(id, out var prevSample) && prevSample.Pid == pid)
                {
                    double wallMs = (now - prevSample.Wall).TotalMilliseconds;
                    if (wallMs > 10)
                    {
                        double cpuMs = (metrics.TotalProcessorTime - prevSample.Cpu).TotalMilliseconds;
                        cpuPct = Math.Clamp(cpuMs / (wallMs * Environment.ProcessorCount) * 100.0, 0.0, 100.0);
                        cpuConf = ObservationConfidence.Confirmed;
                    }
                }
                prevCpuSamples[id] = (metrics.TotalProcessorTime, now, pid);
            }
            else
            {
                prevCpuSamples.TryRemove(id, out _);
            }

            var players = logStores.TryGetValue(id, out var store)
                ? store.GetPlayerObservation(maxSlots, true)
                : new PlayerCountObservation(null, maxSlots, ObservationConfidence.Unknown, $"Desconhecido (0–{maxSlots})");
            var (curMap, mapConf) = store is not null
                ? store.GetMapObservation(true)
                : (null, ObservationConfidence.Unknown);
            string rconStatus = rconStatuses.TryGetValue(id, out var rs) ? rs : "Não consultado";

            var updated = new InstanceObservationSnapshot(
                id, uptime, uptimeConf, cpuPct, cpuConf, memMb, memConf, players,
                wsMb, curMap, mapConf, rconStatus);
            if (!observations.TryGetValue(id, out var current) || current != updated)
            {
                observations[id] = updated;
                ObservationUpdated?.Invoke(updated);
            }
        }

        SampleManager(now);
    }

    private void SampleManager(DateTimeOffset now)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            self.Refresh();
            var cpuTime = self.TotalProcessorTime;
            long nowTimestamp = Stopwatch.GetTimestamp();
            double memMb = self.PrivateMemorySize64 / (1024.0 * 1024.0);
            double? cpuPct = null;

            lock (managerSync)
            {
                if (prevManagerSample is var (prevCpu, prevWall, prevTimestamp))
                {
                    double wallMs = useMonotonicWallClock
                        ? Stopwatch.GetElapsedTime(prevTimestamp, nowTimestamp).TotalMilliseconds
                        : (now - prevWall).TotalMilliseconds;
                    if (wallMs > 10)
                        cpuPct = Math.Clamp((cpuTime - prevCpu).TotalMilliseconds / (wallMs * Environment.ProcessorCount) * 100.0, 0.0, 100.0);
                }
                prevManagerSample = (cpuTime, now, nowTimestamp);
                lastManagerMetrics = new ManagerHealthMetrics(cpuPct, memMb, now);
            }
            ManagerMetricsUpdated?.Invoke(lastManagerMetrics);
        }
        catch { }
    }

    private ProcessResourceMetrics? ReadProcessMetrics(string instanceId, int pid)
    {
        var managed = lifecycle.TryGetActiveProcess(instanceId);
        if (managed is not null && managed.ProcessId == pid)
            return managed.TryReadMetrics();

        // Confirmed reopened process via SystemProcessInspector check
        if (lifecycle.TryGetConfirmedProcessIdentity(instanceId)?.ProcessId != pid)
            return null;

        try
        {
            using var proc = Process.GetProcessById(pid);
            if (proc.HasExited) return null;
            return new ProcessResourceMetrics(proc.TotalProcessorTime, proc.PrivateMemorySize64, proc.WorkingSet64);
        }
        catch { return null; }
    }

    private void OnOutputReceived(string instanceId, string line, bool isError)
    {
        var store = GetOrCreateLogStore(instanceId);
        store.Append(line, isError, clock());
    }

    private void OnSnapshotChanged(InstanceRuntimeSnapshot snap)
    {
        var store = GetOrCreateLogStore(snap.InstanceId);
        if (snap.State == InstanceLifecycleState.StartRequested)
            store.ResetPlayerObservation();

        if (snap.State is InstanceLifecycleState.Stopped or InstanceLifecycleState.Failed or InstanceLifecycleState.ExternalConflict)
        {
            store.ResetPlayerObservation();
            prevCpuSamples.TryRemove(snap.InstanceId, out _);
            rconStatuses.TryRemove(snap.InstanceId, out _);
            int maxSlots = configuredMaxSlots.GetValueOrDefault(snap.InstanceId, 12);
            var cleared = CreateUnknownObservation(snap.InstanceId, maxSlots);
            observations[snap.InstanceId] = cleared;
            ObservationUpdated?.Invoke(cleared);
        }
    }

    private static InstanceObservationSnapshot CreateUnknownObservation(string instanceId, int maxSlots) => new(
        instanceId,
        null, ObservationConfidence.Unknown,
        null, ObservationConfidence.Unknown,
        null, ObservationConfidence.Unknown,
        new PlayerCountObservation(null, maxSlots, ObservationConfidence.Unknown, $"Desconhecido (0–{maxSlots})"),
        null, null, ObservationConfidence.Unknown, "Inativo");

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        lifecycle.OutputReceived -= OnOutputReceived;
        lifecycle.SnapshotChanged -= OnSnapshotChanged;
        foreach (var store in logStores.Values)
            await store.DisposeAsync();
    }
}
