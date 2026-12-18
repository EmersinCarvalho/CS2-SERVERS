using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class InstanceLifecycleManagerTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    private Installation PrepareFakeInstallation(bool withExe = true)
    {
        var install = new Installation(root, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        if (withExe)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
            File.WriteAllText(install.Executable, "fake-cs2");
        }
        return install;
    }

    private static InstanceLaunchProfile MakeProfile(string id = "srv-01", int port = 27201, string mode = "competitive", int slots = 10)
    {
        var entry = ProfileStore.NewInstance();
        entry["id"] = id;
        entry["name"] = "Sala Teste";
        entry["config"]!["hostname"] = "Servidor \"Lab\"";
        entry["config"]!["map"] = "de_mirage";
        entry["config"]!["gameMode"] = mode;
        entry["config"]!["port"] = port;
        entry["config"]!["maxPlayers"] = slots;
        entry["config"]!["password"] = "pass\"secret";
        entry["config"]!["customOptions"] = "sv_alltalk 1\nmaxplayers 64\nrcon_password hack\nmp_freezetime 5";
        return ServerConfigGenerator.ExtractLaunchProfile(entry);
    }

    private sealed class FakePortProbe(Func<int, bool> isBusy) : IPortProbe
    {
        public bool IsPortInUse(int port) => isBusy(port);
    }

    private sealed class FakeProcessInspector : IProcessInspector
    {
        public Dictionary<int, ProcessIdentityInfo> Live { get; } = new();
        public List<ProcessIdentityInfo> ByName { get; } = new();
        public ProcessIdentityInfo? TryGetProcess(int pid) => Live.TryGetValue(pid, out var info) ? info : null;
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => ByName;
    }

    private sealed class FakeManagedProcess(int pid, DateTimeOffset startUtc, bool exitOnQuit = true) : IManagedProcess
    {
        private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId => pid;
        public DateTimeOffset StartTimeUtc => startUtc;
        public bool HasExited { get; private set; }
        public int? ExitCode { get; private set; }
        public bool Killed { get; private set; }
        public List<string> WrittenLines { get; } = new();

        public event Action<string, bool>? OutputLineReceived;
        public event Action<int?>? Exited;

        public void EmitOutput(string line, bool isError = false) => OutputLineReceived?.Invoke(line, isError);

        public void CompleteExit(int? code)
        {
            if (HasExited) return;
            HasExited = true;
            ExitCode = code;
            exitTcs.TrySetResult();
            Exited?.Invoke(code);
        }

        public Task<bool> TryWriteLineAsync(string line, CancellationToken token = default)
        {
            WrittenLines.Add(line);
            if (exitOnQuit && line == "quit")
                CompleteExit(0);
            return Task.FromResult(true);
        }

        public void KillTree()
        {
            Killed = true;
            CompleteExit(-1);
        }

        public Task WaitForExitAsync(CancellationToken token = default) => exitTcs.Task.WaitAsync(token);
        public ProcessResourceMetrics? TryReadMetrics() => new(TimeSpan.FromMilliseconds(250), 64 * 1024 * 1024, 72 * 1024 * 1024);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher(Func<string, string, IReadOnlyList<string>, FakeManagedProcess> factory) : IManagedProcessLauncher
    {
        public List<(string Exe, string Dir, IReadOnlyList<string> Args, FakeManagedProcess Proc)> Started { get; } = new();
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            var proc = factory(executablePath, workingDirectory, arguments);
            Started.Add((executablePath, workingDirectory, arguments, proc));
            return proc;
        }
    }

    [Fact]
    public async Task GeneratesConfigFiltersReservedOptionsAndMasksSecrets()
    {
        var install = PrepareFakeInstallation();
        var profile = MakeProfile();

        string rcon = await ServerConfigGenerator.GetOrCreateRconPasswordAsync(install.Root, profile.Instance.Id);
        Assert.Equal(64, rcon.Length);
        string rconAgain = await ServerConfigGenerator.GetOrCreateRconPasswordAsync(install.Root, profile.Instance.Id);
        Assert.Equal(rcon, rconAgain);

        byte[] rconBytes = await File.ReadAllBytesAsync(ServerConfigGenerator.GetProtectedRconPath(install.Root, profile.Instance.Id));
        Assert.True(ProfileProtection.IsProtected(rconBytes));
        Assert.DoesNotContain(rcon, Encoding.UTF8.GetString(rconBytes));

        string cfgPath = await ServerConfigGenerator.WriteServerCfgAsync(install.BaseDirectory, install.Root, profile, rcon);
        string cfg = await File.ReadAllTextAsync(cfgPath);
        Assert.Contains("hostname \"Servidor \\\"Lab\\\"\"", cfg);
        Assert.Contains("sv_password \"pass\\\"secret\"", cfg);
        Assert.Contains($"rcon_password \"{rcon}\"", cfg);
        Assert.Contains("sv_alltalk 1", cfg);
        Assert.Contains("mp_freezetime 5", cfg);
        Assert.DoesNotContain("maxplayers 64", cfg);
        Assert.DoesNotContain("rcon_password hack", cfg);

        var args = ServerConfigGenerator.BuildLaunchArguments(profile.Instance, rcon);
        Assert.Contains("-port", args);
        Assert.Contains("27201", args);
        Assert.Contains("+game_type", args);
        Assert.Contains("+game_mode", args);
        Assert.DoesNotContain("+rcon_password", args);
        Assert.DoesNotContain(rcon, args);
        string masked = ServerConfigGenerator.MaskSensitiveArguments(["-dedicated", "+rcon_password", rcon, "-port", "27201"]);
        Assert.DoesNotContain(rcon, masked);
        Assert.Contains("+rcon_password [oculto]", masked);
    }

    [Fact]
    public async Task LifecycleTransitionsStartReadyStopRestartAndBlocksDuplicates()
    {
        var install = PrepareFakeInstallation();
        int nextPid = 4000;
        var launcher = new FakeLauncher((_, _, _) => new FakeManagedProcess(++nextPid, DateTimeOffset.UtcNow));
        await using var manager = new InstanceLifecycleManager(
            () => install, launcher, new FakePortProbe(_ => false), new FakeProcessInspector());

        var states = new ConcurrentQueue<InstanceLifecycleState>();
        manager.SnapshotChanged += s => states.Enqueue(s.State);

        var profile = MakeProfile();
        var snap = await manager.StartAsync(profile);
        Assert.Equal(InstanceLifecycleState.ProcessCreated, snap.State);
        Assert.Equal(4001, snap.ProcessId);
        Guid firstRunId = snap.RunId!.Value;

        // Duplicate start rejected
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartAsync(profile));
        Assert.Single(launcher.Started);

        // Runtime lease blocks maintenance while server runs
        await Assert.ThrowsAsync<IOException>(() => install.InstallAsync(null, default));

        // Readiness transitions to Ready
        var firstProc = launcher.Started[0].Proc;
        firstProc.EmitOutput("10 player server started");
        var ready = manager.GetSnapshot(profile.Instance.Id);
        Assert.Equal(InstanceLifecycleState.Ready, ready.State);
        Assert.Equal(10, ready.ConfirmedSlots);
        Assert.False(ready.HasSlotMismatch);

        // Restart stops old process and starts a new generation/RunId
        var restarted = await manager.RestartAsync(profile);
        Assert.Equal(InstanceLifecycleState.ProcessCreated, restarted.State);
        Assert.Equal(4002, restarted.ProcessId);
        Assert.NotEqual(firstRunId, restarted.RunId);
        Assert.Contains("quit", firstProc.WrittenLines);

        // Late output from first dead process must not alter second run
        firstProc.EmitOutput("8 player server started");
        Assert.Equal(InstanceLifecycleState.ProcessCreated, manager.GetSnapshot(profile.Instance.Id).State);

        // Second process becomes Ready with slot mismatch
        launcher.Started[1].Proc.EmitOutput("8 player server started");
        var secondReady = manager.GetSnapshot(profile.Instance.Id);
        Assert.Equal(InstanceLifecycleState.Ready, secondReady.State);
        Assert.True(secondReady.HasSlotMismatch);
        Assert.Equal(8, secondReady.ConfirmedSlots);

        // Stop cleanly
        var stopped = await manager.StopAsync(profile.Instance.Id);
        Assert.Equal(InstanceLifecycleState.Stopped, stopped.State);
        Assert.Contains(InstanceLifecycleState.StartRequested, states);
        Assert.Contains(InstanceLifecycleState.ProcessCreated, states);
        Assert.Contains(InstanceLifecycleState.Ready, states);
        Assert.Contains(InstanceLifecycleState.Stopping, states);
        Assert.Contains(InstanceLifecycleState.Stopped, states);
    }

    [Fact]
    public async Task HandlesMissingExeOccupiedPortEarlyExitAndTimeout()
    {
        // 1. Missing exe
        var missingInstall = PrepareFakeInstallation(withExe: false);
        await using (var m1 = new InstanceLifecycleManager(() => missingInstall, new FakeLauncher((_, _, _) => new FakeManagedProcess(1, DateTimeOffset.UtcNow)), new FakePortProbe(_ => false), new FakeProcessInspector()))
        {
            var r1 = await m1.StartAsync(MakeProfile());
            Assert.Equal(InstanceLifecycleState.Failed, r1.State);
            Assert.Contains("ausente", r1.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Occupied port (both fake probe and real UDP socket probe)
        var install = PrepareFakeInstallation();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int busyPort = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        await using (var m2 = new InstanceLifecycleManager(() => install, new FakeLauncher((_, _, _) => new FakeManagedProcess(1, DateTimeOffset.UtcNow)), new SystemPortProbe(), new FakeProcessInspector()))
        {
            var r2 = await m2.StartAsync(MakeProfile(port: busyPort));
            Assert.Equal(InstanceLifecycleState.Failed, r2.State);
            Assert.Contains("ocupada", r2.Message, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Early exit before Ready
        var earlyLauncher = new FakeLauncher((_, _, _) => new FakeManagedProcess(200, DateTimeOffset.UtcNow));
        await using (var m3 = new InstanceLifecycleManager(() => install, earlyLauncher, new FakePortProbe(_ => false), new FakeProcessInspector()))
        {
            var s3 = await m3.StartAsync(MakeProfile());
            Assert.Equal(InstanceLifecycleState.ProcessCreated, s3.State);
            earlyLauncher.Started[0].Proc.CompleteExit(123);
            var afterEarly = m3.GetSnapshot("srv-01");
            Assert.Equal(InstanceLifecycleState.Failed, afterEarly.State);
            Assert.Contains("Saída precoce", afterEarly.Message);
        }

        // 4. Readiness timeout kills process and transitions to Failed
        var timeoutLauncher = new FakeLauncher((_, _, _) => new FakeManagedProcess(300, DateTimeOffset.UtcNow));
        await using (var m4 = new InstanceLifecycleManager(() => install, timeoutLauncher, new FakePortProbe(_ => false), new FakeProcessInspector(), readinessTimeout: TimeSpan.FromMilliseconds(120)))
        {
            await m4.StartAsync(MakeProfile());
            await Task.Delay(350);
            var timedOut = m4.GetSnapshot("srv-01");
            Assert.Equal(InstanceLifecycleState.Failed, timedOut.State);
            Assert.Contains("Tempo limite", timedOut.Message);
            Assert.True(timeoutLauncher.Started[0].Proc.Killed);
        }
    }

    [Fact]
    public async Task ReconcileReopenDistinguishesConfirmedRunFromExternalConflict()
    {
        var install = PrepareFakeInstallation();
        var inspector = new FakeProcessInspector();
        var startUtc = DateTimeOffset.UtcNow.AddMinutes(-2);

        // Save a run record matching a confirmed live process
        string runDir = Path.Combine(install.Root, "runtime-runs");
        Directory.CreateDirectory(runDir);
        var record = new PersistedRunRecord("srv-confirmed", Guid.NewGuid(), 7777, startUtc, install.Executable, 27301, startUtc);
        await File.WriteAllTextAsync(Path.Combine(runDir, "srv-confirmed.json"), JsonSerializer.Serialize(record));
        inspector.Live[7777] = new ProcessIdentityInfo(7777, startUtc, install.Executable);

        // Also simulate an unconfirmed external cs2.exe (different path or no record) and an occupied port
        inspector.ByName.Add(new ProcessIdentityInfo(8888, startUtc, install.Executable));

        await using var manager = new InstanceLifecycleManager(
            () => install,
            new FakeLauncher((_, _, _) => new FakeManagedProcess(1, DateTimeOffset.UtcNow)),
            new FakePortProbe(p => p == 27302),
            inspector);

        var confirmed = await manager.ReconcileInstanceAsync("srv-confirmed", 27301);
        Assert.Equal(InstanceLifecycleState.Ready, confirmed.State);
        Assert.True(confirmed.IsIdentityConfirmed);
        Assert.Equal(7777, confirmed.ProcessId);

        var conflict = await manager.ReconcileInstanceAsync("srv-unknown", 27302);
        Assert.Equal(InstanceLifecycleState.ExternalConflict, conflict.State);
        Assert.False(conflict.IsIdentityConfirmed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StopAsync("srv-unknown"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => manager.StartAsync(MakeProfile("srv-unknown", 27302)));
    }

    [Fact]
    public async Task RealWindowsChildProcessLifecycleWorksEndToEnd()
    {
        var install = new Installation(root, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        // Point Installation.Executable check to a fake placeholder? No, Installation.Executable is fixed,
        // so we copy cmd.exe into cs2.exe ONLY inside the temp test dir, OR use a tiny custom launcher pointing to powershell.exe!
        // Copying nothing: use SystemManagedProcessLauncher via a wrapper that runs powershell.exe with a simulated CS2 script,
        // while cs2.exe exists in install.Executable.
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "placeholder");

        var realLauncher = new PowershellSimulatedCs2Launcher();
        await using var manager = new InstanceLifecycleManager(
            () => install, realLauncher, new SystemPortProbe(), new SystemProcessInspector(),
            readinessTimeout: TimeSpan.FromSeconds(10), stopGracePeriod: TimeSpan.FromSeconds(3));

        var profile = MakeProfile("srv-real-child", 27450, "casual", 12);
        var started = await manager.StartAsync(profile);
        Assert.Equal(InstanceLifecycleState.ProcessCreated, started.State);
        Assert.NotNull(started.ProcessId);

        for (int i = 0; i < 40; i++)
        {
            if (manager.GetSnapshot("srv-real-child").State == InstanceLifecycleState.Ready) break;
            await Task.Delay(100);
        }
        var ready = manager.GetSnapshot("srv-real-child");
        Assert.Equal(InstanceLifecycleState.Ready, ready.State);
        Assert.Equal(12, ready.ConfirmedSlots);

        var stopped = await manager.StopAsync("srv-real-child");
        Assert.Equal(InstanceLifecycleState.Stopped, stopped.State);
    }

    private sealed class PowershellSimulatedCs2Launcher : IManagedProcessLauncher
    {
        private readonly SystemManagedProcessLauncher inner = new();
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            string script = "[Console]::OutputEncoding=[Text.UTF8Encoding]::UTF8; Write-Output '12 player server started'; while(($l=[Console]::In.ReadLine()) -ne $null){ if($l -eq 'quit'){ break } }";
            return inner.Start("powershell.exe", workingDirectory, ["-NoProfile", "-Command", script]);
        }
    }

    private sealed class DetachedSleepLauncher : IManagedProcessLauncher
    {
        private readonly SystemManagedProcessLauncher inner = new();
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            // Emits readiness immediately and stays alive in background even if stdin/stdout pipes close on manager exit.
            string script = "[Console]::OutputEncoding=[Text.UTF8Encoding]::UTF8; Write-Output '10 player server started'; [Console]::Out.Flush(); while($true){ Start-Sleep -Milliseconds 200 }";
            return inner.Start("powershell.exe", workingDirectory, ["-NoProfile", "-Command", script]);
        }
    }

    private sealed class RealPidMappedInspector(string mappedExePath, int targetPid) : IProcessInspector
    {
        private readonly SystemProcessInspector inner = new();
        public ProcessIdentityInfo? TryGetProcess(int pid)
        {
            var real = inner.TryGetProcess(pid);
            if (real is null) return null;
            return pid == targetPid ? real with { ExecutablePath = mappedExePath } : real;
        }
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name)
        {
            var real = TryGetProcess(targetPid);
            return real is not null ? [real] : [];
        }
    }

    [Fact]
    public async Task ManagerCloseChoicesRespectStopKeepRunningAndCancelWithRealWindowsProcess()
    {
        var install = PrepareFakeInstallation();
        var prof = MakeProfile("srv-keep", 27460, "casual", 10);
        int? trackedPid = null;

        try
        {
            // 1. Cancel choice keeps manager and server active; StopServers marks intentional stop and stops process
            var fakeLauncher = new FakeLauncher((_, _, _) => new FakeManagedProcess(9100, DateTimeOffset.UtcNow));
            await using (var mStop = new InstanceLifecycleManager(() => install, fakeLauncher, new FakePortProbe(_ => false), new FakeProcessInspector()))
            {
                await mStop.StartAsync(prof);
                fakeLauncher.Started[0].Proc.EmitOutput("10 player server started");
                Assert.False(await mStop.HandleManagerCloseAsync(ManagerCloseChoice.Cancel));
                Assert.False(fakeLauncher.Started[0].Proc.HasExited);

                var intentionalIds = new List<string>();
                Assert.True(await mStop.HandleManagerCloseAsync(ManagerCloseChoice.StopServers, id => intentionalIds.Add(id)));
                Assert.Contains("srv-keep", intentionalIds);
                Assert.True(fakeLauncher.Started[0].Proc.HasExited);
                Assert.False(File.Exists(Path.Combine(install.Root, "runtime-runs", "srv-keep.json")));
            }

            // 2. Real Windows child process survives KeepServersRunning + DisposeAsync, releases maintenance lock, and reconciles on reopen
            var realLauncher = new DetachedSleepLauncher();
            var m1 = new InstanceLifecycleManager(() => install, realLauncher, new SystemPortProbe(), new SystemProcessInspector());
            var started = await m1.StartAsync(prof);
            trackedPid = started.ProcessId;
            Assert.NotNull(trackedPid);

            for (int i = 0; i < 40 && m1.GetSnapshot("srv-keep").State != InstanceLifecycleState.Ready; i++)
                await Task.Delay(100);
            Assert.Equal(InstanceLifecycleState.Ready, m1.GetSnapshot("srv-keep").State);

            Assert.True(await m1.HandleManagerCloseAsync(ManagerCloseChoice.KeepServersRunning));
            await m1.DisposeAsync();

            using (var osProc = System.Diagnostics.Process.GetProcessById(trackedPid.Value))
                Assert.False(osProc.HasExited);

            // Runtime lease was released on detach (maintenance lock available while manager closed)
            using (var maint = install.AcquireMaintenance())
                Assert.NotNull(maint);

            Assert.True(File.Exists(Path.Combine(install.Root, "runtime-runs", "srv-keep.json")));

            // Reopen with a new manager instance and confirm reconciliation + clean Stop
            await using var m2 = new InstanceLifecycleManager(
                () => install,
                realLauncher,
                new FakePortProbe(_ => false),
                new RealPidMappedInspector(install.Executable, trackedPid.Value));

            var reconciled = await m2.ReconcileAllAsync([("srv-keep", 27460)]);
            Assert.Equal(InstanceLifecycleState.Ready, reconciled["srv-keep"].State);
            Assert.True(reconciled["srv-keep"].IsIdentityConfirmed);
            Assert.Equal(trackedPid.Value, reconciled["srv-keep"].ProcessId);

            // Runtime lease is re-acquired while reconciled process runs
            Assert.Throws<IOException>(() => install.AcquireMaintenance().Dispose());

            var stopped = await m2.StopAsync("srv-keep");
            Assert.Equal(InstanceLifecycleState.Stopped, stopped.State);
            await Task.Delay(150);
            Assert.Null(new SystemProcessInspector().TryGetProcess(trackedPid.Value));
            trackedPid = null;
        }
        finally
        {
            if (trackedPid is int pid)
            {
                try
                {
                    using var leftover = System.Diagnostics.Process.GetProcessById(pid);
                    if (!leftover.HasExited) leftover.Kill(true);
                }
                catch { }
            }
        }
    }

    [Fact]
    public async Task ReconcileAllIsOrderIndependentAndRejectsReusedPidsAndExternalProcesses()
    {
        var install = PrepareFakeInstallation();
        var startUtc = DateTimeOffset.UtcNow.AddMinutes(-3);
        string runDir = Path.Combine(install.Root, "runtime-runs");
        Directory.CreateDirectory(runDir);

        // lab-02 is active; lab-01 is stopped; lab-03 has a stale run record whose PID was reused with a newer start time!
        var rec02 = new PersistedRunRecord("lab-02", Guid.NewGuid(), 2222, startUtc, install.Executable, 27125, startUtc);
        var rec03 = new PersistedRunRecord("lab-03", Guid.NewGuid(), 3333, startUtc.AddMinutes(-10), install.Executable, 27135, startUtc.AddMinutes(-10));
        await File.WriteAllTextAsync(Path.Combine(runDir, "lab-02.json"), JsonSerializer.Serialize(rec02));
        await File.WriteAllTextAsync(Path.Combine(runDir, "lab-03.json"), JsonSerializer.Serialize(rec03));

        var inspector = new FakeProcessInspector();
        inspector.Live[2222] = new ProcessIdentityInfo(2222, startUtc, install.Executable);
        inspector.Live[3333] = new ProcessIdentityInfo(3333, DateTimeOffset.UtcNow, @"C:\Windows\System32\notepad.exe"); // Reused PID
        inspector.ByName.Add(inspector.Live[2222]);

        // 1. Stopped BEFORE active order: [lab-01, lab-02, lab-03] -> no false ExternalConflict!
        await using (var mForward = new InstanceLifecycleManager(
            () => install,
            new FakeLauncher((_, _, _) => new FakeManagedProcess(1, DateTimeOffset.UtcNow)),
            new FakePortProbe(_ => false),
            inspector))
        {
            var res = await mForward.ReconcileAllAsync([("lab-01", 27115), ("lab-02", 27125), ("lab-03", 27135)]);
            Assert.Equal(InstanceLifecycleState.Stopped, res["lab-01"].State);
            Assert.Equal(InstanceLifecycleState.Ready, res["lab-02"].State);
            Assert.True(res["lab-02"].IsIdentityConfirmed);
            Assert.Equal(InstanceLifecycleState.Stopped, res["lab-03"].State);
            Assert.False(File.Exists(Path.Combine(runDir, "lab-03.json")));
        }

        // Restore stale record for reverse order test and add an external unconfirmed cs2.exe process
        await File.WriteAllTextAsync(Path.Combine(runDir, "lab-03.json"), JsonSerializer.Serialize(rec03));
        inspector.ByName.Add(new ProcessIdentityInfo(9999, startUtc, install.Executable)); // Unconfirmed external

        await using var mReverse = new InstanceLifecycleManager(
            () => install,
            new FakeLauncher((_, _, _) => new FakeManagedProcess(1, DateTimeOffset.UtcNow)),
            new FakePortProbe(_ => false),
            inspector);

        var rev = await mReverse.ReconcileAllAsync([("lab-03", 27135), ("lab-02", 27125), ("lab-01", 27115)]);
        Assert.Equal(InstanceLifecycleState.Ready, rev["lab-02"].State);
        Assert.True(rev["lab-02"].IsIdentityConfirmed);
        Assert.Equal(InstanceLifecycleState.ExternalConflict, rev["lab-01"].State);
        Assert.Equal(InstanceLifecycleState.ExternalConflict, rev["lab-03"].State);
        Assert.False(rev["lab-01"].IsIdentityConfirmed);
    }

    private sealed class FakeRconQuitClient(Action<int, string> onCmd) : IRconClient
    {
        public Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            onCmd(port, command);
            return Task.FromResult<IReadOnlyList<string>>([]);
        }
    }

    [Fact]
    public async Task FiltersConsoleInputPipeNoiseAndStopsGracefullyViaRconQuit()
    {
        var install = PrepareFakeInstallation();
        var proc = new FakeManagedProcess(9200, DateTimeOffset.UtcNow, exitOnQuit: false);
        var rconCmds = new List<(int Port, string Cmd)>();
        var rcon = new FakeRconQuitClient((port, cmd) =>
        {
            rconCmds.Add((port, cmd));
            if (cmd == "quit") proc.CompleteExit(0);
        });

        await using var manager = new InstanceLifecycleManager(
            () => install,
            new FakeLauncher((_, _, _) => proc),
            new FakePortProbe(_ => false),
            new FakeProcessInspector(),
            stopGracePeriod: TimeSpan.FromSeconds(2),
            rconClient: rcon);

        var receivedLogs = new List<string>();
        manager.OutputReceived += (_, line, _) => receivedLogs.Add(line);

        await manager.StartAsync(MakeProfile("srv-rcon-quit", 27470));
        proc.EmitOutput("CTextConsoleWin::GetLine: !GetNumberOfConsoleInputEvents");
        proc.EmitOutput("10 player server started");

        Assert.DoesNotContain(receivedLogs, l => l.Contains("!GetNumberOfConsoleInputEvents"));
        Assert.Contains(receivedLogs, l => l.Contains("10 player server started"));
        Assert.Equal(InstanceLifecycleState.Ready, manager.GetSnapshot("srv-rcon-quit").State);

        var stopped = await manager.StopAsync("srv-rcon-quit");
        Assert.Equal(InstanceLifecycleState.Stopped, stopped.State);
        Assert.False(proc.Killed);
        Assert.Contains((27470, "quit"), rconCmds);
    }

    [Fact]
    public async Task LaunchingInstanceWithUnsavedRotationUsesConfiguredMapInsteadOfMirageDefault()
    {
        var install = PrepareFakeInstallation();
        var entry = ProfileStore.NewInstance();
        entry["id"] = "srv-dust2";
        entry["name"] = "Sala Dust2";
        entry["config"]!["hostname"] = "Servidor Dust2";
        entry["config"]!["map"] = "de_dust2";
        entry["config"]!["port"] = 27480;
        var profile = ServerConfigGenerator.ExtractLaunchProfile(entry);

        var rotationStore = new CS2Servers.Core.Maps.MapRotationStore(Path.Combine(root, "profile"));
        IReadOnlyList<string>? capturedArgs = null;
        var proc = new FakeManagedProcess(9250, DateTimeOffset.UtcNow);

        await using var manager = new InstanceLifecycleManager(
            () => install,
            new FakeLauncher((_, _, args) =>
            {
                capturedArgs = args;
                return proc;
            }),
            new FakePortProbe(_ => false),
            new FakeProcessInspector(),
            resolveRotation: async id => await rotationStore.GetRotationAsync(id, profile.Instance.Map));

        await manager.StartAsync(profile);

        Assert.NotNull(capturedArgs);
        int mapIdx = capturedArgs!.ToList().IndexOf("+map");
        Assert.True(mapIdx >= 0 && mapIdx + 1 < capturedArgs.Count);
        Assert.Equal("de_dust2", capturedArgs[mapIdx + 1]);

        string cfgPath = Path.Combine(install.Root, "cs2-base", "game", "csgo", "cfg", "servermaster-srv-dust2.cfg");
        string cfg = await File.ReadAllTextAsync(cfgPath);
        Assert.Contains("nextlevel \"de_dust2\"", cfg);
    }
}
