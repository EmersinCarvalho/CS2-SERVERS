using System.Text.Json;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Governance;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;

namespace CS2Servers.Worker.Tests;

public sealed class OperationProfilesWorkerTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "op-profiles-worker-" + Guid.NewGuid().ToString("N"));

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
        public ProcessResourceMetrics? TryReadMetrics() => new(TimeSpan.FromSeconds(1), 40L * 1024 * 1024, 50L * 1024 * 1024);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher : IManagedProcessLauncher
    {
        private int nextPid = 61000;
        public List<string> LaunchedConfigs { get; } = [];
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            int idx = arguments.ToList().IndexOf("+servercfgfile");
            if (idx >= 0 && idx + 1 < arguments.Count)
                LaunchedConfigs.Add(arguments[idx + 1]);
            var proc = new FakeManagedProcess(Interlocked.Increment(ref nextPid), DateTimeOffset.UtcNow);
            _ = Task.Run(async () => { await Task.Delay(20); proc.EmitReady(); });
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

    private sealed class FakeAutostartRunner : IProcessRunner
    {
        public bool Enabled { get; set; }
        public List<string[]> Calls { get; } = [];
        public Task<int> RunAsync(string fileName, string workingDirectory, IReadOnlyList<string> arguments, Action<string> onOutput, CancellationToken token)
        {
            var args = arguments.ToArray();
            Calls.Add(args);
            if (args.Contains("add")) { Enabled = true; return Task.FromResult(0); }
            if (args.Contains("delete")) { Enabled = false; return Task.FromResult(0); }
            if (args.Contains("query")) return Task.FromResult(Enabled ? 0 : 1);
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
    public async Task ManualProfile_DoesNotAutoStart_EvenWhenInstanceMarkedOrIntentShouldRun()
    {
        var (profDir, _) = await SeedProfileAsync("manual-no-autostart");
        var intents = new OperationalIntentStore(profDir);
        await intents.SetIntentAsync("lab-01", ServerOperationalIntent.ShouldRun, "Anterior", authorizedForRestoreOverride: true);

        // Seed explicit Manual choice with AutoStartWithManager=true -> Manual must still NOT auto-start
        string govJson = """
        {
          "SchemaVersion": 2,
          "SelectedProfile": "Manual",
          "HasExplicitProfileChoice": true,
          "InstancePolicies": [
            { "InstanceId": "lab-01", "AutoStartWithManager": true, "NotifyOnFailure": true }
          ],
          "ExternalAlerts": {}
        }
        """;
        await File.WriteAllTextAsync(Path.Combine(profDir, "governance-settings.json"), govJson);

        var launcher = new FakeLauncher();
        await using var engine = new WorkerRuntimeEngine(profDir, launcher, new FakePortProbe(), new FakeProcessInspector(), timeProvider: new MutableTimeProvider(DateTimeOffset.UtcNow), customAutostartRunner: new FakeAutostartRunner());
        await engine.StartAsync();

        Assert.Equal(AutonomousOperationProfile.Manual, engine.Governance!.GetActiveProfile());
        Assert.Empty(launcher.LaunchedConfigs);
    }

    [Fact]
    public async Task AssistedProfile_AutoStartsSelectedInstance_HoldsUpdateForConfirmation_AndPersistsAcrossReopen()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 20, 3, 30, 0, TimeSpan.Zero));
        var (profDir, inst) = await SeedProfileAsync("assisted-flow");
        var autostartRunner = new FakeAutostartRunner();

        // Configure Assisted (Semiautomático) with lab-01 AutoStart=true, lab-02 AutoStart=false + Windows autostart
        {
            var launcher1 = new FakeLauncher();
            await using var engine1 = new WorkerRuntimeEngine(profDir, launcher1, new FakePortProbe(), new FakeProcessInspector(), timeProvider: clock, customAutostartRunner: autostartRunner);
            await engine1.StartAsync();
            await engine1.Governance!.ApplyProfileAsync(new ApplyAutonomousProfileRequest(
                AutonomousOperationProfile.Assisted,
                Confirmed: true,
                Reason: "Teste Semiautomático",
                ApplyWindowsAutostart: true,
                InstancePolicies:
                [
                    new InstanceOperationPolicyDto("lab-01", AutoStartWithManager: true),
                    new InstanceOperationPolicyDto("lab-02", AutoStartWithManager: false)
                ]));
            Assert.True(autostartRunner.Enabled);

            // Pause state persists across reopen
            await engine1.SetAutomationPauseAsync(true, "Manutenção manual");
            await engine1.DisposeAsync(stopManagedServers: true);
        }

        // Reopen paused -> neither instance starts automatically
        {
            var launcherPaused = new FakeLauncher();
            await using var enginePaused = new WorkerRuntimeEngine(profDir, launcherPaused, new FakePortProbe(), new FakeProcessInspector(), timeProvider: clock, customAutostartRunner: autostartRunner);
            await enginePaused.StartAsync();
            Assert.True(enginePaused.Governance!.IsAutomationPaused());
            Assert.Equal(AutonomousOperationProfile.Assisted, enginePaused.Governance.GetActiveProfile());
            Assert.Empty(launcherPaused.LaunchedConfigs);

            // Resume pause and reopen again -> only lab-01 auto-starts!
            await enginePaused.SetAutomationPauseAsync(false);
            await enginePaused.DisposeAsync(stopManagedServers: true);
        }

        {
            var launcher2 = new FakeLauncher();
            await using var engine2 = new WorkerRuntimeEngine(profDir, launcher2, new FakePortProbe(), new FakeProcessInspector(), timeProvider: clock, customAutostartRunner: autostartRunner);
            await engine2.StartAsync();
            Assert.Single(launcher2.LaunchedConfigs);
            Assert.Contains("lab-01", launcher2.LaunchedConfigs[0]);

            // Enqueue automatic update -> in Semiautomático it waits for confirmation!
            int applied = 0;
            engine2.Maintenance!.RegisterHandler(MaintenanceOperationKind.PluginUpdate, (_, _, _) =>
            {
                applied++;
                return Task.FromResult(new MaintenanceHandlerResult(true, "Plugin atualizado"));
            });
            var op = await engine2.Maintenance.EnqueueAsync(new MaintenanceOperationRequest(
                MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Automatic, "Atualizar plugin", inst.BaseDirectory, ["lab-01"]));
            await engine2.Maintenance.ProcessPendingAsync();
            Assert.Equal(0, applied);
            Assert.Equal(MaintenanceOperationState.WaitingForMaintenance, engine2.Maintenance.GetSnapshot().Queue.First(q => q.Id == op.Id).State);

            // Confirm pending operation -> runs immediately!
            var confirmResp = await engine2.ConfirmPendingMaintenanceAsync(op.Id);
            Assert.True(confirmResp.Succeeded);
            Assert.Equal(1, applied);
            await engine2.DisposeAsync(stopManagedServers: true);
        }
    }

    [Fact]
    public async Task AutomaticProfile_ReconcilesOwnProcess_RefusesForeignProcess_AndCoordinatesConcurrentManualAction()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero));
        var (profDir, inst) = await SeedProfileAsync("auto-concurrency");

        int ownPid = 62100;
        DateTimeOffset startTs = clock.GetUtcNow().AddMinutes(-5);
        string runDir = Path.Combine(inst.Root, "runtime-runs");
        Directory.CreateDirectory(runDir);
        await File.WriteAllTextAsync(Path.Combine(runDir, "lab-01.json"),
            JsonSerializer.Serialize(new PersistedRunRecord("lab-01", Guid.NewGuid(), ownPid, startTs, inst.Executable, 27115, startTs)));

        var launcher = new FakeLauncher();
        // Port 27125 is held by a foreign process with unknown identity -> must become ExternalConflict, NOT adopted or killed
        await using var engine = new WorkerRuntimeEngine(
            profDir,
            launcher,
            new FakePortProbe(p => p is 27115 or 27125),
            new FakeProcessInspector(pid => pid == ownPid ? new ProcessIdentityInfo(ownPid, startTs, inst.Executable) : null),
            timeProvider: clock,
            customAutostartRunner: new FakeAutostartRunner());
        await engine.StartAsync();

        await engine.Governance!.ApplyProfileAsync(new ApplyAutonomousProfileRequest(
            AutonomousOperationProfile.ConservativeAutonomous,
            Confirmed: true,
            InstancePolicies:
            [
                new InstanceOperationPolicyDto("lab-01", AutoStartWithManager: true),
                new InstanceOperationPolicyDto("lab-02", AutoStartWithManager: true)
            ]));

        Assert.Equal(ownPid, engine.Lifecycle!.GetSnapshot("lab-01").ProcessId);
        Assert.Equal(InstanceLifecycleState.ExternalConflict, engine.Lifecycle.GetSnapshot("lab-02").State);
        Assert.Empty(launcher.LaunchedConfigs);
        await engine.DisposeAsync(stopManagedServers: true);

        // Concurrent request test on clean base: while exclusive SteamCMD/CS2 base update lease is active,
        // manual InstanceStart on same base MUST be blocked/deferred without overwriting files or spawning duplicate process!
        var (profDir2, inst2) = await SeedProfileAsync("auto-concurrency-lease");
        var launcher2 = new FakeLauncher();
        await using var engine2 = new WorkerRuntimeEngine(
            profDir2,
            launcher2,
            new FakePortProbe(),
            new FakeProcessInspector(),
            timeProvider: clock,
            customAutostartRunner: new FakeAutostartRunner());
        await engine2.StartAsync();

        var insideUpdateTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpdateTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var updateTask = engine2.Maintenance!.ExecuteCoordinatedActionAsync<bool>(
            new MaintenanceOperationRequest(
                MaintenanceOperationKind.Cs2BaseUpdate,
                MaintenanceOperationOrigin.Manual,
                "SteamCMD em curso",
                inst2.BaseDirectory,
                ["lab-01"],
                ForceAuthorization: true),
            async (_, _, _) =>
            {
                insideUpdateTcs.TrySetResult();
                await releaseUpdateTcs.Task;
                return (true, new MaintenanceHandlerResult(true, "Base atualizada"));
            });

        await insideUpdateTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAnyAsync<Exception>(() => engine2.StartInstanceAsync("lab-02", "Arranque concorrente durante SteamCMD"));
        Assert.Empty(launcher2.LaunchedConfigs);

        releaseUpdateTcs.TrySetResult();
        await updateTask;

        await engine2.DisposeAsync(stopManagedServers: true);
    }
}
