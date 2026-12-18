using System.IO;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Operations;

namespace CS2Servers.Worker.Tests;

public sealed class Stage165BWorkerFoundationTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage165b-lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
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

    private sealed class RecordingLauncher : IManagedProcessLauncher
    {
        private int pid = 51000;
        public List<string> StartedInstanceCfgs { get; } = [];
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            int idx = arguments.ToList().IndexOf("+servercfgfile");
            if (idx >= 0 && idx + 1 < arguments.Count)
                StartedInstanceCfgs.Add(arguments[idx + 1]);

            var proc = new FakeManagedProcess(++pid, DateTimeOffset.UtcNow);
            _ = Task.Run(async () => { await Task.Delay(25); proc.EmitReady(); });
            return proc;
        }
    }

    private sealed class FakePortProbe(Func<int, bool>? isInUse = null) : IPortProbe
    {
        public bool IsPortInUse(int port) => isInUse?.Invoke(port) ?? false;
    }

    private sealed class FakeProcessInspector(Func<int, ProcessIdentityInfo?>? byPid = null) : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => byPid?.Invoke(pid);
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    private async Task<(string ProfileDir, Installation Install)> SeedProfileAsync(string suffix, bool createDpapiInstances = true)
    {
        string profDir = Path.Combine(root, "prof-" + suffix);
        string instRoot = Path.Combine(root, "inst-" + suffix);
        Directory.CreateDirectory(profDir);
        Directory.CreateDirectory(instRoot);

        var inst = new Installation(instRoot, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        inst.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        File.WriteAllBytes(inst.Executable, [1, 2, 3]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.ManifestPath)!);
        File.WriteAllText(inst.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"27459479\"\n}");
        File.WriteAllText(inst.OperationPath, "Concluída — Test.");
        await InstallationPathConfig.SaveSelectedRootAsync(instRoot, profDir);

        if (createDpapiInstances)
        {
            var ps = new ProfileStore(profDir);
            var snap = await ps.ReadAsync();
            var i1 = ProfileStore.NewInstance();
            i1["id"] = "lab-01";
            i1["name"] = "Lab 01";
            i1["config"]!["port"] = 27115;
            i1["config"]!["password"] = "DpapiSecretPass01!";
            var i2 = ProfileStore.NewInstance();
            i2["id"] = "lab-02";
            i2["name"] = "Lab 02";
            i2["config"]!["port"] = 27125;
            ProfileStore.Entries(snap).Add(i1);
            ProfileStore.Entries(snap).Add(i2);
            await ps.SaveAsync(snap, snap.Document);
        }

        return (profDir, inst);
    }

    [Fact]
    public async Task WorkerEngine_StartsWithDpapiProfilesReconcilesRestoresAuthorizedAndPreservesManuallyStopped()
    {
        var (profDir, inst) = await SeedProfileAsync("main");
        var intentStore = new OperationalIntentStore(profDir);
        await intentStore.SetIntentAsync("lab-01", ServerOperationalIntent.ShouldRun, "Autorizado antes da queda", authorizedForRestoreOverride: true);
        await intentStore.SetIntentAsync("lab-02", ServerOperationalIntent.ManuallyStopped, "Utilizador parou", authorizedForRestoreOverride: false);

        var launcher = new RecordingLauncher();
        await using var engine = new WorkerRuntimeEngine(
            profDir,
            launcher,
            new FakePortProbe(),
            new FakeProcessInspector());

        await engine.StartAsync();

        // Only lab-01 (ShouldRun) is restored; lab-02 (ManuallyStopped) stays stopped!
        Assert.Single(launcher.StartedInstanceCfgs);
        Assert.Equal("servermaster-lab-01.cfg", launcher.StartedInstanceCfgs[0]);

        var status = engine.GetWorkerStatus();
        Assert.True(status.IsOnline);
        Assert.Equal(IpcProtocol.CurrentVersion, status.ProtocolVersion);
        Assert.Equal(2, status.ManagedServersTotal);
        Assert.Contains("Lifecycle", status.Services.Select(s => s.ServiceName));

        // Logs must never expose plaintext DPAPI password
        var diag = engine.GetDiagnostics();
        Assert.DoesNotContain("DpapiSecretPass01!", string.Join('\n', diag.RecentWorkerLogs));

        // Controlled stop with stopManagedServers=true stops cleanly and releases lock
        await engine.DisposeAsync(stopManagedServers: true);
        Assert.False(File.Exists(WorkerSingleInstanceGuard.GetProfileLockPath(profDir)));
    }

    [Fact]
    public async Task WorkerEngine_BlocksSecondWorkerOnSameProfileOrSamePhysicalBaseAndAvoidsDuplicateReconciliation()
    {
        var (prof1, inst1) = await SeedProfileAsync("w1");
        string prof2 = Path.Combine(root, "prof-w2");
        Directory.CreateDirectory(prof2);
        await InstallationPathConfig.SaveSelectedRootAsync(inst1.Root, prof2);

        // Simulate existing live run record for lab-01
        int fakeAlivePid = 62123;
        DateTimeOffset startTs = DateTimeOffset.UtcNow.AddMinutes(-2);
        string runDir = Path.Combine(inst1.Root, "runtime-runs");
        Directory.CreateDirectory(runDir);
        string runRecord = System.Text.Json.JsonSerializer.Serialize(
            new PersistedRunRecord("lab-01", Guid.NewGuid(), fakeAlivePid, startTs, inst1.Executable, 27115, startTs));
        await File.WriteAllTextAsync(Path.Combine(runDir, "lab-01.json"), runRecord);

        var intentStore = new OperationalIntentStore(prof1);
        await intentStore.SetIntentAsync("lab-01", ServerOperationalIntent.ShouldRun, "Já ativo", authorizedForRestoreOverride: true);

        var launcher = new RecordingLauncher();
        await using var engine1 = new WorkerRuntimeEngine(
            prof1,
            launcher,
            new FakePortProbe(p => p == 27115),
            new FakeProcessInspector(pid => pid == fakeAlivePid ? new ProcessIdentityInfo(fakeAlivePid, startTs, inst1.Executable) : null));
        await engine1.StartAsync();

        // Reconciled existing process -> ZERO duplicate Launch calls!
        Assert.Empty(launcher.StartedInstanceCfgs);
        Assert.Equal(fakeAlivePid, engine1.Lifecycle!.GetSnapshot("lab-01").ProcessId);

        // Duplicate Worker on SAME profile must throw IOException
        await using var dupSameProfile = new WorkerRuntimeEngine(prof1, new RecordingLauncher(), new FakePortProbe(), new FakeProcessInspector());
        await Assert.ThrowsAsync<IOException>(() => dupSameProfile.StartAsync());

        // Duplicate Worker on DIFFERENT profile pointing at SAME physical base CS2 must ALSO throw IOException!
        await using var dupSameBase = new WorkerRuntimeEngine(prof2, new RecordingLauncher(), new FakePortProbe(), new FakeProcessInspector());
        await Assert.ThrowsAsync<IOException>(() => dupSameBase.StartAsync());

        // Preserve running processes when Worker stops with stopManagedServers=false
        await engine1.DisposeAsync(stopManagedServers: false);
    }
}
