using System.Diagnostics;
using System.IO;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class Stage163MaintenanceFoundationTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage163a-lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            // Delete junctions first before recursive delete so real target isn't traversed unnecessarily
            foreach (string sub in Directory.GetDirectories(root, "*", SearchOption.TopDirectoryOnly))
            {
                var di = new DirectoryInfo(sub);
                if (di.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    try { di.Delete(false); } catch { }
            }
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class TestTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private readonly object sync = new();
        private DateTimeOffset utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() { lock (sync) return utcNow; }
        public void Advance(TimeSpan delta) { lock (sync) utcNow = utcNow.Add(delta); }
    }

    private sealed class FakeManagedProcess(int pid) : IManagedProcess
    {
        private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId => pid;
        public DateTimeOffset StartTimeUtc { get; } = DateTimeOffset.UtcNow;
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
        public ProcessResourceMetrics? TryReadMetrics() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakePortProbe : IPortProbe { public bool IsPortInUse(int port) => false; }
    private sealed class FakeProcessInspector : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => null;
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    private sealed class AutoReadyLauncher : IManagedProcessLauncher
    {
        private int pid = 20000;
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            var proc = new FakeManagedProcess(++pid);
            _ = Task.Run(async () => { await Task.Delay(20); proc.EmitReady(); });
            return proc;
        }
    }

    private sealed class ScriptedRconClient(Func<string, IReadOnlyList<string>> handler) : IRconClient
    {
        public Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(command));
    }

    private Installation PrepareInstall(string name = "cs2-a")
    {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        var inst = new Installation(dir, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        inst.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        File.WriteAllText(inst.Executable, "fake-cs2");
        return inst;
    }

    private static InstanceLaunchProfile MakeProfile(string id, int port)
    {
        var entry = ProfileStore.NewInstance();
        entry["id"] = id;
        entry["name"] = "Sala " + id;
        entry["config"]!["port"] = port;
        return ServerConfigGenerator.ExtractLaunchProfile(entry);
    }

    [Fact]
    public void StateMachine_EnforcesValidationGateAndRejectsInvalidTransitions()
    {
        // RequiresValidation=true MUST NOT skip Validating directly to Completed
        Assert.False(MaintenanceStateMachine.IsValidTransition(MaintenanceOperationState.Applying, MaintenanceOperationState.Completed, requiresValidation: true));
        Assert.False(MaintenanceStateMachine.IsValidTransition(MaintenanceOperationState.RestartingServers, MaintenanceOperationState.Completed, requiresValidation: true));
        Assert.Throws<InvalidOperationException>(() =>
            MaintenanceStateMachine.AssertTransition(MaintenanceOperationState.Applying, MaintenanceOperationState.Completed, requiresValidation: true));

        // Valid path: Preparing -> StoppingServers -> Applying -> RestartingServers -> Validating -> Completed
        Assert.True(MaintenanceStateMachine.IsValidTransition(MaintenanceOperationState.Pending, MaintenanceOperationState.Preparing, true));
        Assert.True(MaintenanceStateMachine.IsValidTransition(MaintenanceOperationState.Preparing, MaintenanceOperationState.StoppingServers, true));
        Assert.True(MaintenanceStateMachine.IsValidTransition(MaintenanceOperationState.StoppingServers, MaintenanceOperationState.Applying, true));
        Assert.True(MaintenanceStateMachine.IsValidTransition(MaintenanceOperationState.Applying, MaintenanceOperationState.RestartingServers, true));
        Assert.True(MaintenanceStateMachine.IsValidTransition(MaintenanceOperationState.RestartingServers, MaintenanceOperationState.Validating, true));
        Assert.True(MaintenanceStateMachine.IsValidTransition(MaintenanceOperationState.Validating, MaintenanceOperationState.Completed, true));

        // Terminal states cannot reopen
        Assert.False(MaintenanceStateMachine.IsValidTransition(MaintenanceOperationState.Completed, MaintenanceOperationState.Pending, false));
        Assert.False(MaintenanceStateMachine.IsValidTransition(MaintenanceOperationState.Cancelled, MaintenanceOperationState.Preparing, false));
        Assert.False(MaintenanceStateMachine.IsValidTransition(MaintenanceOperationState.Quarantined, MaintenanceOperationState.Applying, true));
    }

    [Fact]
    public void BasePathNormalizer_UnifiesCasingSeparatorsTrailingSlashesAndJunctions()
    {
        Directory.CreateDirectory(root);
        string realDir = Path.Combine(root, "PhysicalBase");
        Directory.CreateDirectory(realDir);

        string variant1 = realDir.ToLowerInvariant() + "/";
        string variant2 = Path.Combine(root, ".", "PHYSICALBASE") + "\\\\";
        Assert.True(BasePathNormalizer.TryNormalize(variant1, out var n1, out _));
        Assert.True(BasePathNormalizer.TryNormalize(variant2, out var n2, out _));
        Assert.Equal(n1!.CanonicalKey, n2!.CanonicalKey);

        // Invalid & blank paths fail cleanly
        Assert.False(BasePathNormalizer.TryNormalize("   ", out _, out _));
        string filePath = Path.Combine(root, "not-a-dir.txt");
        File.WriteAllText(filePath, "x");
        Assert.False(BasePathNormalizer.TryNormalize(filePath, out _, out _));

        // Windows directory junction resolves to the exact same physical CanonicalKey
        string junctionDir = Path.Combine(root, "JunctionAlias");
        var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionDir}\" \"{realDir}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(5000);
        Assert.Equal(0, proc.ExitCode);

        Assert.True(BasePathNormalizer.TryNormalize(junctionDir, out var nJunction, out string? err), err);
        Assert.True(nJunction!.HadReparsePoints);
        Assert.Equal(n1.CanonicalKey, nJunction.CanonicalKey);
    }

    [Fact]
    public void CompatibilityMatrix_EnforcesSameBaseRulesAndAllowsIndependentBasesInParallel()
    {
        string baseA = @"C:\LAB\BASE-A";
        string baseB = @"C:\LAB\BASE-B";

        // Same base conflicts
        Assert.False(MaintenanceCompatibilityMatrix.AreCompatible(MaintenanceOperationKind.SteamCmdUpdate, baseA, MaintenanceOperationKind.FrameworkUpdate, baseA));
        Assert.False(MaintenanceCompatibilityMatrix.AreCompatible(MaintenanceOperationKind.FrameworkUpdate, baseA, MaintenanceOperationKind.PluginUpdate, baseA));
        Assert.False(MaintenanceCompatibilityMatrix.AreCompatible(MaintenanceOperationKind.Restore, baseA, MaintenanceOperationKind.ScheduledRestart, baseA));
        Assert.False(MaintenanceCompatibilityMatrix.AreCompatible(MaintenanceOperationKind.Backup, baseA, MaintenanceOperationKind.PluginUpdate, baseA));
        Assert.False(MaintenanceCompatibilityMatrix.AreCompatible(MaintenanceOperationKind.AutoRecovery, baseA, MaintenanceOperationKind.Cs2BaseUpdate, baseA));

        // Compatible on same base
        Assert.True(MaintenanceCompatibilityMatrix.AreCompatible(MaintenanceOperationKind.Cs2IntegrityCheck, baseA, MaintenanceOperationKind.Backup, baseA));

        // Physically independent bases are always compatible
        Assert.True(MaintenanceCompatibilityMatrix.AreCompatible(MaintenanceOperationKind.PluginUpdate, baseA, MaintenanceOperationKind.PluginUpdate, baseB));
        Assert.True(MaintenanceCompatibilityMatrix.AreCompatible(MaintenanceOperationKind.Restore, baseA, MaintenanceOperationKind.Cs2BaseUpdate, baseB));
    }

    [Fact]
    public async Task QueueStore_PersistsAtomicallyRecoversBackupAndSanitizesSecrets()
    {
        Directory.CreateDirectory(root);
        var store = new MaintenanceQueueStore();
        var op = new MaintenanceOperationRecord(
            "op-1", "k1", MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Automatic,
            "Atualizar Demo", @"C:\LAB\BASE", @"C:\Lab\Base", ["lab-01"],
            MaintenancePriority.ScheduledUpdate, MaintenanceOperationState.Failed, [],
            DateTimeOffset.UtcNow, null, null, 1, 5, null,
            new MaintenanceProgressInfo("Falhou", null, "rcon_password TopSecretPass!99"),
            "sv_password OtherSecret!1", "Error token=HiddenPass22", null, null, null, null, null, null, true);

        var doc = new MaintenanceStoreDocument(1, new MaintenancePolicy(), [op], [op with { State = MaintenanceOperationState.Completed }], new Dictionary<string, string>());
        await store.SaveAsync(root, doc);
        await store.SaveAsync(root, doc); // Writes .bak

        await File.WriteAllTextAsync(MaintenanceQueueStore.GetStorePath(root), "{corrupt-json");
        var recovered = await store.LoadAsync(root);

        var q = Assert.Single(recovered.Queue);
        Assert.DoesNotContain("TopSecretPass!99", q.Progress.Detail ?? "");
        Assert.DoesNotContain("OtherSecret!1", q.ResultSummary ?? "");
    }

    [Fact(Timeout = 15000)]
    public async Task Orchestrator_LogicalLeaseBlocksIncompatibleDuringRestartAndAllowsIndependentBasesAndPriorityAntiStarvation()
    {
        var instA = PrepareInstall("inst-a");
        var instB = PrepareInstall("inst-b");
        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => instA, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, _ => null, () => true);
        var time = new TestTimeProvider(new DateTimeOffset(2026, 12, 17, 15, 0, 0, TimeSpan.Zero));

        await using var orch = new MaintenanceOrchestratorService(root, () => instA, () => [], lifecycle, autoRecovery, timeProvider: time);
        await orch.InitializeAndRecoverAsync();

        // 1. Deduplication test
        var r1 = await orch.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Automatic, "Plugin X", instA.BaseDirectory, ["lab-01"], DeduplicationKey: "plug:x"));
        var r2 = await orch.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Automatic, "Plugin X", instA.BaseDirectory + "\\", ["lab-01"], DeduplicationKey: "plug:x"));
        Assert.Equal(r1.Id, r2.Id);
        await orch.CancelOperationAsync(r1.Id);

        // 2. Priority + Anti-starvation test (old Backup boosted above newer WorkshopUpdate, while kept separate because Backup is incompatible with ExclusiveBaseWrite)
        var lowOld = await orch.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.Backup, MaintenanceOperationOrigin.Automatic, "Backup antigo", instA.BaseDirectory, ["lab-01"], MaintenancePriority.BackupAndCheck, DeduplicationKey: "bkp-old"));
        time.Advance(TimeSpan.FromHours(3)); // +60 anti-starvation boost -> effective 90 > ScheduledUpdate 50
        var medNew = await orch.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.WorkshopUpdate, MaintenanceOperationOrigin.Automatic, "Workshop novo", instA.BaseDirectory, ["lab-01"], MaintenancePriority.ScheduledUpdate, DeduplicationKey: "ws-new"));

        var orderedBatches = orch.TryBuildCompatibleBatch();
        Assert.Equal(2, orderedBatches.Count);
        Assert.Equal(lowOld.Id, orderedBatches[0].Operations.Single().Id);
        await orch.CancelOperationAsync(lowOld.Id);

        // Batchable ExclusiveBaseWrite operations on same base (PluginUpdate + WorkshopUpdate) group into ONE batch in dependency rank order
        var plugNew = await orch.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Automatic, "Plugin batch", instA.BaseDirectory, ["lab-01"], MaintenancePriority.ScheduledUpdate, DeduplicationKey: "plug-batch"));
        var groupedBatches = orch.TryBuildCompatibleBatch();
        var grouped = Assert.Single(groupedBatches);
        Assert.Equal(2, grouped.Operations.Count);
        Assert.Equal(MaintenanceOperationKind.PluginUpdate, grouped.Operations[0].Kind);
        Assert.Equal(MaintenanceOperationKind.WorkshopUpdate, grouped.Operations[1].Kind);
        await orch.CancelOperationAsync(medNew.Id);
        await orch.CancelOperationAsync(plugNew.Id);

        // 3. Logical lease remains locked AFTER physical maintenance.lock release during RestartingServers/Validating,
        //    while physically distinct Base B executes concurrently in parallel!
        var enteredValidating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseValidating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? physicalLockWasFreeDuringValidating = null;
        bool? baseBExecutedConcurrently = null;

        var taskA = orch.ExecuteCoordinatedActionAsync(
            new MaintenanceOperationRequest(MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Manual, "Atualizar Plugin A", instA.BaseDirectory, ["lab-01"]),
            async (op, ctx, ct) =>
            {
                using (var phys = await ctx.AcquirePhysicalWriteLockAsync(ct))
                {
                    Assert.NotNull(phys);
                    // Simulate writing plugin files cleanly under physical lock
                }
                // Physical maintenance.lock is now DISPOSED, transition to RestartingServers -> Validating
                await ctx.ReportStateAsync(MaintenanceOperationState.RestartingServers, "A reiniciar", null, null, ct);
                await ctx.ReportStateAsync(MaintenanceOperationState.Validating, "A validar RCON", null, null, ct);

                // Verify physical lock CAN be probed free while Logical Lease STILL blocks incompatible ops & starts!
                try
                {
                    using var probePhys = instA.AcquireMaintenance();
                    physicalLockWasFreeDuringValidating = true;
                }
                catch { physicalLockWasFreeDuringValidating = false; }

                enteredValidating.SetResult();
                await releaseValidating.Task.WaitAsync(ct);
                return (true, new MaintenanceHandlerResult(true, "Validado."));
            });

        await Task.WhenAny(enteredValidating.Task, taskA).WaitAsync(TimeSpan.FromSeconds(5));
        if (taskA.IsCompleted)
            await taskA; // Surfaces any early exception immediately instead of waiting for enteredValidating!

        // External observers (outside taskA's ambient reentrant scope) see Base A locked for incompatible ops during Validating!
        Assert.True(orch.IsBaseLockedForIncompatible(instA.BaseDirectory, MaintenanceOperationKind.Backup));
        Assert.True(orch.IsBaseLockedForIncompatible(instA.BaseDirectory, MaintenanceOperationKind.FrameworkUpdate));
        Assert.True(orch.IsInstanceStartBlocked("unauthorized-srv", instA.BaseDirectory));

        // Incompatible backup on Base A is blocked immediately while A is in Validating!
        await Assert.ThrowsAnyAsync<Exception>(() => orch.ExecuteCoordinatedActionAsync(
            new MaintenanceOperationRequest(MaintenanceOperationKind.Backup, MaintenanceOperationOrigin.Manual, "Backup concorrente", instA.BaseDirectory, ["lab-01"]),
            (_, _, _) => Task.FromResult((false, new MaintenanceHandlerResult(false, "Não devia correr")))));

        // Physically distinct Base B is NOT blocked and runs in parallel immediately!
        await orch.ExecuteCoordinatedActionAsync(
            new MaintenanceOperationRequest(MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Manual, "Plugin Base B", instB.BaseDirectory, ["lab-b"]),
            (_, _, _) =>
            {
                baseBExecutedConcurrently = true;
                return Task.FromResult((true, new MaintenanceHandlerResult(true, "Base B OK.")));
            });

        Assert.True(physicalLockWasFreeDuringValidating);
        Assert.True(baseBExecutedConcurrently);

        releaseValidating.SetResult();
        await taskA;
        Assert.False(orch.IsBaseLockedForIncompatible(instA.BaseDirectory, MaintenanceOperationKind.Backup));
    }

    [Fact(Timeout = 15000)]
    public async Task Orchestrator_DefersOnHumansOrUnknownRconAndRecoversInterruptedOperationsSafely()
    {
        var inst = PrepareInstall();
        var prof = MakeProfile("lab-01", 27701);
        InstanceLaunchProfile[] profiles = [prof];

        int rconMode = 0; // 0 = 1 human, 1 = malformed unknown
        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var rcon = new RconService(() => inst, lifecycle, new ScriptedRconClient(cmd =>
        {
            if (cmd == "status")
            {
                return rconMode == 0
                    ? ["hostname : Lab", "players  : 1 humans, 0 bots (10 max)", "---------players--------", "  id     time ping loss      state   rate adr name", "   1    01:00   12    0     active   1000 127.0.0.1 'Alice'", "#end"]
                    : ["unrecognized partial output"];
            }
            return [];
        }));
        using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, _ => prof, () => true);

        await lifecycle.StartAsync(prof);
        await Task.Delay(80);
        Assert.Equal(InstanceLifecycleState.Ready, lifecycle.GetSnapshot("lab-01").State);

        await using var orch = new MaintenanceOrchestratorService(root, () => inst, () => profiles, lifecycle, autoRecovery, rcon);
        await orch.InitializeAndRecoverAsync();

        // 1. Defers when 1 human is connected
        var opHuman = await orch.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Automatic, "Com humano", inst.BaseDirectory, ["lab-01"]));
        await orch.ExecuteBatchAsync(Assert.Single(orch.TryBuildCompatibleBatch()));
        Assert.Equal(MaintenanceOperationState.Deferred, Assert.Single(orch.GetSnapshot().Queue, q => q.Id == opHuman.Id).State);

        // 2. Defers when RCON output is unparsed/unknown (never assumes 0)
        await orch.RetryOperationAsync(opHuman.Id);
        rconMode = 1;
        await orch.ExecuteBatchAsync(Assert.Single(orch.TryBuildCompatibleBatch()));
        var deferredUnknown = Assert.Single(orch.GetSnapshot().Queue, q => q.Id == opHuman.Id);
        Assert.Equal(MaintenanceOperationState.Deferred, deferredUnknown.State);
        Assert.Contains("desconhecida", deferredUnknown.DeferReason);
        await orch.CancelOperationAsync(opHuman.Id);

        // 3. Startup crash recovery: Preparing resets to Pending; Applying without auto-recovery marks RecoveryRequired & blocks base
        var store = new MaintenanceQueueStore();
        await store.SaveAsync(root, new MaintenanceStoreDocument(
            1,
            new MaintenancePolicy(),
            [
                new MaintenanceOperationRecord("op-prep", "k-prep", MaintenanceOperationKind.Backup, MaintenanceOperationOrigin.Automatic,
                    "Backup interrompido", @"C:\LAB\A", @"C:\Lab\A", [], MaintenancePriority.BackupAndCheck, MaintenanceOperationState.Preparing,
                    [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, 0, 5, null, new MaintenanceProgressInfo("A preparar", null, null),
                    null, null, null, null, null, null, null, null, false),
                new MaintenanceOperationRecord("op-apply", "k-apply", MaintenanceOperationKind.FrameworkUpdate, MaintenanceOperationOrigin.Manual,
                    "Metamod interrompido", @"C:\LAB\A", @"C:\Lab\A", [], MaintenancePriority.ManualOperation, MaintenanceOperationState.Applying,
                    [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, 0, 5, null, new MaintenanceProgressInfo("A aplicar", null, null),
                    null, null, null, null, null, null, null, null, true)
            ],
            [],
            new Dictionary<string, string>()));

        await using var orchRecovered = new MaintenanceOrchestratorService(root, () => inst, () => profiles, lifecycle, autoRecovery, rcon, store);
        await orchRecovered.InitializeAndRecoverAsync();
        var recSnap = orchRecovered.GetSnapshot();
        Assert.Equal(MaintenanceOperationState.Pending, recSnap.Queue.First(q => q.Id == "op-prep").State);
        Assert.Equal(MaintenanceOperationState.RecoveryRequired, recSnap.Queue.First(q => q.Id == "op-apply").State);
        Assert.True(recSnap.BlockedBasesRequiringRecovery.ContainsKey(@"C:\LAB\A"));

        await orchRecovered.ResolveRecoveryRequiredAsync("op-apply", "Metamod verificado manualmente.");
        Assert.Empty(orchRecovered.GetSnapshot().BlockedBasesRequiringRecovery);
    }
}
