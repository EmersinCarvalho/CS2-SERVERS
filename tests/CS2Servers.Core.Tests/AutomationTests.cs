using CS2Servers.Core.Automation;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class AutomationTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "auto-lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private readonly object sync = new();
        private DateTimeOffset utcNow;
        private readonly List<TestTimer> timers = [];

        public TestTimeProvider(DateTimeOffset initialUtc) => utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow()
        {
            lock (sync) return utcNow;
        }

        public void SetUtcNow(DateTimeOffset nextUtc)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (sync)
            {
                utcNow = nextUtc;
                foreach (var t in timers.ToArray())
                    t.CollectDue(utcNow, due);
            }
            foreach (var item in due)
                item.Callback(item.State);
        }

        public void Advance(TimeSpan delta) => SetUtcNow(GetUtcNow().Add(delta));

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TestTimer(this, callback, state, dueTime, period);
            lock (sync) timers.Add(timer);
            return timer;
        }

        internal void Remove(TestTimer t)
        {
            lock (sync) timers.Remove(t);
        }

        internal sealed class TestTimer : ITimer
        {
            private readonly TestTimeProvider owner;
            private readonly TimerCallback callback;
            private readonly object? state;
            private DateTimeOffset? nextFireUtc;
            private TimeSpan period;
            private bool disposed;

            public TestTimer(TestTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                this.owner = owner;
                this.callback = callback;
                this.state = state;
                Change(dueTime, period);
            }

            public void CollectDue(DateTimeOffset now, List<(TimerCallback, object?)> due)
            {
                if (disposed || nextFireUtc is null || now < nextFireUtc.Value) return;
                due.Add((callback, state));
                nextFireUtc = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero
                    ? null
                    : nextFireUtc.Value.Add(period);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (disposed) return false;
                this.period = period;
                nextFireUtc = dueTime == Timeout.InfiniteTimeSpan ? null : owner.GetUtcNow().Add(dueTime);
                return true;
            }

            public void Dispose()
            {
                disposed = true;
                nextFireUtc = null;
                owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class FakeManagedProcess(int pid, DateTimeOffset startUtc) : IManagedProcess
    {
        private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId => pid;
        public DateTimeOffset StartTimeUtc => startUtc;
        public bool HasExited { get; private set; }
        public int? ExitCode { get; private set; }
        public event Action<string, bool>? OutputLineReceived;
        public event Action<int?>? Exited;
        public void EmitReady() => OutputLineReceived?.Invoke("12 player server started", false);
        public void Crash(int code = -1073741819) => CompleteExit(code);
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
        public ProcessResourceMetrics? TryReadMetrics() => new(TimeSpan.FromMilliseconds(5), 20 * 1024 * 1024, 24 * 1024 * 1024);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher : IManagedProcessLauncher
    {
        private int nextPid = 5000;
        public List<FakeManagedProcess> Started { get; } = [];
        public Dictionary<string, FakeManagedProcess> LatestByCfg { get; } = new();
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            var proc = new FakeManagedProcess(++nextPid, DateTimeOffset.UtcNow);
            Started.Add(proc);
            int cfgIdx = arguments.ToList().IndexOf("+servercfgfile");
            if (cfgIdx >= 0) LatestByCfg[arguments[cfgIdx + 1]] = proc;
            return proc;
        }
    }

    private sealed class FakePortProbe : IPortProbe
    {
        public HashSet<int> BusyPorts { get; } = [];
        public bool IsPortInUse(int port) => BusyPorts.Contains(port);
    }

    private sealed class FakeProcessInspector : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => null;
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    private sealed class FakeSteamCmdRunner(Action<Installation> onInstall, bool fail = false) : IProcessRunner
    {
        public int Calls { get; private set; }
        public Task<int> RunAsync(string executable, string directory, IReadOnlyList<string> arguments, Action<string> output, CancellationToken token)
        {
            Calls++;
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            output("Update state (0x61) downloading, progress: 50.00");
            output("Success! App '730' fully installed.");
            if (!fail && executable.Contains("steamcmd", StringComparison.OrdinalIgnoreCase) && !arguments.Contains("+app_info_print"))
                onInstall(new Installation(Path.GetDirectoryName(Path.GetDirectoryName(executable)!)!));
            return Task.FromResult(fail ? 8 : 0);
        }
    }

    private sealed class ScriptedRconClient(Func<int, string, CancellationToken, Task<IReadOnlyList<string>>> handler) : IRconClient
    {
        public List<(int Port, string Command)> Commands { get; } = [];
        public Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Commands.Add((port, command));
            return handler(port, command, cancellationToken);
        }
    }

    private Installation PrepareInstallation(IProcessRunner? runner = null, bool withCs2 = true)
    {
        Directory.CreateDirectory(root);
        var install = new Installation(root, runner, _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        Directory.CreateDirectory(install.SteamDirectory);
        File.WriteAllText(Path.Combine(install.SteamDirectory, "steamcmd.exe"), "fake-steamcmd");
        if (withCs2)
            WriteVerifiedCs2Files(install, "20260001");
        return install;
    }

    private static void WriteVerifiedCs2Files(Installation install, string buildId)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "fake-cs2");
        Directory.CreateDirectory(Path.GetDirectoryName(install.ManifestPath)!);
        File.WriteAllText(install.ManifestPath, $"\"AppState\"\n{{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"{buildId}\"\n}}\n");
    }

    private static InstanceLaunchProfile MakeProfile(string id, int port)
    {
        var entry = ProfileStore.NewInstance();
        entry["id"] = id;
        entry["name"] = "Instância " + id;
        entry["config"]!["port"] = port;
        return ServerConfigGenerator.ExtractLaunchProfile(entry);
    }

    private static AutomationTaskDefinition DailyTask(
        string id, AutomationKind kind, TimeOnly time,
        IReadOnlyList<DayOfWeek>? days = null,
        MissedTaskPolicy missed = MissedTaskPolicy.Ignore,
        IReadOnlyList<string>? targets = null,
        string? payload = null) =>
        new(
            id, "Task-" + id, kind, true, ScheduleMode.DailyTime, time,
            days ?? [], 60,
            targets is { Count: > 0 } ? AutomationTargetScope.SpecificInstances : AutomationTargetScope.SharedBase,
            targets ?? [], missed, false, 0, true, payload, null, null, null, null);

    [Fact]
    public void ScheduleCalculatorHandlesIntervalsDaysDstAndClockJumps()
    {
        var lisbon = TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time"); // Europe/London or Lisbon equivalent in Windows TZ DB
        var utcStart = new DateTimeOffset(2026, 3, 29, 0, 30, 0, TimeSpan.Zero); // Spring forward night in GMT/WEST

        // 1. Daily task scheduled during invalid spring-forward local hour (01:20 WET/WEST) advances cleanly past gap
        var springTask = DailyTask("spring", AutomationKind.ServerRestart, new TimeOnly(1, 20));
        var nextSpring = ScheduleCalculator.ComputeNextRunUtc(springTask, utcStart, lisbon);
        Assert.NotNull(nextSpring);
        Assert.True(nextSpring.Value > utcStart);

        // 2. Days-of-week filtering skips non-matching days
        var mondayOnly = DailyTask("mon", AutomationKind.ServerRestart, new TimeOnly(6, 0), [DayOfWeek.Monday]);
        var nextMon = ScheduleCalculator.ComputeNextRunUtc(mondayOnly, new DateTimeOffset(2026, 4, 1, 10, 0, 0, TimeSpan.Zero), TimeZoneInfo.Utc); // Wed Apr 1
        Assert.NotNull(nextMon);
        Assert.Equal(DayOfWeek.Monday, nextMon.Value.DayOfWeek);
        Assert.Equal(6, nextMon.Value.Day);

        // 3. Interval schedule & backward clock jump recomputation
        var intervalTask = new AutomationTaskDefinition(
            "int", "Interval", AutomationKind.CheckCs2Updates, true, ScheduleMode.Interval,
            null, [], 15, AutomationTargetScope.SharedBase, [], MissedTaskPolicy.Ignore, false, 0, true, null,
            null, new DateTimeOffset(2026, 4, 1, 15, 0, 0, TimeSpan.Zero), null, null);
        var backNow = new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero); // NextRunUtc is 3h ahead (> 2 * 15m)
        var backEval = ScheduleCalculator.EvaluateDue(intervalTask, backNow, isStartupOrTimeJump: true, TimeZoneInfo.Utc);
        Assert.False(backEval.ShouldRunNow);
        Assert.Equal(backNow.AddMinutes(15), backEval.NextRunUtc);

        // 4. Missed task policies: Ignore vs RunOnceOnStartup
        var overdueTask = intervalTask with { NextRunUtc = backNow.AddMinutes(-10), MissedPolicy = MissedTaskPolicy.Ignore };
        var ignoreEval = ScheduleCalculator.EvaluateDue(overdueTask, backNow, isStartupOrTimeJump: true, TimeZoneInfo.Utc);
        Assert.False(ignoreEval.ShouldRunNow);
        Assert.True(ignoreEval.WasMissed);

        var runOnceTask = overdueTask with { MissedPolicy = MissedTaskPolicy.RunOnceOnStartup };
        var runOnceEval = ScheduleCalculator.EvaluateDue(runOnceTask, backNow, isStartupOrTimeJump: true, TimeZoneInfo.Utc);
        Assert.True(runOnceEval.ShouldRunNow);
        Assert.True(runOnceEval.WasMissed);
    }

    [Fact]
    public async Task AutomationStorePersistsAtomicallyRecoversBackupAndCapsHistory()
    {
        var store = new AutomationStore(root);
        var entries = Enumerable.Range(1, 350).Select(i => new AutomationHistoryEntry(
            "h" + i, "t1", "Limpeza", AutomationKind.CleanOldLogs, "Base partilhada",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, AutomationExecutionStatus.Succeeded, "ok-" + i)).ToArray();

        var doc1 = new AutomationStoreDocument(
            1,
            [DailyTask("t1", AutomationKind.CleanOldLogs, new TimeOnly(5, 0), payload: "7")],
            [new AutoRecoveryPolicy("inst-a", true, 5, 3, 15, true, false)],
            entries);
        await store.SaveAsync(doc1);
        await store.SaveAsync(doc1); // Creates .bak on second save

        var loaded = await store.LoadAsync();
        Assert.Single(loaded.Tasks);
        Assert.Equal(AutomationStore.MaxHistoryEntries, loaded.History.Count);
        Assert.Equal("ok-51", loaded.History[0].Message);

        // Corrupt primary JSON -> automatically recovers from backup
        await File.WriteAllTextAsync(store.FilePath, "{corrupt json");
        var recovered = await store.LoadAsync();
        Assert.Single(recovered.Tasks);
        Assert.Single(recovered.RecoveryPolicies);
    }

    [Fact]
    public async Task AutoRecoveryDistinguishesManualStopFromCrashAppliesBackoffAndTripsCircuitBreaker()
    {
        var install = PrepareInstallation();
        var launcher = new FakeLauncher();
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero));
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());

        var profA = MakeProfile("inst-a", 27601);
        var profB = MakeProfile("inst-b", 27602);
        var profiles = new[] { profA, profB };

        using var recovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => true, clock);
        recovery.SetPolicy(new AutoRecoveryPolicy("inst-a", Enabled: true, RestartDelaySeconds: 10, MaxAttempts: 2, FailureWindowMinutes: 15, UseProgressiveBackoff: true, IsCircuitBroken: false));

        // 1. Intentional stop does NOT trigger recovery
        await lifecycle.StartAsync(profA);
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();
        recovery.MarkIntentionalStop("inst-a");
        await lifecycle.StopAsync("inst-a");
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Single(launcher.Started);

        // 2. Crash #1 schedules restart at 10s (delay * 1); B remains untouched
        await lifecycle.StartAsync(profA);
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();
        launcher.LatestByCfg["servermaster-inst-a.cfg"].Crash();

        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal(2, launcher.Started.Count); // Still waiting
        clock.Advance(TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        Assert.Equal(3, launcher.Started.Count);

        // 3. Crash #2 schedules restart at 20s (progressive backoff: 10s * 2)
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();
        launcher.LatestByCfg["servermaster-inst-a.cfg"].Crash();
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.Equal(3, launcher.Started.Count);
        clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        Assert.Equal(4, launcher.Started.Count);

        // 4. Crash #3 exceeds MaxAttempts=2 -> trips circuit breaker, no 5th start
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();
        launcher.LatestByCfg["servermaster-inst-a.cfg"].Crash();
        clock.Advance(TimeSpan.FromMinutes(2));
        await Task.Delay(50);
        Assert.Equal(4, launcher.Started.Count);
        Assert.Contains(recovery.GetRuntimeStatesSnapshot(), s => s.InstanceId == "inst-a" && s.IsCircuitBroken);

        // Manual reset clears breaker
        recovery.ResetCircuitBreaker("inst-a");
        Assert.DoesNotContain(recovery.GetRuntimeStatesSnapshot(), s => s.InstanceId == "inst-a" && s.IsCircuitBroken);
    }

    [Fact]
    public async Task SchedulerPreventsDuplicatesCancelsSlowRunsAndRespectsDemoAndRestartIfEmpty()
    {
        var install = PrepareInstallation();
        var launcher = new FakeLauncher();
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 4, 2, 10, 0, 0, TimeSpan.Zero));
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());

        var profA = MakeProfile("inst-a", 27611);
        var profB = MakeProfile("inst-b", 27612);
        var profiles = new[] { profA, profB };
        await lifecycle.StartAsync(profA);
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();

        bool profileMode = false; // Demo mode initially!
        int playersOnA = 1;
        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rconClient = new ScriptedRconClient(async (port, cmd, ct) =>
        {
            if (cmd == "slow") await slowGate.Task.WaitAsync(ct);
            if (cmd == "status_json")
            {
                return playersOnA == 0
                    ? ["""{"server":{"clients_human":0},"players":[]}"""]
                    : ["""{"server":{"clients_human":1},"players":[{"userid":1,"name":"Player1","steamid":"76561198000000001","state":"active","time":10,"ping":12,"bot":false}]}"""];
            }
            return ["ok"];
        });

        using var rconService = new RconService(() => install, lifecycle, rconClient);
        var store = new AutomationStore(root);
        using var recovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => profileMode, clock);

        await using var scheduler = new AutomationSchedulerService(
            store, recovery, lifecycle, () => install, () => profiles, () => profileMode,
            rconService, timeProvider: clock, timeZone: TimeZoneInfo.Utc);
        await scheduler.InitializeAsync(startTimer: false);

        var restartEmptyTask = await scheduler.UpsertTaskAsync(DailyTask("empty", AutomationKind.ServerRestartIfEmpty, new TimeOnly(11, 0), targets: ["inst-a"]));

        // 1. Demo mode skips execution cleanly
        var demoRes = await scheduler.RunTaskNowAsync(restartEmptyTask.Id);
        Assert.Equal(AutomationExecutionStatus.SkippedOrDeferred, demoRes.Status);

        profileMode = true;

        // 2. With connected players, RestartIfEmpty defers and does NOT restart
        var withPlayersRes = await scheduler.RunTaskNowAsync(restartEmptyTask.Id);
        Assert.Equal(AutomationExecutionStatus.SkippedOrDeferred, withPlayersRes.Status);
        Assert.Single(launcher.Started);

        // 3. Confirmed 0 players -> restarts inst-a only (not inst-b)
        playersOnA = 0;
        var emptyRes = await scheduler.RunTaskNowAsync(restartEmptyTask.Id);
        Assert.Equal(AutomationExecutionStatus.Succeeded, emptyRes.Status);
        Assert.Equal(2, launcher.Started.Count);
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();

        // 4. Duplicate prevention & cancellation while slow task runs
        var slowTask = await scheduler.UpsertTaskAsync(DailyTask("slow", AutomationKind.RconCommand, new TimeOnly(12, 0), targets: ["inst-a"], payload: "slow"));
        var run1 = scheduler.RunTaskNowAsync(slowTask.Id);
        await Task.Delay(30);
        var dup = await scheduler.RunTaskNowAsync(slowTask.Id);
        Assert.Equal(AutomationExecutionStatus.SkippedOrDeferred, dup.Status);
        Assert.True(scheduler.CancelTaskExecution(slowTask.Id));
        var cancelled = await run1;
        Assert.Equal(AutomationExecutionStatus.Cancelled, cancelled.Status);
    }

    [Fact]
    public async Task SafeBaseUpdateDefersWithPlayersOtherwiseStopsUpdatesVerifiesAndRestartsActiveOnly()
    {
        var runner = new FakeSteamCmdRunner(inst => WriteVerifiedCs2Files(inst, "20260002"));
        var install = PrepareInstallation(runner, withCs2: true);
        var launcher = new FakeLauncher();
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 4, 2, 10, 0, 0, TimeSpan.Zero));
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());

        var profA = MakeProfile("inst-a", 27621); // Active
        var profB = MakeProfile("inst-b", 27622); // Stopped
        var profiles = new[] { profA, profB };
        await lifecycle.StartAsync(profA);
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();

        int playersOnA = 1;
        var rconClient = new ScriptedRconClient((port, cmd, _) =>
        {
            if (cmd == "status_json")
            {
                return Task.FromResult<IReadOnlyList<string>>(playersOnA == 0
                    ? ["""{"server":{"clients_human":0},"players":[]}"""]
                    : ["""{"server":{"clients_human":1},"players":[{"userid":2,"name":"Tester","steamid":"76561198000000002","state":"active","time":5,"ping":10,"bot":false}]}"""]);
            }
            return Task.FromResult<IReadOnlyList<string>>(["ok"]);
        });

        using var rconService = new RconService(() => install, lifecycle, rconClient);
        var store = new AutomationStore(root);
        using var recovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => true, clock);
        await using var scheduler = new AutomationSchedulerService(
            store, recovery, lifecycle, () => install, () => profiles, () => true,
            rconService, checkCs2UpdateFunc: (_, _) => Task.FromResult<(bool, string?, string)>((true, "20260002", "Update 20260002 disponível")),
            timeProvider: clock, timeZone: TimeZoneInfo.Utc);
        await scheduler.InitializeAsync(startTimer: false);

        // 1. Blocked unless AllowAutomaticInstall = true
        var unauthorized = await scheduler.UpsertTaskAsync(new AutomationTaskDefinition(
            "upd", "UpdateCS2", AutomationKind.UpdateCs2Base, true, ScheduleMode.DailyTime,
            new TimeOnly(4, 0), [], 60, AutomationTargetScope.SharedBase, [], MissedTaskPolicy.Ignore,
            AllowAutomaticInstall: false, WarnBeforeRestartSeconds: 0, DelayIfPlayersConnected: true,
            Payload: null, null, null, null, null));
        var r1 = await scheduler.RunTaskNowAsync(unauthorized.Id);
        Assert.Equal(AutomationExecutionStatus.SkippedOrDeferred, r1.Status);
        Assert.Equal(0, runner.Calls);

        // 2. Authorized but players connected -> deferred
        var authorized = await scheduler.UpsertTaskAsync(unauthorized with { AllowAutomaticInstall = true });
        var r2 = await scheduler.RunTaskNowAsync(authorized.Id);
        Assert.Equal(AutomationExecutionStatus.SkippedOrDeferred, r2.Status);
        Assert.Equal(0, runner.Calls);

        // 3. Empty confirmed -> stops inst-a, runs update, restarts inst-a only (not stopped inst-b)
        playersOnA = 0;
        var r3 = await scheduler.RunTaskNowAsync(authorized.Id);
        Assert.Equal(AutomationExecutionStatus.Succeeded, r3.Status);
        Assert.Equal(1, runner.Calls);
        Assert.Equal(2, launcher.Started.Count); // Original inst-a + restarted inst-a
        Assert.Equal(InstanceLifecycleState.Stopped, lifecycle.GetSnapshot("inst-b").State);
    }

    [Fact]
    public async Task CleansRotatedLogsPreservingActiveLogAndBlocksRconCredentialMutations()
    {
        var install = PrepareInstallation();
        string logsA = ServerConfigGenerator.GetInstanceLogsDirectory(install.Root, "inst-a");
        string logsB = ServerConfigGenerator.GetInstanceLogsDirectory(install.Root, "inst-b");
        Directory.CreateDirectory(logsA);
        Directory.CreateDirectory(logsB);

        string activeLog = Path.Combine(logsA, "server.log");
        string oldRotatedA = Path.Combine(logsA, "server.log.1");
        string freshRotatedA = Path.Combine(logsA, "server.log.2");
        string oldRotatedB = Path.Combine(logsB, "server.log.1");
        File.WriteAllText(activeLog, "active");
        File.WriteAllText(oldRotatedA, "old");
        File.WriteAllText(freshRotatedA, "fresh");
        File.WriteAllText(oldRotatedB, "other-instance");
        File.SetLastWriteTimeUtc(oldRotatedA, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(oldRotatedB, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(activeLog, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc));

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 4, 2, 12, 0, 0, TimeSpan.Zero));
        await using var lifecycle = new InstanceLifecycleManager(() => install, new FakeLauncher(), new FakePortProbe(), new FakeProcessInspector());
        var profA = MakeProfile("inst-a", 27631);
        var profB = MakeProfile("inst-b", 27632);
        var profiles = new[] { profA, profB };
        using var recovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => true, clock);
        await using var scheduler = new AutomationSchedulerService(
            new AutomationStore(root), recovery, lifecycle, () => install, () => profiles, () => true,
            timeProvider: clock, timeZone: TimeZoneInfo.Utc);
        await scheduler.InitializeAsync(startTimer: false);

        var cleanA = await scheduler.UpsertTaskAsync(DailyTask("clean", AutomationKind.CleanOldLogs, new TimeOnly(3, 0), targets: ["inst-a"], payload: "10"));
        var res = await scheduler.RunTaskNowAsync(cleanA.Id);
        Assert.Equal(AutomationExecutionStatus.Succeeded, res.Status);
        Assert.True(File.Exists(activeLog));
        Assert.False(File.Exists(oldRotatedA));
        Assert.True(File.Exists(freshRotatedA));
        Assert.True(File.Exists(oldRotatedB)); // Isolated to inst-a

        await Assert.ThrowsAsync<ArgumentException>(() =>
            scheduler.UpsertTaskAsync(DailyTask("bad", AutomationKind.RconCommand, new TimeOnly(3, 0), payload: "rcon_password leaked")));
    }

    [Fact]
    public async Task Stage136Regressions_WorkshopRconBotCountsGameInfoPreservationAndDemoStartup()
    {
        // 1. BuildChangeMapOrWorkshop validation & execution
        Assert.Equal("changelevel de_mirage", RconCommandBuilder.BuildChangeMapOrWorkshop("de_mirage"));
        Assert.Equal("host_workshop_map 3070452391", RconCommandBuilder.BuildChangeMapOrWorkshop("workshop:3070452391"));
        Assert.Throws<ArgumentException>(() => RconCommandBuilder.BuildChangeMapOrWorkshop("workshop:invalid;say hi"));

        // 2. Demo InitializeAsync preserves overdue RunOnceOnStartup until profileMode turns active
        var install = PrepareInstallation(withCs2: true);
        string csgoDir = Path.Combine(install.BaseDirectory, "game", "csgo");
        Directory.CreateDirectory(csgoDir);
        string giPath = Path.Combine(csgoDir, "gameinfo.gi");
        File.WriteAllText(giPath, "\"GameInfo\"\n{\n\tSearchPaths\n\t{\n\t\tGame_LowViolence csgo_lv\n\t\tGame csgo/addons/metamod\n\t\tGame csgo\n\t}\n}\n");

        var runner = new FakeSteamCmdRunner(inst =>
        {
            WriteVerifiedCs2Files(inst, "20260001"); // Same BuildId -> integrity verify
            File.WriteAllText(giPath, "\"GameInfo\"\n{\n\tSearchPaths\n\t{\n\t\tGame_LowViolence csgo_lv\n\t\tGame csgo\n\t}\n}\n"); // Overwrite gameinfo.gi!
        });
        install = PrepareInstallation(runner, withCs2: true);

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 4, 2, 10, 0, 0, TimeSpan.Zero));
        var store = new AutomationStore(root);
        var missedRunOnce = new AutomationTaskDefinition(
            "missed1", "StartupPing", AutomationKind.RconCommand, true, ScheduleMode.DailyTime,
            new TimeOnly(9, 0), [], 60, AutomationTargetScope.SpecificInstances, ["inst-a"],
            MissedTaskPolicy.RunOnceOnStartup, false, 0, true, "css_lab_ping",
            null, clock.GetUtcNow().AddMinutes(-10), null, null);
        await store.SaveAsync(new AutomationStoreDocument(1, [missedRunOnce], [], []));

        var launcher = new FakeLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());
        var profA = MakeProfile("inst-a", 27641);
        var profiles = new[] { profA };
        await lifecycle.StartAsync(profA);
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();

        bool profileMode = false;
        bool hasHuman = false;
        var rconClient = new ScriptedRconClient((port, cmd, _) =>
        {
            if (cmd == "status_json")
            {
                return Task.FromResult<IReadOnlyList<string>>(hasHuman
                    ? ["""{"server":{"clients_human":1,"clients_bot":2},"players":[{"userid":1,"name":"Bot1","steamid":"BOT","bot":true},{"userid":2,"name":"Human1","steamid":"76561198000000002","ping":12,"bot":false}]}"""]
                    : ["""{"server":{"clients_human":0,"clients_bot":2},"players":[{"userid":1,"name":"Bot1","steamid":"BOT","bot":true},{"userid":2,"name":"Bot2","steamid":"BOT","bot":true}]}"""]);
            }
            if (cmd == "css_lab_ping")
                return Task.FromResult<IReadOnlyList<string>>(["[LabStatusPlugin] v1.1.0 PONG"]);
            return Task.FromResult<IReadOnlyList<string>>(["ok"]);
        });

        using var rconService = new RconService(() => install, lifecycle, rconClient);
        using var recovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => profileMode, clock);
        await using var scheduler = new AutomationSchedulerService(
            store, recovery, lifecycle, () => install, () => profiles, () => profileMode,
            rconService, checkCs2UpdateFunc: (_, _) => Task.FromResult<(bool, string?, string)>((true, "20260001", "Verify 20260001")),
            timeProvider: clock, timeZone: TimeZoneInfo.Utc);

        await scheduler.InitializeAsync(startTimer: false);
        Assert.Empty(scheduler.GetHistorySnapshot()); // Overdue task NOT consumed while in demo mode

        profileMode = true;
        await scheduler.NotifyTimeOrSystemResumeAsync();
        var histAfterResume = scheduler.GetHistorySnapshot();
        Assert.Single(histAfterResume);
        Assert.Equal(AutomationExecutionStatus.Succeeded, histAfterResume[0].Status);
        Assert.Contains("[LabStatusPlugin] v1.1.0 PONG", histAfterResume[0].Message);

        // 3. RconChangeMap with workshop:<id> executes host_workshop_map
        var wsMapTask = await scheduler.UpsertTaskAsync(DailyTask("wsmap", AutomationKind.RconChangeMap, new TimeOnly(11, 0), targets: ["inst-a"], payload: "workshop:3070452391"));
        var wsRes = await scheduler.RunTaskNowAsync(wsMapTask.Id);
        Assert.Equal(AutomationExecutionStatus.Succeeded, wsRes.Status);
        Assert.Contains(rconClient.Commands, c => c.Command == "host_workshop_map 3070452391");

        // 4. ServerRestartIfEmpty treats bots-only (0 humans) as empty
        var emptyTask = await scheduler.UpsertTaskAsync(DailyTask("emptybots", AutomationKind.ServerRestartIfEmpty, new TimeOnly(11, 30), targets: ["inst-a"]));
        var botEmptyRes = await scheduler.RunTaskNowAsync(emptyTask.Id);
        Assert.Equal(AutomationExecutionStatus.Succeeded, botEmptyRes.Status);
        Assert.Equal(2, launcher.Started.Count);
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();

        // 5. UpdateCs2Base preserves Metamod gameinfo.gi and distinguishes same-BuildId verification from new build
        var updTask = await scheduler.UpsertTaskAsync(new AutomationTaskDefinition(
            "updsame", "VerifyCS2", AutomationKind.UpdateCs2Base, true, ScheduleMode.DailyTime,
            new TimeOnly(4, 0), [], 60, AutomationTargetScope.SharedBase, [], MissedTaskPolicy.Ignore,
            AllowAutomaticInstall: true, WarnBeforeRestartSeconds: 0, DelayIfPlayersConnected: true,
            Payload: null, null, null, null, null));

        hasHuman = true;
        var deferredHuman = await scheduler.RunTaskNowAsync(updTask.Id);
        Assert.Equal(AutomationExecutionStatus.SkippedOrDeferred, deferredHuman.Status);

        hasHuman = false; // Bots only -> allowed
        var verifiedSame = await scheduler.RunTaskNowAsync(updTask.Id);
        Assert.Equal(AutomationExecutionStatus.Succeeded, verifiedSame.Status);
        Assert.Contains("sem nova build", verifiedSame.Message);
        Assert.True(FrameworkManagerService.IsGameInfoConfigured(giPath));
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();

        // 6. Snapshot readers remain non-blocking even inside TasksChanged/HistoryChanged callbacks on UI threads
        IReadOnlyList<AutomationTaskDefinition>? insideEventTasks = null;
        IReadOnlyList<AutomationHistoryEntry>? insideEventHist = null;
        scheduler.TasksChanged += () => insideEventTasks = scheduler.GetTasksSnapshot();
        scheduler.HistoryChanged += () => insideEventHist = scheduler.GetHistorySnapshot();
        var pingRes = await scheduler.RunTaskNowAsync(missedRunOnce.Id);
        Assert.Equal(AutomationExecutionStatus.Succeeded, pingRes.Status);
        Assert.NotNull(insideEventTasks);
        Assert.NotNull(insideEventHist);
    }

    [Fact]
    public async Task Stage136Regressions_UpdateCs2BaseStopsBeforeRecoveryPointAndSharedBackupRead()
    {
        var runner = new FakeSteamCmdRunner(inst => WriteVerifiedCs2Files(inst, "20260001"));
        var install = PrepareInstallation(runner, withCs2: true);
        string csgoDir = Path.Combine(install.BaseDirectory, "game", "csgo");
        string addonsDir = Path.Combine(csgoDir, "addons");
        string cssLogsDir = Path.Combine(addonsDir, "counterstrikesharp", "logs");
        Directory.CreateDirectory(cssLogsDir);
        string sharedLog = Path.Combine(cssLogsDir, "log-all-shared.txt");
        string exclusiveLog = Path.Combine(cssLogsDir, "log-all-exclusive.txt");
        File.WriteAllText(sharedLog, "line1\n");
        File.WriteAllText(exclusiveLog, "exclusive\n");
        File.WriteAllText(Path.Combine(addonsDir, "metamod.vdf"), "\"Plugin\" { \"file\" \"../csgo/addons/metamod/bin/win64/metamod\" }\n");
        string giPath = Path.Combine(csgoDir, "gameinfo.gi");
        File.WriteAllText(giPath, "\"GameInfo\"\n{\n\tSearchPaths\n\t{\n\t\tGame_LowViolence csgo_lv\n\t\tGame csgo\n\t}\n}\n");

        var backupSvc = new Backups.BackupService(root, () => install, null, () => true);

        // 1. Live backup succeeds even when CounterStrikeSharp holds a write handle with FileShare.Read
        await using (new FileStream(sharedLog, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            var backupEntry = await backupSvc.CreateBackupAsync(new Backups.CreateBackupRequest(
                "LiveSharedRead", "", Backups.BackupMode.Full, Backups.BackupComponents.DefaultFull,
                Backups.BackupPortabilityMode.LocalProtected));
            Assert.Equal(Backups.BackupIntegrityState.Verified, backupEntry.IntegrityState);
        }

        // 2. Coordinated UpdateCs2Base stops active instances BEFORE creating the pre-update recovery point
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 4, 2, 10, 0, 0, TimeSpan.Zero));
        var store = new AutomationStore(root);
        var launcher = new FakeLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());
        var profA = MakeProfile("inst-a", 27651);
        var profiles = new[] { profA };
        await lifecycle.StartAsync(profA);
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();

        // Hold exclusive write handle simulating active server process until StopAsync fires
        var exclusiveHandle = new FileStream(exclusiveLog, FileMode.Open, FileAccess.Write, FileShare.None);
        lifecycle.SnapshotChanged += snap =>
        {
            if (snap.State == InstanceLifecycleState.Stopped)
            {
                exclusiveHandle.Dispose();
            }
        };

        using var recovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => true, clock);
        var rconClient = new ScriptedRconClient((_, cmd, _) => Task.FromResult<IReadOnlyList<string>>(
            cmd == "status_json" ? ["""{"server":{"clients_human":0,"clients_bot":0},"players":[]}"""] : ["ok"]));
        using var rconService = new RconService(() => install, lifecycle, rconClient);

        await using var scheduler = new AutomationSchedulerService(
            store, recovery, lifecycle, () => install, () => profiles, () => true,
            rconService, backupService: backupSvc,
            checkCs2UpdateFunc: (_, _) => Task.FromResult<(bool, string?, string)>((true, "20260001", "Verify 20260001")),
            timeProvider: clock, timeZone: TimeZoneInfo.Utc);
        await scheduler.InitializeAsync(startTimer: false);

        var updTask = await scheduler.UpsertTaskAsync(new AutomationTaskDefinition(
            "upd1", "CoordVerify", AutomationKind.UpdateCs2Base, true, ScheduleMode.DailyTime,
            new TimeOnly(4, 0), [], 60, AutomationTargetScope.SharedBase, [], MissedTaskPolicy.Ignore,
            AllowAutomaticInstall: true, WarnBeforeRestartSeconds: 0, DelayIfPlayersConnected: true,
            Payload: null, null, null, null, null));

        var res = await scheduler.RunTaskNowAsync(updTask.Id);
        Assert.Equal(AutomationExecutionStatus.Succeeded, res.Status);
        Assert.Contains("sem nova build", res.Message);
        Assert.True(FrameworkManagerService.IsGameInfoConfigured(giPath));
        Assert.Equal(2, launcher.Started.Count);
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();
    }

    [Fact]
    public async Task Stage137Regressions_RconQueueSerializationGenerationCheckAndDeferral()
    {
        var install = PrepareInstallation(withCs2: true);
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 4, 2, 10, 0, 0, TimeSpan.Zero));
        var store = new AutomationStore(root);
        var launcher = new FakeLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());
        var profA = MakeProfile("inst-a", 27661);
        var profiles = new[] { profA };
        await lifecycle.StartAsync(profA);
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();

        bool failAuth = false;
        TaskCompletionSource? gateDelay = null;
        var rconClient = new ScriptedRconClient(async (port, cmd, ct) =>
        {
            if (failAuth) throw new UnauthorizedAccessException("bad rcon");
            if (gateDelay is not null) await gateDelay.Task.WaitAsync(ct);
            await Task.Delay(35, ct);
            return ["ok:" + cmd];
        });
        using var rconService = new RconService(() => install, lifecycle, rconClient);
        using var recovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => true, clock);
        await using var scheduler = new AutomationSchedulerService(
            store, recovery, lifecycle, () => install, () => profiles, () => true,
            rconService, timeProvider: clock, timeZone: TimeZoneInfo.Utc);
        await scheduler.InitializeAsync(startTimer: false);

        // 1. Three concurrent RCON tasks on the SAME instance serialize cleanly (all Succeeded, zero busy errors)
        var tPing = await scheduler.UpsertTaskAsync(DailyTask("qping", AutomationKind.RconCommand, new TimeOnly(11, 0), targets: ["inst-a"], payload: "status"));
        var tSay = await scheduler.UpsertTaskAsync(DailyTask("qsay", AutomationKind.RconSayMessage, new TimeOnly(11, 0), targets: ["inst-a"], payload: "Oi"));
        var tMap = await scheduler.UpsertTaskAsync(DailyTask("qmap", AutomationKind.RconChangeMap, new TimeOnly(11, 0), targets: ["inst-a"], payload: "de_inferno"));

        var results = await Task.WhenAll(
            scheduler.RunTaskNowAsync(tPing.Id),
            scheduler.RunTaskNowAsync(tSay.Id),
            scheduler.RunTaskNowAsync(tMap.Id));
        Assert.All(results, r => Assert.Equal(AutomationExecutionStatus.Succeeded, r.Status));
        Assert.Equal(3, rconClient.Commands.Count);

        // 2. Generation change during queued RCON wait rejects stale execution as SkippedOrDeferred without sending obsolete command
        long genBefore = lifecycle.GetSnapshot("inst-a").Generation;
        var holdGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateDelay = holdGate;
        var inflightTask = scheduler.RunTaskNowAsync(tPing.Id);
        await Task.Delay(40);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rconService.SendCommandAsync("inst-a", 27661, "status"));
        await Assert.ThrowsAsync<RconBusyException>(() => rconService.SendQueuedCommandAsync("inst-a", 27661, "status", TimeSpan.FromMilliseconds(30)));

        var genQueuedTask = scheduler.RunTaskNowAsync(tSay.Id); // Waits on instanceActionGate / RCON gate with bound genBefore
        await lifecycle.RestartAsync(profA);
        launcher.LatestByCfg["servermaster-inst-a.cfg"].EmitReady();
        Assert.True(lifecycle.GetSnapshot("inst-a").Generation > genBefore);
        holdGate.TrySetResult();
        gateDelay = null;

        await inflightTask;
        var staleOutcome = await genQueuedTask;
        Assert.Equal(AutomationExecutionStatus.SkippedOrDeferred, staleOutcome.Status);
        Assert.DoesNotContain(rconClient.Commands.Skip(4), c => c.Command.Contains("Oi"));

        // 3. Auth failure still reports Failed (not Deferred), and Stopped target reports Failed
        failAuth = true;
        var authFail = await scheduler.RunTaskNowAsync(tPing.Id);
        Assert.Equal(AutomationExecutionStatus.Failed, authFail.Status);
        failAuth = false;

        await lifecycle.StopAsync("inst-a");
        var stoppedFail = await scheduler.RunTaskNowAsync(tPing.Id);
        Assert.Equal(AutomationExecutionStatus.Failed, stoppedFail.Status);
    }
}
