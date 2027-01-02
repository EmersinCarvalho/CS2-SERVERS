using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maps;

namespace CS2Servers.Core.Operations;

public sealed partial class InstanceLifecycleManager : IAsyncDisposable
{
    [GeneratedRegex(@"\b(\d+)\s+player server started\b", RegexOptions.IgnoreCase)]
    private static partial Regex ServerStartedRegex();

    [GeneratedRegex(@"players\s*:.*?\((\d+)\s+max\)", RegexOptions.IgnoreCase)]
    private static partial Regex StatusPlayersRegex();

    [GeneratedRegex(@"^SV:\s*addon='([1-9]\d{0,14})'", RegexOptions.IgnoreCase)]
    private static partial Regex AddonMountedRegex();

    [GeneratedRegex(@"^Host activate:\s*(?:Loading|Changelevel)\s*\(([^)]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex HostActivateMapRegex();

    private sealed class ManagedRuntime
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim ActionGate = new(1, 1);
        public InstanceRuntimeSnapshot Snapshot;
        public long Generation;
        public Guid? RunId;
        public IManagedProcess? Process;
        public FileStream? RuntimeLease;
        public FileStream? InstanceRuntimeLease;
        public CancellationTokenSource? StartCts;
        public CancellationTokenSource? ReadinessCts;
        public CancellationTokenSource? ReconciledMonitorCts;
        public TaskCompletionSource? ExitTcs;
        public Task? StopTask;
        public int RequestedSlots;
        public int ConfiguredPort;
        public DateTimeOffset? ConfirmedProcessStartTimeUtc;
        public InstanceMapRotation? ActiveRotation;
        public string? CurrentMap;
        public string? PendingAddonId;
        public string? ActiveRconPassword;
        public bool IntermissionAdvanceScheduled;
        public bool Stopping;
        public bool TimedOut;

        public ManagedRuntime(string instanceId) => Snapshot = InstanceRuntimeSnapshot.Initial(instanceId);
    }

    private readonly Func<Installation?> resolveInstallation;
    private readonly IManagedProcessLauncher launcher;
    private readonly IPortProbe portProbe;
    private readonly IProcessInspector processInspector;
    private readonly IRconClient rconClient;
    private readonly TimeSpan readinessTimeout;
    private readonly TimeSpan stopGracePeriod;
    private readonly TimeSpan reconciledPollInterval;
    private readonly Func<string, Task<InstanceMapRotation?>>? resolveRotation;
    private Func<string, bool>? isStartBlockedByMaintenance;
    private Func<string, InstanceRuntimeLaunchOverlay?>? resolveLaunchOverlay;
    private readonly ConcurrentDictionary<string, ManagedRuntime> runtimes = new(StringComparer.Ordinal);
    private bool disposed;

    public event Action<InstanceRuntimeSnapshot>? SnapshotChanged;
    public event Action<string, string, bool>? OutputReceived;

    public InstanceLifecycleManager(
        Func<Installation?> resolveInstallation,
        IManagedProcessLauncher? launcher = null,
        IPortProbe? portProbe = null,
        IProcessInspector? processInspector = null,
        TimeSpan? readinessTimeout = null,
        TimeSpan? stopGracePeriod = null,
        Func<string, Task<InstanceMapRotation?>>? resolveRotation = null,
        IRconClient? rconClient = null,
        TimeSpan? reconciledPollInterval = null)
    {
        this.resolveInstallation = resolveInstallation;
        this.launcher = launcher ?? new SystemManagedProcessLauncher();
        this.portProbe = portProbe ?? new SystemPortProbe();
        this.processInspector = processInspector ?? new SystemProcessInspector();
        this.rconClient = rconClient ?? new SystemRconClient();
        this.readinessTimeout = readinessTimeout ?? TimeSpan.FromSeconds(90);
        this.stopGracePeriod = stopGracePeriod ?? TimeSpan.FromSeconds(5);
        this.reconciledPollInterval = reconciledPollInterval ?? TimeSpan.FromSeconds(1);
        this.resolveRotation = resolveRotation;
    }

    public void SetMaintenanceStartGuard(Func<string, bool>? guard) => isStartBlockedByMaintenance = guard;

    public void SetLaunchOverlayResolver(Func<string, InstanceRuntimeLaunchOverlay?>? resolver) => resolveLaunchOverlay = resolver;

    public InstanceRuntimeSnapshot GetSnapshot(string instanceId) =>
        runtimes.TryGetValue(instanceId, out var runtime) ? ReadSnapshot(runtime) : InstanceRuntimeSnapshot.Initial(instanceId);

    public IManagedProcess? TryGetActiveProcess(string instanceId)
    {
        if (!runtimes.TryGetValue(instanceId, out var runtime)) return null;
        lock (runtime.Sync) return runtime.Process;
    }

    public ProcessIdentityInfo? TryGetConfirmedProcessIdentity(string instanceId)
    {
        var snap = GetSnapshot(instanceId);
        if (!snap.IsIdentityConfirmed || snap.ProcessId is not int pid) return null;
        return processInspector.TryGetProcess(pid);
    }

    public string? GetCurrentMap(string instanceId)
    {
        if (!runtimes.TryGetValue(instanceId, out var runtime)) return null;
        lock (runtime.Sync) return runtime.CurrentMap;
    }

    public void RefreshRotation(string instanceId, InstanceMapRotation rotation)
    {
        if (!runtimes.TryGetValue(instanceId, out var runtime)) return;

        long gen;
        int port;
        int? pid;
        string? rconPassword;
        string? nextCommand = null;

        lock (runtime.Sync)
        {
            runtime.ActiveRotation = rotation;
            runtime.IntermissionAdvanceScheduled = false;
            if (runtime.Snapshot.State is not (InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready))
                return;

            if (rotation.AutoAdvance && rotation.Maps.Count > 1)
            {
                string current = runtime.CurrentMap ?? rotation.InitialMap;
                string? next = MapRotationStore.GetNextMap(rotation, current);
                if (!string.IsNullOrWhiteSpace(next))
                {
                    nextCommand = MapCatalogService.IsValidMapIdentifier(next)
                        ? $"nextlevel \"{next}\""
                        : (MapCatalogService.IsWorkshopMapReference(next) ? "nextlevel \"\"" : null);
                }
            }

            gen = runtime.Generation;
            port = runtime.ConfiguredPort;
            pid = runtime.Process?.ProcessId ?? runtime.Snapshot.ProcessId;
            rconPassword = runtime.ActiveRconPassword;
        }

        if (nextCommand is not null)
            _ = SendRotationRconAsync(runtime, instanceId, gen, port, pid, rconPassword, nextCommand);
    }

    private static InstanceRuntimeSnapshot ReadSnapshot(ManagedRuntime runtime)
    {
        lock (runtime.Sync) return runtime.Snapshot;
    }

    private void Publish(ManagedRuntime runtime, InstanceRuntimeSnapshot next)
    {
        lock (runtime.Sync) runtime.Snapshot = next;
        SnapshotChanged?.Invoke(next);
    }

    public async Task<InstanceRuntimeSnapshot> ReconcileInstanceAsync(string instanceId, int configuredPort, CancellationToken token = default)
    {
        var results = await ReconcileAllAsync([(instanceId, configuredPort)], token);
        return results[instanceId];
    }

    public async Task<IReadOnlyDictionary<string, InstanceRuntimeSnapshot>> ReconcileAllAsync(
        IReadOnlyList<(string InstanceId, int ConfiguredPort)> instances,
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var results = new Dictionary<string, InstanceRuntimeSnapshot>(StringComparer.Ordinal);
        if (instances.Count == 0)
            return results;

        var installation = resolveInstallation();
        if (installation is null)
        {
            foreach (var (id, _) in instances)
            {
                var rt = runtimes.GetOrAdd(id, k => new ManagedRuntime(k));
                results[id] = ReadSnapshot(rt);
            }
            return results;
        }

        string expectedExe = Path.GetFullPath(installation.Executable);
        var confirmedPids = new HashSet<int>();
        var unconfirmed = new List<(string InstanceId, int ConfiguredPort, ManagedRuntime Runtime)>();

        // Pass 1: Identify and confirm all known managed instances first, regardless of profile order.
        foreach (var (instanceId, configuredPort) in instances)
        {
            var runtime = runtimes.GetOrAdd(instanceId, id => new ManagedRuntime(id));

            bool activeInMemory = false;
            int? activePid = null;
            lock (runtime.Sync)
            {
                if (runtime.Process is not null || runtime.Snapshot.State is InstanceLifecycleState.StartRequested or InstanceLifecycleState.Stopping)
                {
                    activeInMemory = true;
                    activePid = runtime.Snapshot.ProcessId;
                }
            }
            if (activeInMemory)
            {
                if (activePid.HasValue) confirmedPids.Add(activePid.Value);
                results[instanceId] = ReadSnapshot(runtime);
                continue;
            }

            string runRecordPath = GetRunRecordPath(installation.Root, instanceId);
            PersistedRunRecord? record = await TryReadRunRecordAsync(runRecordPath, token);
            if (record is not null)
            {
                var proc = processInspector.TryGetProcess(record.ProcessId);
                bool sameStart = proc is not null && Math.Abs((proc.StartTimeUtc - record.ProcessStartTimeUtc).TotalSeconds) <= 2.0;
                bool sameExe = proc?.ExecutablePath is not null
                    && string.Equals(Path.GetFullPath(proc.ExecutablePath), expectedExe, StringComparison.OrdinalIgnoreCase);

                if (proc is not null && sameStart && sameExe && confirmedPids.Add(proc.ProcessId))
                {
                    var monitorCts = new CancellationTokenSource();
                    lock (runtime.Sync)
                    {
                        runtime.ConfiguredPort = record.Port;
                        runtime.ConfirmedProcessStartTimeUtc = record.ProcessStartTimeUtc;
                        runtime.ReconciledMonitorCts?.Cancel();
                        runtime.ReconciledMonitorCts?.Dispose();
                        runtime.ReconciledMonitorCts = monitorCts;
                        if (runtime.RuntimeLease is null)
                        {
                            try { runtime.RuntimeLease = installation.AcquireRuntime(); }
                            catch (IOException) { }
                        }
                        if (runtime.InstanceRuntimeLease is null)
                        {
                            try { runtime.InstanceRuntimeLease = installation.AcquireInstanceRuntime(instanceId); }
                            catch (IOException) { }
                        }
                    }

                    var confirmed = new InstanceRuntimeSnapshot(
                        instanceId,
                        InstanceLifecycleState.Ready,
                        "Ativo (reabertura confirmada)",
                        $"Processo confirmado após reabertura (PID {proc.ProcessId}). Consola anterior indisponível.",
                        record.RunId,
                        ReadGeneration(runtime),
                        proc.ProcessId,
                        record.StartedAtUtc,
                        record.Port,
                        null,
                        true,
                        false,
                        null);
                    Publish(runtime, confirmed);
                    results[instanceId] = confirmed;
                    _ = MonitorReconciledProcessExitAsync(
                        runtime,
                        instanceId,
                        confirmed.Generation,
                        proc.ProcessId,
                        record.ProcessStartTimeUtc,
                        installation.Root,
                        expectedExe,
                        monitorCts.Token);
                    continue;
                }

                // Saved run no longer matches a live process with confirmed identity (including PID reuse); clear stale run record.
                TryDeleteFile(runRecordPath);
            }

            unconfirmed.Add((instanceId, configuredPort, runtime));
        }

        // Also recognize any other valid persisted run records on disk (e.g. if caller only reconciled a subset).
        string runDir = Path.Combine(installation.Root, "runtime-runs");
        if (Directory.Exists(runDir))
        {
            foreach (string file in Directory.EnumerateFiles(runDir, "*.json", SearchOption.TopDirectoryOnly))
            {
                var otherRec = await TryReadRunRecordAsync(file, token);
                if (otherRec is null || confirmedPids.Contains(otherRec.ProcessId)) continue;
                var proc = processInspector.TryGetProcess(otherRec.ProcessId);
                bool sameStart = proc is not null && Math.Abs((proc.StartTimeUtc - otherRec.ProcessStartTimeUtc).TotalSeconds) <= 2.0;
                bool sameExe = proc?.ExecutablePath is not null
                    && string.Equals(Path.GetFullPath(proc.ExecutablePath), expectedExe, StringComparison.OrdinalIgnoreCase);
                if (proc is not null && sameStart && sameExe)
                    confirmedPids.Add(proc.ProcessId);
            }
        }

        // Include any already-confirmed PIDs currently tracked in memory across all runtimes.
        foreach (var rt in runtimes.Values)
        {
            lock (rt.Sync)
            {
                if (rt.Snapshot.ProcessId is int knownPid && rt.Snapshot.IsIdentityConfirmed)
                    confirmedPids.Add(knownPid);
            }
        }

        string exeName = Path.GetFileNameWithoutExtension(expectedExe);
        bool unknownSameBase = processInspector.FindByExecutableName(exeName).Any(p =>
            p.ExecutablePath is not null
            && string.Equals(Path.GetFullPath(p.ExecutablePath), expectedExe, StringComparison.OrdinalIgnoreCase)
            && !confirmedPids.Contains(p.ProcessId));

        // Pass 2: Classify remaining unconfirmed instances against external processes and occupied ports.
        foreach (var (instanceId, configuredPort, runtime) in unconfirmed)
        {
            bool portInUse = portProbe.IsPortInUse(configuredPort);
            if (portInUse || unknownSameBase)
            {
                string reason = portInUse
                    ? $"Conflito na reabertura: porta {configuredPort} ocupada sem identidade V2 confirmada."
                    : "Conflito na reabertura: existe um processo CS2 da base V2 cuja identidade não foi confirmada.";
                var conflict = new InstanceRuntimeSnapshot(
                    instanceId,
                    InstanceLifecycleState.ExternalConflict,
                    "Conflito externo",
                    reason,
                    null,
                    ReadGeneration(runtime),
                    null,
                    null,
                    null,
                    null,
                    false,
                    false,
                    reason);
                Publish(runtime, conflict);
                results[instanceId] = conflict;
            }
            else if (ReadSnapshot(runtime).State == InstanceLifecycleState.ExternalConflict)
            {
                var stopped = InstanceRuntimeSnapshot.Initial(instanceId);
                Publish(runtime, stopped);
                results[instanceId] = stopped;
            }
            else
            {
                results[instanceId] = ReadSnapshot(runtime);
            }
        }

        return results;
    }

    private static long ReadGeneration(ManagedRuntime runtime)
    {
        lock (runtime.Sync) return runtime.Generation;
    }

    public async Task<InstanceRuntimeSnapshot> StartAsync(InstanceLaunchProfile profile, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        string id = profile.Instance.Id;
        var runtime = runtimes.GetOrAdd(id, k => new ManagedRuntime(k));

        long generation;
        Guid runId;
        CancellationTokenSource startCts;

        lock (runtime.Sync)
        {
            if (isStartBlockedByMaintenance?.Invoke(id) == true)
            {
                throw new InvalidOperationException("A base CS2 encontra-se em manutenção coordenada ativa; arranque adiado até concluir.");
            }
            if (runtime.Snapshot.State is InstanceLifecycleState.StartRequested
                or InstanceLifecycleState.ProcessCreated
                or InstanceLifecycleState.Ready
                or InstanceLifecycleState.Stopping)
            {
                throw new InvalidOperationException("Já existe um arranque, execução ou paragem em curso para esta instância.");
            }
            if (runtime.Snapshot.State == InstanceLifecycleState.ExternalConflict)
            {
                throw new InvalidOperationException("Existe um conflito de processo ou porta sem identidade confirmada.");
            }

            generation = ++runtime.Generation;
            runId = Guid.NewGuid();
            runtime.RunId = runId;
            runtime.Stopping = false;
            runtime.TimedOut = false;
            runtime.RequestedSlots = profile.Instance.MaxPlayers;
            runtime.ConfiguredPort = profile.Instance.Port;
            runtime.StartCts?.Dispose();
            startCts = runtime.StartCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            runtime.ReconciledMonitorCts?.Cancel();
            runtime.ReconciledMonitorCts?.Dispose();
            runtime.ReconciledMonitorCts = null;

            runtime.Snapshot = new InstanceRuntimeSnapshot(
                id,
                InstanceLifecycleState.StartRequested,
                "Pedido aceite",
                "Pedido de arranque aceite. A validar base, porta e configuração…",
                runId,
                generation,
                null,
                null,
                null,
                null,
                false,
                false,
                null);
        }

        SnapshotChanged?.Invoke(ReadSnapshot(runtime));

        await runtime.ActionGate.WaitAsync(startCts.Token);
        FileStream? lease = null;
        FileStream? instanceLease = null;
        try
        {
            startCts.Token.ThrowIfCancellationRequested();

            var installation = resolveInstallation()
                ?? throw new IOException("Caminho da instalação V2 inválido ou não configurado.");

            // Check another managed instance does not already hold this port.
            foreach (var other in runtimes.Values)
            {
                if (ReferenceEquals(other, runtime)) continue;
                lock (other.Sync)
                {
                    if (other.ConfiguredPort == profile.Instance.Port &&
                        other.Snapshot.State is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready or InstanceLifecycleState.Stopping)
                    {
                        throw new IOException($"A porta {profile.Instance.Port} já está em uso por outra instância gerida ({other.Snapshot.InstanceId}).");
                    }
                }
            }

            if (portProbe.IsPortInUse(profile.Instance.Port))
                throw new IOException($"A porta {profile.Instance.Port} já está ocupada no sistema.");

            if (!File.Exists(installation.Executable) || new FileInfo(installation.Executable).Length == 0)
                throw new IOException($"Executável do servidor ausente em {installation.Executable}. Prepare a base CS2 primeiro.");

            // Acquire shared runtime lock (fails if SteamCMD maintenance is active or root unprepared).
            try
            {
                lease = installation.AcquireRuntime();
            }
            catch (IOException)
            {
                throw new IOException("A base CS2 não está disponível (manutenção em curso ou raiz por preparar).");
            }

            // Acquire per-instance runtime lock (fails if a per-instance plugin update/scope change is writing this instance's store).
            try
            {
                instanceLease = installation.AcquireInstanceRuntime(id);
            }
            catch (IOException)
            {
                throw new IOException($"A instância '{profile.Instance.Name}' encontra-se em manutenção de plugins; aguarde a conclusão.");
            }

            // Ensure no unconfirmed reopened process exists on this instance.
            var existingRecord = await TryReadRunRecordAsync(GetRunRecordPath(installation.Root, id), startCts.Token);
            if (existingRecord is not null)
            {
                var existingProc = processInspector.TryGetProcess(existingRecord.ProcessId);
                bool sameStart = existingProc is not null && Math.Abs((existingProc.StartTimeUtc - existingRecord.ProcessStartTimeUtc).TotalSeconds) <= 2.0;
                bool sameExe = existingProc?.ExecutablePath is not null
                    && string.Equals(Path.GetFullPath(existingProc.ExecutablePath), Path.GetFullPath(installation.Executable), StringComparison.OrdinalIgnoreCase);
                if (existingProc is not null && sameStart && sameExe)
                    throw new IOException($"Já existe um processo desta instância em execução (PID {existingProc.ProcessId}).");
                TryDeleteFile(GetRunRecordPath(installation.Root, id));
            }

            string rconPassword = await ServerConfigGenerator.GetOrCreateRconPasswordAsync(installation.Root, id, startCts.Token);
            InstanceRuntimeLaunchOverlay? launchOverlay = resolveLaunchOverlay?.Invoke(id);
            InstanceLaunchProfile effectiveProfile = ServerConfigGenerator.ApplyOverlay(profile, launchOverlay);
            InstanceMapRotation? rotation = resolveRotation is not null ? await resolveRotation(id) : null;
            bool preferOverlayMap = !string.IsNullOrWhiteSpace(launchOverlay?.Map);
            InstanceMapRotation? effectiveRotation = preferOverlayMap ? null : rotation;
            await ServerConfigGenerator.WriteServerCfgAsync(installation.BaseDirectory, installation.Root, effectiveProfile, rconPassword, startCts.Token, effectiveRotation);

            var pluginFilter = launchOverlay?.ExcludePluginNames is { Count: > 0 }
                ? new PluginMaterializationFilter(launchOverlay.ExcludePluginNames)
                : null;
            string? cssBasePathRelative = InstancePluginRuntimeMaterializer.MaterializeForInstance(installation, id, pluginFilter);
            var args = ServerConfigGenerator.BuildLaunchArguments(
                effectiveProfile.Instance,
                rconPassword,
                effectiveRotation,
                cssBasePathRelative,
                launchOverlay?.GameAlias,
                preferOverlayMap);
            if (launchOverlay is not null)
                OutputReceived?.Invoke(id, $"Perfil de arranque aplicado (overlay): {launchOverlay.ProfileLabel}" +
                    (launchOverlay.ExcludePluginNames is { Count: > 0 } ? $" | plugins excluídos: {string.Join(", ", launchOverlay.ExcludePluginNames)}" : ""), false);
            if (!string.IsNullOrWhiteSpace(cssBasePathRelative))
            {
                OutputReceived?.Invoke(id, $"Plugins isolados materializados em: {cssBasePathRelative}", false);
                if (DirectoryJunctionHelper.IsRedirectionGuardActive())
                {
                    OutputReceived?.Invoke(
                        id,
                        "[AVISO] Windows RedirectionGuard (ProcessRedirectionTrustPolicy) está ativo neste processo Worker/CS2. O Windows bloqueará junções NTFS em +css_basepath e impedirá o CounterStrikeSharp de carregar hostfxr.dll e plugins. Feche o gestor e o Worker completamente e abra o CS2 Servers V2 pelo Menu Iniciar ou atalho.",
                        true);
                }
            }
            OutputReceived?.Invoke(id, $"A iniciar servidor na porta {profile.Instance.Port}: {installation.Executable} {ServerConfigGenerator.MaskSensitiveArguments(args)}", false);

            startCts.Token.ThrowIfCancellationRequested();

            var process = launcher.Start(installation.Executable, installation.BaseDirectory, args);
            var startedUtc = DateTimeOffset.UtcNow;
            var exitTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readinessCts = new CancellationTokenSource();

            lock (runtime.Sync)
            {
                if (runtime.Generation != generation)
                {
                    process.KillTree();
                    lease.Dispose();
                    instanceLease?.Dispose();
                    return ReadSnapshot(runtime);
                }

                runtime.Process = process;
                runtime.RuntimeLease = lease;
                lease = null;
                runtime.InstanceRuntimeLease = instanceLease;
                instanceLease = null;
                runtime.ExitTcs = exitTcs;
                runtime.ReadinessCts = readinessCts;
                runtime.ActiveRotation = effectiveRotation;
                runtime.ActiveRconPassword = rconPassword;
                runtime.CurrentMap = effectiveRotation?.InitialMap ?? effectiveProfile.Instance.Map;
                runtime.PendingAddonId = null;
                runtime.IntermissionAdvanceScheduled = false;
            }

            var createdSnapshot = new InstanceRuntimeSnapshot(
                id,
                InstanceLifecycleState.ProcessCreated,
                "Processo criado",
                $"Processo criado (PID {process.ProcessId}). A aguardar prontidão do servidor…",
                runId,
                generation,
                process.ProcessId,
                startedUtc,
                profile.Instance.Port,
                null,
                true,
                false,
                null);
            Publish(runtime, createdSnapshot);

            process.OutputLineReceived += (line, isError) => OnProcessOutput(runtime, generation, line, isError);
            process.Exited += code => OnProcessExited(runtime, generation, installation.Root, code);

            string runRecordPath = GetRunRecordPath(installation.Root, id);
            if (!process.HasExited)
            {
                await WriteRunRecordAsync(
                    runRecordPath,
                    new PersistedRunRecord(id, runId, process.ProcessId, process.StartTimeUtc, Path.GetFullPath(installation.Executable), profile.Instance.Port, startedUtc),
                    CancellationToken.None);

                if (process.HasExited || ReadGeneration(runtime) != generation)
                    TryDeleteFile(runRecordPath);
            }

            if (process.HasExited)
                OnProcessExited(runtime, generation, installation.Root, process.ExitCode);
            else
                _ = MonitorReadinessTimeoutAsync(runtime, generation, readinessCts.Token);

            return ReadSnapshot(runtime);
        }
        catch (OperationCanceledException)
        {
            lease?.Dispose();
            instanceLease?.Dispose();
            var failed = new InstanceRuntimeSnapshot(
                id, InstanceLifecycleState.Stopped, "Parado", "Arranque cancelado antes da criação do processo.",
                runId, generation, null, null, null, null, false, false, null);
            if (ReadGeneration(runtime) == generation)
                Publish(runtime, failed);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            lease?.Dispose();
            instanceLease?.Dispose();
            var failed = new InstanceRuntimeSnapshot(
                id, InstanceLifecycleState.Failed, "Falha", ex.Message,
                runId, generation, null, null, null, null, false, false, ex.Message);
            if (ReadGeneration(runtime) == generation)
                Publish(runtime, failed);
            return failed;
        }
        finally
        {
            runtime.ActionGate.Release();
        }
    }

    public async Task<InstanceRuntimeSnapshot> StopAsync(string instanceId, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var runtime = runtimes.GetOrAdd(instanceId, k => new ManagedRuntime(k));

        Task? inFlightStop = null;
        IManagedProcess? activeProcess = null;
        TaskCompletionSource? exitTcs = null;
        CancellationTokenSource? startCts = null;
        int? confirmedReopenedPid = null;
        DateTimeOffset? confirmedStartTime = null;

        lock (runtime.Sync)
        {
            if (runtime.Snapshot.State == InstanceLifecycleState.ExternalConflict)
                throw new InvalidOperationException("Não é possível parar um processo externo cuja identidade não foi confirmada.");

            if (runtime.Snapshot.State is InstanceLifecycleState.Stopped or InstanceLifecycleState.Unknown or InstanceLifecycleState.Failed)
                return runtime.Snapshot;

            if (runtime.Stopping && runtime.StopTask is not null)
                inFlightStop = runtime.StopTask;
            else
            {
                runtime.Stopping = true;
                runtime.ReconciledMonitorCts?.Cancel();
                runtime.ReconciledMonitorCts?.Dispose();
                runtime.ReconciledMonitorCts = null;
                activeProcess = runtime.Process;
                exitTcs = runtime.ExitTcs;
                startCts = runtime.StartCts;
                if (activeProcess is null && runtime.Snapshot.IsIdentityConfirmed && runtime.Snapshot.ProcessId is int pid)
                {
                    confirmedReopenedPid = pid;
                    confirmedStartTime = runtime.ConfirmedProcessStartTimeUtc ?? runtime.Snapshot.StartedAtUtc;
                }
                runtime.ReadinessCts?.Cancel();
                runtime.Snapshot = runtime.Snapshot with
                {
                    State = InstanceLifecycleState.Stopping,
                    StatusLabel = "A parar",
                    Message = "A parar a instância…"
                };
            }
        }

        if (inFlightStop is not null)
        {
            await inFlightStop.WaitAsync(token);
            return ReadSnapshot(runtime);
        }

        SnapshotChanged?.Invoke(ReadSnapshot(runtime));

        var stopWork = Task.Run(async () =>
        {
            try
            {
                startCts?.Cancel();

                if (activeProcess is not null)
                {
                    await activeProcess.TryWriteLineAsync("quit", CancellationToken.None);
                    await TrySendRconQuitAsync(instanceId, runtime.ConfiguredPort, activeProcess.ProcessId);
                    if (exitTcs is not null)
                    {
                        using var graceCts = new CancellationTokenSource(stopGracePeriod);
                        try
                        {
                            await exitTcs.Task.WaitAsync(graceCts.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            activeProcess.KillTree();
                            await exitTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        }
                    }
                }
                else if (confirmedReopenedPid is int pid)
                {
                    await TrySendRconQuitAsync(instanceId, runtime.ConfiguredPort, pid);
                    await StopConfirmedReopenedProcessAsync(runtime, instanceId, pid, confirmedStartTime);
                    Publish(runtime, new InstanceRuntimeSnapshot(
                        instanceId, InstanceLifecycleState.Stopped, "Parado", "Processo confirmado terminado.",
                        runtime.Snapshot.RunId, runtime.Snapshot.Generation, null, null, null, null, false, false, null));
                }
                else
                {
                    await runtime.ActionGate.WaitAsync(CancellationToken.None);
                    runtime.ActionGate.Release();
                }
            }
            finally
            {
                lock (runtime.Sync)
                {
                    runtime.Stopping = false;
                    runtime.StopTask = null;
                }
            }
        }, CancellationToken.None);

        lock (runtime.Sync) runtime.StopTask = stopWork;
        await stopWork.WaitAsync(token);
        return ReadSnapshot(runtime);
    }

    public async Task<InstanceRuntimeSnapshot> RestartAsync(InstanceLaunchProfile profile, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        string id = profile.Instance.Id;
        var runtime = runtimes.GetOrAdd(id, k => new ManagedRuntime(k));

        InstanceLifecycleState current;
        lock (runtime.Sync)
        {
            current = runtime.Snapshot.State;
            if (current == InstanceLifecycleState.ExternalConflict)
                throw new InvalidOperationException("Existe um conflito de processo ou porta sem identidade confirmada.");
            if (current is InstanceLifecycleState.StartRequested or InstanceLifecycleState.Stopping)
                throw new InvalidOperationException("Aguarde a conclusão da operação atual antes de reiniciar.");
        }

        if (current is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
            await StopAsync(id, token);

        return await StartAsync(profile, token);
    }

    public async Task StopAllAsync(CancellationToken token = default)
    {
        var tasks = runtimes.Keys
            .Where(id => GetSnapshot(id).State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready or InstanceLifecycleState.StartRequested)
            .Select(id => StopAsync(id, token));
        await Task.WhenAll(tasks);
    }

    public async Task<bool> HandleManagerCloseAsync(
        ManagerCloseChoice choice,
        Action<string>? markIntentionalStop = null,
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (choice == ManagerCloseChoice.Cancel)
            return false;

        if (choice == ManagerCloseChoice.StopServers)
        {
            foreach (string id in runtimes.Keys)
            {
                if (GetSnapshot(id).State is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
                    markIntentionalStop?.Invoke(id);
            }
            await StopAllAsync(token);
            return true;
        }

        // ManagerCloseChoice.KeepServersRunning: detach internal handles without killing CS2 servers or deleting run records.
        await DetachAllAsync();
        return true;
    }

    private async Task DetachAllAsync()
    {
        foreach (var rt in runtimes.Values)
        {
            IManagedProcess? proc = null;
            FileStream? lease = null;
            FileStream? instLease = null;
            lock (rt.Sync)
            {
                rt.StartCts?.Cancel();
                rt.ReadinessCts?.Cancel();
                rt.ReconciledMonitorCts?.Cancel();
                rt.ReconciledMonitorCts?.Dispose();
                rt.ReconciledMonitorCts = null;
                proc = rt.Process;
                lease = rt.RuntimeLease;
                instLease = rt.InstanceRuntimeLease;
                rt.Process = null;
                rt.RuntimeLease = null;
                rt.InstanceRuntimeLease = null;
            }
            if (proc is not null)
            {
                proc.Detach();
                await proc.DisposeAsync();
            }
            lease?.Dispose();
            instLease?.Dispose();
        }
    }

    private void OnProcessOutput(ManagedRuntime runtime, long generation, string line, bool isError)
    {
        if (line.Contains("!GetNumberOfConsoleInputEvents", StringComparison.Ordinal))
            return;

        string instanceId;
        int requestedSlots;
        bool shouldPublishReady = false;
        InstanceRuntimeSnapshot? readySnapshot = null;
        string? pendingRotationCmd = null;
        TimeSpan pendingDelay = TimeSpan.Zero;
        int portForRcon = 0;
        int? pidForRcon = null;
        string? rconPassForRcon = null;

        lock (runtime.Sync)
        {
            if (runtime.Generation != generation || runtime.Stopping) return;
            instanceId = runtime.Snapshot.InstanceId;
            requestedSlots = runtime.RequestedSlots;

            var addonMatch = AddonMountedRegex().Match(line.Trim());
            if (addonMatch.Success)
            {
                runtime.PendingAddonId = addonMatch.Groups[1].Value;
            }

            var activateMatch = HostActivateMapRegex().Match(line.Trim());
            if (activateMatch.Success)
            {
                string rawMap = activateMatch.Groups[1].Value.Trim();
                string? addonId = runtime.PendingAddonId;
                runtime.PendingAddonId = null;
                string effectiveCurrent = addonId is not null ? $"workshop:{addonId}" : rawMap;
                runtime.CurrentMap = effectiveCurrent;
                runtime.IntermissionAdvanceScheduled = false;

                if (runtime.ActiveRotation is { AutoAdvance: true, Maps.Count: > 1 } rot)
                {
                    string? next = MapRotationStore.GetNextMap(rot, effectiveCurrent);
                    if (!string.IsNullOrWhiteSpace(next))
                    {
                        pendingRotationCmd = MapCatalogService.IsValidMapIdentifier(next)
                            ? $"nextlevel \"{next}\""
                            : (MapCatalogService.IsWorkshopMapReference(next) ? "nextlevel \"\"" : null);
                        if (pendingRotationCmd is not null)
                        {
                            portForRcon = runtime.ConfiguredPort;
                            pidForRcon = runtime.Process?.ProcessId ?? runtime.Snapshot.ProcessId;
                            rconPassForRcon = runtime.ActiveRconPassword;
                        }
                    }
                }
            }
            else if (line.Contains("Going to intermission", StringComparison.OrdinalIgnoreCase) &&
                     !runtime.IntermissionAdvanceScheduled &&
                     runtime.ActiveRotation is { AutoAdvance: true, Maps.Count: > 1 } rot)
            {
                string current = runtime.CurrentMap ?? rot.InitialMap;
                string? next = MapRotationStore.GetNextMap(rot, current);
                if (MapCatalogService.TryExtractWorkshopId(next, out string wsId))
                {
                    runtime.IntermissionAdvanceScheduled = true;
                    pendingRotationCmd = $"host_workshop_map {wsId}";
                    pendingDelay = TimeSpan.FromMilliseconds(400);
                    portForRcon = runtime.ConfiguredPort;
                    pidForRcon = runtime.Process?.ProcessId ?? runtime.Snapshot.ProcessId;
                    rconPassForRcon = runtime.ActiveRconPassword;
                }
            }

            int? parsedSlots = ParseSlots(line);
            if (parsedSlots is int slots && runtime.Snapshot.State == InstanceLifecycleState.ProcessCreated)
            {
                bool mismatch = slots != requestedSlots;
                string msg = mismatch
                    ? $"Servidor pronto ({slots} vagas confirmadas; configuradas {requestedSlots})."
                    : $"Servidor pronto ({slots} vagas confirmadas).";
                runtime.ReadinessCts?.Cancel();
                readySnapshot = runtime.Snapshot with
                {
                    State = InstanceLifecycleState.Ready,
                    StatusLabel = "Servidor pronto",
                    Message = msg,
                    ConfirmedSlots = slots,
                    HasSlotMismatch = mismatch
                };
                runtime.Snapshot = readySnapshot;
                shouldPublishReady = true;
            }
        }

        OutputReceived?.Invoke(instanceId, line, isError);
        if (shouldPublishReady && readySnapshot is not null)
            SnapshotChanged?.Invoke(readySnapshot);
        if (pendingRotationCmd is not null)
            _ = SendRotationRconAsync(runtime, instanceId, generation, portForRcon, pidForRcon, rconPassForRcon, pendingRotationCmd, pendingDelay);
    }

    private async Task SendRotationRconAsync(
        ManagedRuntime runtime,
        string instanceId,
        long expectedGeneration,
        int port,
        int? expectedProcessId,
        string? cachedPassword,
        string command,
        TimeSpan delay = default)
    {
        if (port <= 0 || disposed) return;
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay);

            if (disposed) return;
            lock (runtime.Sync)
            {
                if (runtime.Generation != expectedGeneration || runtime.Stopping)
                    return;
            }

            string? password = cachedPassword;
            if (string.IsNullOrEmpty(password))
            {
                var installation = resolveInstallation();
                if (installation is null) return;
                password = await ServerConfigGenerator.GetOrCreateRconPasswordAsync(installation.Root, instanceId);
            }

            await rconClient.ExecuteAsync("127.0.0.1", port, password, command, TimeSpan.FromSeconds(3), expectedProcessId);
        }
        catch { }
    }

    private async Task MonitorReadinessTimeoutAsync(ManagedRuntime runtime, long generation, CancellationToken token)
    {
        try
        {
            await Task.Delay(readinessTimeout, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        IManagedProcess? toKill = null;
        InstanceRuntimeSnapshot? timeoutSnap = null;
        string instanceId = "";

        lock (runtime.Sync)
        {
            if (runtime.Generation != generation || runtime.Stopping || runtime.Snapshot.State != InstanceLifecycleState.ProcessCreated)
                return;

            runtime.TimedOut = true;
            instanceId = runtime.Snapshot.InstanceId;
            toKill = runtime.Process;
            string msg = $"Tempo limite esgotado ({readinessTimeout.TotalSeconds:0}s) à espera de prontidão do servidor.";
            timeoutSnap = runtime.Snapshot with
            {
                State = InstanceLifecycleState.Failed,
                StatusLabel = "Falha",
                Message = msg,
                ErrorMessage = msg
            };
            runtime.Snapshot = timeoutSnap;
        }

        if (timeoutSnap is not null)
        {
            OutputReceived?.Invoke(instanceId, timeoutSnap.Message, true);
            SnapshotChanged?.Invoke(timeoutSnap);
        }
        toKill?.KillTree();
    }

    private void OnProcessExited(ManagedRuntime runtime, long generation, string installationRoot, int? exitCode)
    {
        IManagedProcess? procToDispose = null;
        FileStream? leaseToDispose = null;
        FileStream? instLeaseToDispose = null;
        TaskCompletionSource? exitTcs = null;
        InstanceRuntimeSnapshot? finalSnap = null;
        string instanceId;

        lock (runtime.Sync)
        {
            if (runtime.Generation != generation) return;
            instanceId = runtime.Snapshot.InstanceId;
            procToDispose = runtime.Process;
            leaseToDispose = runtime.RuntimeLease;
            instLeaseToDispose = runtime.InstanceRuntimeLease;
            exitTcs = runtime.ExitTcs;
            runtime.Process = null;
            runtime.RuntimeLease = null;
            runtime.InstanceRuntimeLease = null;
            runtime.ReadinessCts?.Cancel();
            runtime.ReadinessCts?.Dispose();
            runtime.ReadinessCts = null;

            if (runtime.TimedOut)
            {
                // Preserve timeout failure message already published.
                finalSnap = runtime.Snapshot with { ProcessId = null };
            }
            else if (runtime.Stopping)
            {
                finalSnap = new InstanceRuntimeSnapshot(
                    instanceId, InstanceLifecycleState.Stopped, "Parado", "Instância parada com êxito.",
                    runtime.Snapshot.RunId, generation, null, null, null, null, false, false, null);
            }
            else if (runtime.Snapshot.State == InstanceLifecycleState.ProcessCreated)
            {
                string msg = $"Saída precoce antes de o servidor ficar pronto (código {exitCode?.ToString() ?? "desconhecido"}).";
                finalSnap = new InstanceRuntimeSnapshot(
                    instanceId, InstanceLifecycleState.Failed, "Falha", msg,
                    runtime.Snapshot.RunId, generation, null, null, null, null, false, false, msg);
            }
            else
            {
                string msg = $"Processo encerrado inesperadamente (código {exitCode?.ToString() ?? "desconhecido"}).";
                finalSnap = new InstanceRuntimeSnapshot(
                    instanceId, InstanceLifecycleState.Failed, "Falha", msg,
                    runtime.Snapshot.RunId, generation, null, null, null, null, false, false, msg);
            }

            runtime.Snapshot = finalSnap;
        }

        TryDeleteFile(GetRunRecordPath(installationRoot, instanceId));
        leaseToDispose?.Dispose();
        instLeaseToDispose?.Dispose();
        if (procToDispose is not null) _ = procToDispose.DisposeAsync();
        exitTcs?.TrySetResult();
        SnapshotChanged?.Invoke(finalSnap);
    }

    private async Task StopConfirmedReopenedProcessAsync(ManagedRuntime runtime, string instanceId, int pid, DateTimeOffset? expectedStart)
    {
        var installation = resolveInstallation();
        if (installation is null) return;
        string expectedExe = Path.GetFullPath(installation.Executable);
        var info = processInspector.TryGetProcess(pid);
        if (info is null || info.ExecutablePath is null
            || !string.Equals(Path.GetFullPath(info.ExecutablePath), expectedExe, StringComparison.OrdinalIgnoreCase))
            return;

        if (expectedStart.HasValue && Math.Abs((info.StartTimeUtc - expectedStart.Value).TotalSeconds) > 2.0)
            return;

        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            if (!proc.HasExited)
            {
                using var waitCts = new CancellationTokenSource(stopGracePeriod);
                try
                {
                    await proc.WaitForExitAsync(waitCts.Token);
                }
                catch (OperationCanceledException)
                {
                    if (!proc.HasExited)
                        proc.Kill(entireProcessTree: true);
                    using var killWait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await proc.WaitForExitAsync(killWait.Token);
                }
            }
        }
        catch { }

        FileStream? lease = null;
        FileStream? instLease = null;
        lock (runtime.Sync)
        {
            lease = runtime.RuntimeLease;
            instLease = runtime.InstanceRuntimeLease;
            runtime.RuntimeLease = null;
            runtime.InstanceRuntimeLease = null;
            runtime.ConfirmedProcessStartTimeUtc = null;
        }
        lease?.Dispose();
        instLease?.Dispose();
        TryDeleteFile(GetRunRecordPath(installation.Root, instanceId));
    }

    private async Task MonitorReconciledProcessExitAsync(
        ManagedRuntime runtime,
        string instanceId,
        long expectedGeneration,
        int pid,
        DateTimeOffset expectedStartTimeUtc,
        string installationRoot,
        string expectedExe,
        CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(reconciledPollInterval);
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (disposed) return;

                var info = processInspector.TryGetProcess(pid);
                bool stillAlive = info is not null
                    && info.ExecutablePath is not null
                    && string.Equals(Path.GetFullPath(info.ExecutablePath), expectedExe, StringComparison.OrdinalIgnoreCase)
                    && Math.Abs((info.StartTimeUtc - expectedStartTimeUtc).TotalSeconds) <= 2.0;

                if (stillAlive) continue;

                FileStream? lease = null;
                FileStream? instLease = null;
                InstanceRuntimeSnapshot? failedSnap = null;
                lock (runtime.Sync)
                {
                    if (disposed || runtime.Stopping || runtime.Generation != expectedGeneration || runtime.Process is not null)
                        return;

                    lease = runtime.RuntimeLease;
                    instLease = runtime.InstanceRuntimeLease;
                    runtime.RuntimeLease = null;
                    runtime.InstanceRuntimeLease = null;
                    runtime.ConfirmedProcessStartTimeUtc = null;
                    runtime.ReconciledMonitorCts = null;

                    string msg = $"Processo reconciliado (PID {pid}) encerrou inesperadamente.";
                    failedSnap = new InstanceRuntimeSnapshot(
                        instanceId,
                        InstanceLifecycleState.Failed,
                        "Falha",
                        msg,
                        runtime.Snapshot.RunId,
                        expectedGeneration,
                        null,
                        null,
                        null,
                        null,
                        false,
                        false,
                        msg);
                    runtime.Snapshot = failedSnap;
                }

                lease?.Dispose();
                instLease?.Dispose();
                TryDeleteFile(GetRunRecordPath(installationRoot, instanceId));
                SnapshotChanged?.Invoke(failedSnap);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch
        {
        }
    }

    private async Task TrySendRconQuitAsync(string instanceId, int port, int? expectedProcessId)
    {
        if (port <= 0) return;
        var installation = resolveInstallation();
        if (installation is null) return;
        try
        {
            string rconPassword = await ServerConfigGenerator.GetOrCreateRconPasswordAsync(installation.Root, instanceId);
            await rconClient.ExecuteAsync("127.0.0.1", port, rconPassword, "quit", TimeSpan.FromSeconds(2), expectedProcessId);
        }
        catch { }
    }

    private static int? ParseSlots(string line)
    {
        var started = ServerStartedRegex().Match(line);
        if (started.Success && int.TryParse(started.Groups[1].Value, out int s1)) return s1;
        var status = StatusPlayersRegex().Match(line);
        if (status.Success && int.TryParse(status.Groups[1].Value, out int s2)) return s2;
        return null;
    }

    private static string GetRunRecordPath(string installationRoot, string instanceId) =>
        Path.Combine(installationRoot, "runtime-runs", $"{instanceId}.json");

    private static async Task WriteRunRecordAsync(string path, PersistedRunRecord record, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(record), token);
        File.Move(tmp, path, true);
    }

    private static async Task<PersistedRunRecord?> TryReadRunRecordAsync(string path, CancellationToken token)
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize<PersistedRunRecord>(await File.ReadAllTextAsync(path, token));
        }
        catch { return null; }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        await DetachAllAsync();
        foreach (var rt in runtimes.Values)
            rt.ActionGate.Dispose();
    }
}
