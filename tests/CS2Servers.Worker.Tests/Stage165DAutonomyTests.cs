using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Operations;
using CS2Servers.Worker.Ipc;

namespace CS2Servers.Worker.Tests;

public sealed class Stage165DAutonomyTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage165d-autonomy-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => utcNow;
        public void Advance(TimeSpan delta) => utcNow = utcNow.Add(delta);
    }

    private sealed class FakeManagedProcess(int pid, DateTimeOffset startTime) : IManagedProcess
    {
        private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId => pid;
        public DateTimeOffset StartTimeUtc => startTime;
        public bool HasExited { get; private set; }
        public int? ExitCode { get; private set; }
        public event Action<string, bool>? OutputLineReceived;
        public event Action<int?>? Exited;
        public void EmitReady() => OutputLineReceived?.Invoke("10 player server started", false);
        public Task<bool> TryWriteLineAsync(string line, CancellationToken token = default)
        {
            if (line == "quit") CompleteExit(0);
            return Task.FromResult(true);
        }
        public void KillTree() => CompleteExit(-1);
        private void CompleteExit(int? code)
        {
            if (HasExited) return;
            HasExited = true;
            ExitCode = code;
            exitTcs.TrySetResult();
            Exited?.Invoke(code);
        }
        public Task WaitForExitAsync(CancellationToken token = default) => exitTcs.Task.WaitAsync(token);
        public ProcessResourceMetrics? TryReadMetrics() => new(TimeSpan.FromSeconds(1), 35L * 1024 * 1024, 42L * 1024 * 1024);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher : IManagedProcessLauncher
    {
        private int nextPid = 53000;
        public List<string> LaunchedConfigs { get; } = [];
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            int idx = arguments.ToList().IndexOf("+servercfgfile");
            if (idx >= 0 && idx + 1 < arguments.Count)
                LaunchedConfigs.Add(arguments[idx + 1]);
            var proc = new FakeManagedProcess(Interlocked.Increment(ref nextPid), DateTimeOffset.UtcNow);
            _ = Task.Run(async () => { await Task.Delay(25); proc.EmitReady(); });
            return proc;
        }
    }

    private sealed class FakePortProbe(Func<int, bool>? check = null) : IPortProbe
    {
        public bool IsPortInUse(int port) => check?.Invoke(port) ?? false;
    }

    private sealed class FakeProcessInspector(Func<int, ProcessIdentityInfo?>? byPid = null) : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => byPid?.Invoke(pid);
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public List<(string Exe, string[] Args)> Invocations { get; } = [];
        public bool TaskRegistered { get; set; }

        public Task<int> RunAsync(string fileName, string workingDirectory, IReadOnlyList<string> arguments, Action<string> onOutput, CancellationToken token)
        {
            var args = arguments.ToArray();
            Invocations.Add((fileName, args));

            if (args.Contains("add"))
            {
                TaskRegistered = true;
                onOutput("A operação foi concluída com êxito.");
                return Task.FromResult(0);
            }
            if (args.Contains("query"))
            {
                onOutput(TaskRegistered ? "CS2ServersV2_UnitTest_TempTask REG_SZ ..." : "ERRO: Não encontrado.");
                return Task.FromResult(TaskRegistered ? 0 : 1);
            }
            if (args.Contains("delete"))
            {
                bool existed = TaskRegistered;
                TaskRegistered = false;
                return Task.FromResult(existed ? 0 : 1);
            }
            return Task.FromResult(0);
        }
    }

    private async Task<(string ProfDir, Installation Install)> SeedProfileAsync(string name)
    {
        string profDir = Path.Combine(root, "prof-" + name);
        string instRoot = Path.Combine(root, "inst-" + name);
        Directory.CreateDirectory(profDir);
        Directory.CreateDirectory(instRoot);

        var inst = new Installation(instRoot, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        inst.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        File.WriteAllBytes(inst.Executable, [1, 2, 3]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.ManifestPath)!);
        File.WriteAllText(inst.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"27459479\"\n}");
        File.WriteAllText(inst.OperationPath, "Concluída — Autonomy Lab.");
        await InstallationPathConfig.SaveSelectedRootAsync(instRoot, profDir);

        var ps = new ProfileStore(profDir);
        var snap = await ps.ReadAsync();
        var i1 = ProfileStore.NewInstance();
        i1["id"] = "lab-01";
        i1["name"] = "Lab 01";
        i1["config"]!["port"] = 27115;
        var i2 = ProfileStore.NewInstance();
        i2["id"] = "lab-02";
        i2["name"] = "Lab 02";
        i2["config"]!["port"] = 27125;
        ProfileStore.Entries(snap).Add(i1);
        ProfileStore.Entries(snap).Add(i2);
        await ps.SaveAsync(snap, snap.Document);
        return (profDir, inst);
    }

    [Fact]
    public async Task OperationalIntentStore_HandlesAllSixStates_AndRecoversFromBakCorruption()
    {
        string profDir = Path.Combine(root, "intents-all");
        var store = new OperationalIntentStore(profDir);

        await store.SetIntentAsync("srv-1", ServerOperationalIntent.TemporarilySuspended, "Suspenso");
        await store.SetIntentAsync("srv-1", ServerOperationalIntent.InMaintenance, "Manutenção", authorizedForRestoreOverride: true);
        await store.SetIntentAsync("srv-1", ServerOperationalIntent.RecoveryBlocked, "Circuit breaker", authorizedForRestoreOverride: false);
        await store.SetIntentAsync("srv-1", ServerOperationalIntent.Failed, "Erro de arranque", authorizedForRestoreOverride: true);
        await store.SetIntentAsync("srv-1", ServerOperationalIntent.ManuallyStopped, "Paragem manual");
        await store.SetIntentAsync("srv-1", ServerOperationalIntent.ShouldRun, "Autorizado pelo utilizador", 4321, Guid.NewGuid(), authorizedForRestoreOverride: true);

        // Second save ensures .bak is written, then corrupt primary JSON to verify .bak recovery
        await store.SetIntentAsync("srv-2", ServerOperationalIntent.ManuallyStopped, "Manual");
        await File.WriteAllTextAsync(store.StorePath, "{corrupt json!!!");

        var recovered = await store.LoadAsync();
        Assert.True(recovered.Intents.TryGetValue("srv-1", out var r1));
        Assert.Equal(ServerOperationalIntent.ShouldRun, r1.Intent);
        Assert.True(r1.AuthorizedForRestore);
    }

    [Fact]
    public async Task WorkerWatchdogSupervisor_Backoff_CircuitBreaker_CleanExit_AndHealthyReset()
    {
        string profDir = Path.Combine(root, "watchdog");
        var settingsStore = new AutonomousSettingsStore(profDir);
        await settingsStore.SaveAsync(AutonomousSettingsStore.CreateDefaults() with
        {
            MaxWorkerRestartAttempts = 4,
            WorkerFailureWindowMinutes = 30,
            RecoverWorkerAfterFailure = true
        });

        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);

        // 1. Clean exit 0 -> never restarts
        int runsClean = 0;
        var supClean = new WorkerWatchdogSupervisor(profDir, _ => { runsClean++; return Task.FromResult(0); }, (_, _) => Task.CompletedTask, clock);
        Assert.Equal(0, await supClean.RunAsync());
        Assert.Equal(1, runsClean);

        // 2. Lock conflict exit 2 -> never restarts
        int runsLock = 0;
        var supLock = new WorkerWatchdogSupervisor(profDir, _ => { runsLock++; return Task.FromResult(2); }, (_, _) => Task.CompletedTask, clock);
        Assert.Equal(2, await supLock.RunAsync());
        Assert.Equal(1, runsLock);

        // 3. Repeated crashes -> exponential backoff (2s, 5s, 15s) then circuit breaker at attempt #4
        int crashCount = 0;
        var supCrash = new WorkerWatchdogSupervisor(
            profDir,
            _ => { crashCount++; clock.Advance(TimeSpan.FromSeconds(5)); return Task.FromResult(1); },
            (_, _) => Task.CompletedTask,
            clock);
        int exitCircuit = await supCrash.RunAsync();
        Assert.Equal(3, exitCircuit);
        Assert.Equal(4, crashCount);
        Assert.Equal([TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)], supCrash.RecordedDelays);

        var recDoc = await settingsStore.LoadRecoveryAsync();
        Assert.True(recDoc.IsCircuitBroken);
        Assert.Equal(4, recDoc.ConsecutiveFailures);

        // 4. Healthy run >= 5 min resets prior failure streak
        await settingsStore.SaveRecoveryAsync(new WorkerRecoveryRecord(3, [clock.GetUtcNow().AddMinutes(-1)], false, "Prev", null));
        int healthyRuns = 0;
        var supHealthy = new WorkerWatchdogSupervisor(
            profDir,
            _ =>
            {
                healthyRuns++;
                if (healthyRuns == 1)
                {
                    clock.Advance(TimeSpan.FromMinutes(6));
                    return Task.FromResult(1);
                }
                return Task.FromResult(0);
            },
            (_, _) => Task.CompletedTask,
            clock);
        Assert.Equal(0, await supHealthy.RunAsync());
        Assert.Equal(2, healthyRuns);
    }

    [Fact]
    public async Task WorkerRestart_ReconcilesLiveProcessWithoutDuplicate_AndPreservesManuallyStopped()
    {
        var (profDir, inst) = await SeedProfileAsync("reconcile-restart");
        int fakeAlivePid = 62991;
        DateTimeOffset startTs = DateTimeOffset.UtcNow.AddMinutes(-3);
        string runDir = Path.Combine(inst.Root, "runtime-runs");
        Directory.CreateDirectory(runDir);
        string runRecord = JsonSerializer.Serialize(
            new PersistedRunRecord("lab-01", Guid.NewGuid(), fakeAlivePid, startTs, inst.Executable, 27115, startTs));
        await File.WriteAllTextAsync(Path.Combine(runDir, "lab-01.json"), runRecord);

        var intents = new OperationalIntentStore(profDir);
        await intents.SetIntentAsync("lab-01", ServerOperationalIntent.ShouldRun, "Ativo antes do reinício", fakeAlivePid, authorizedForRestoreOverride: true);
        await intents.SetIntentAsync("lab-02", ServerOperationalIntent.ManuallyStopped, "Parado pelo administrador", authorizedForRestoreOverride: false);

        var launcher = new FakeLauncher();
        await using var engine = new WorkerRuntimeEngine(
            profDir,
            launcher,
            new FakePortProbe(p => p == 27115),
            new FakeProcessInspector(pid => pid == fakeAlivePid ? new ProcessIdentityInfo(fakeAlivePid, startTs, inst.Executable) : null));
        await engine.StartAsync();

        // Zero new Launch calls for both already-running lab-01 and ManuallyStopped lab-02!
        Assert.Empty(launcher.LaunchedConfigs);
        Assert.Equal(fakeAlivePid, engine.Lifecycle!.GetSnapshot("lab-01").ProcessId);
        Assert.Equal(InstanceLifecycleState.Stopped, engine.Lifecycle.GetSnapshot("lab-02").State);

        // Shutting down Worker with stopManagedServers=false preserves intent & running CS2 process
        await engine.DisposeAsync(stopManagedServers: false);
        var postDoc = await intents.LoadAsync();
        Assert.Equal(ServerOperationalIntent.ShouldRun, postDoc.Intents["lab-01"].Intent);
        Assert.Equal(ServerOperationalIntent.ManuallyStopped, postDoc.Intents["lab-02"].Intent);
    }

    [Fact]
    public async Task HeadlessWorker_ExecutesAutomation_UpdateCheck_AndBackupWithoutDesktop()
    {
        var (profDir, _) = await SeedProfileAsync("headless");

        await using var engine = new WorkerRuntimeEngine(
            profDir,
            new FakeLauncher(),
            new FakePortProbe(),
            new FakeProcessInspector());
        await engine.StartAsync();
        await using var ipc = new NamedPipeIpcServer(engine);
        ipc.Start();

        await using var client = new WorkerIpcClient(profDir);

        // 1. Add and run a scheduled automation task completely headless via Worker IPC
        var taskDef = new AutomationTaskDefinition(
            "auto-logs",
            "Limpeza de logs Lab",
            AutomationKind.CleanOldLogs,
            true,
            ScheduleMode.Interval,
            null,
            [],
            15,
            AutomationTargetScope.SharedBase,
            [],
            MissedTaskPolicy.Ignore,
            false,
            0,
            false,
            null,
            null,
            null,
            null,
            null);

        var upsertResp = await client.SendAsync<GenericActionResponse>(
            IpcCommands.AutomationAction,
            new GenericActionRequest("Upsert", null, JsonSerializer.Serialize(taskDef, JsonOptions)));
        Assert.True(upsertResp.Succeeded);

        var runResp = await client.SendAsync<GenericActionResponse>(
            IpcCommands.AutomationAction,
            new GenericActionRequest("RunNow", "auto-logs", null));
        Assert.True(runResp.Succeeded);

        // 2. Execute backup headless through IPC & verify it is stored in catalog
        var backupReq = new CreateBackupRequest(
            "Headless Lab Backup",
            "Teste 16.5D",
            BackupMode.Full,
            BackupComponents.Instances | BackupComponents.Automations,
            BackupPortabilityMode.LocalProtected);
        var bkResp = await client.SendAsync<GenericActionResponse>(
            IpcCommands.BackupAction,
            new GenericActionRequest("Create", null, JsonSerializer.Serialize(backupReq, JsonOptions)),
            IpcProtocol.LongOperationTimeoutMs);
        Assert.True(bkResp.Succeeded);

        var listResp = await client.SendAsync<GenericActionResponse>(IpcCommands.GetBackups);
        Assert.True(listResp.Succeeded);
        Assert.Contains("Headless Lab Backup", listResp.DataJson);
    }

    [Fact]
    public async Task WindowsAutostartManager_CreatesQueriesAndDeletesLogonLimitedTask()
    {
        if (!OperatingSystem.IsWindows()) return;

        string profDir = Path.Combine(root, "autostart-prof");
        Directory.CreateDirectory(profDir);
        string fakeWorkerExe = Path.Combine(root, "CS2Servers.Worker.exe");
        await File.WriteAllBytesAsync(fakeWorkerExe, [1, 2]);

        var runner = new FakeRunner();
        var mgr = new WindowsAutostartManager(runner);
        const string tempTask = "CS2ServersV2_UnitTest_TempTask";

        var disabledBefore = await mgr.GetStatusAsync(tempTask);
        Assert.False(disabledBefore.IsEnabled);

        var enabled = await mgr.EnableAsync(fakeWorkerExe, profDir, tempTask);
        Assert.True(enabled.IsEnabled);
        Assert.Equal(tempTask, enabled.TaskOrEntryName);
        Assert.Contains(runner.Invocations, i => i.Exe == "reg.exe" && i.Args.Contains("add") && i.Args.Contains(WindowsAutostartManager.RunRegistryKeyPath));
        Assert.Contains(runner.Invocations, i => i.Args.Any(a => a.Contains("--watchdog") && a.Contains("--data-dir")));

        var queried = await mgr.GetStatusAsync(tempTask);
        Assert.True(queried.IsEnabled);

        var disabledAfter = await mgr.DisableAsync(tempTask);
        Assert.False(disabledAfter.IsEnabled);
        Assert.False((await mgr.GetStatusAsync(tempTask)).IsEnabled);
    }

    [Fact]
    public async Task ReconciledProcessCrash_TransitionsToFailed_AndTriggersHeadlessAutoRecovery()
    {
        var (profDir, inst) = await SeedProfileAsync("reconcile-crash-rec");
        int fakeAlivePid = 63111;
        bool simulateAlive = true;
        DateTimeOffset startTs = DateTimeOffset.UtcNow.AddMinutes(-3);
        string runDir = Path.Combine(inst.Root, "runtime-runs");
        Directory.CreateDirectory(runDir);
        string runRecord = JsonSerializer.Serialize(
            new PersistedRunRecord("lab-01", Guid.NewGuid(), fakeAlivePid, startTs, inst.Executable, 27115, startTs));
        await File.WriteAllTextAsync(Path.Combine(runDir, "lab-01.json"), runRecord);

        var intents = new OperationalIntentStore(profDir);
        await intents.SetIntentAsync("lab-01", ServerOperationalIntent.ShouldRun, "Ativo antes do reinício", fakeAlivePid, authorizedForRestoreOverride: true);

        var launcher = new FakeLauncher();
        await using var engine = new WorkerRuntimeEngine(
            profDir,
            launcher,
            new FakePortProbe(p => simulateAlive && p == 27115),
            new FakeProcessInspector(pid => simulateAlive && pid == fakeAlivePid ? new ProcessIdentityInfo(fakeAlivePid, startTs, inst.Executable) : null));
        await engine.StartAsync();

        await engine.Scheduler!.SetRecoveryPolicyAsync(new AutoRecoveryPolicy("lab-01", true, 1, 3, 15, true, false));
        Assert.Equal(fakeAlivePid, engine.Lifecycle!.GetSnapshot("lab-01").ProcessId);
        Assert.Empty(launcher.LaunchedConfigs);

        // Crash reconciled process externally -> monitor detects exit -> AutoRecovery launches recovery process headless!
        simulateAlive = false;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(8);
        while (DateTimeOffset.UtcNow < deadline && launcher.LaunchedConfigs.Count == 0)
            await Task.Delay(100);

        Assert.Single(launcher.LaunchedConfigs);
        Assert.NotEqual(fakeAlivePid, engine.Lifecycle.GetSnapshot("lab-01").ProcessId);
    }
}
