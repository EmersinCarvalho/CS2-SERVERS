using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class Stage163MaintenanceIntegrationTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage163b-lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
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
        public ProcessResourceMetrics? TryReadMetrics() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AutoReadyLauncher : IManagedProcessLauncher
    {
        private int pid = 31000;
        public List<string> StartedCfgs { get; } = [];
        public Dictionary<string, FakeManagedProcess> LatestByCfg { get; } = new();
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            var proc = new FakeManagedProcess(++pid);
            int cfgIdx = arguments.ToList().IndexOf("+servercfgfile");
            if (cfgIdx >= 0)
            {
                string cfg = arguments[cfgIdx + 1];
                StartedCfgs.Add(cfg);
                LatestByCfg[cfg] = proc;
            }
            _ = Task.Run(async () => { await Task.Delay(25); proc.EmitReady(); });
            return proc;
        }
    }

    private sealed class FakePortProbe : IPortProbe { public bool IsPortInUse(int port) => false; }
    private sealed class FakeProcessInspector : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => null;
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    private sealed class ScriptedRconClient(Func<int, string, Task<IReadOnlyList<string>>> handler) : IRconClient
    {
        public Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            handler(port, command);
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private Installation PrepareInstallation()
    {
        string installRoot = Path.Combine(root, "install");
        Directory.CreateDirectory(installRoot);
        var inst = new Installation(installRoot, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        inst.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        File.WriteAllText(inst.Executable, "fake-cs2");
        Directory.CreateDirectory(Path.GetDirectoryName(inst.ManifestPath)!);
        File.WriteAllText(inst.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"20260001\"\n}\n");

        Directory.CreateDirectory(Path.Combine(inst.BaseDirectory, "game", "csgo", "addons", "metamod", "bin", "win64"));
        File.WriteAllText(Path.Combine(inst.BaseDirectory, "game", "csgo", "addons", "metamod", "bin", "win64", "server.dll"), "mm");
        File.WriteAllText(Path.Combine(inst.BaseDirectory, "game", "csgo", "gameinfo.gi"), "Game csgo/addons/metamod");

        Directory.CreateDirectory(Path.Combine(inst.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "bin", "win64"));
        File.WriteAllText(Path.Combine(inst.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "bin", "win64", "counterstrikesharp.dll"), "css");
        return inst;
    }

    private static InstanceLaunchProfile MakeProfile(string id, int port)
    {
        var entry = ProfileStore.NewInstance();
        entry["id"] = id;
        entry["name"] = "Lab " + id;
        entry["config"]!["port"] = port;
        return ServerConfigGenerator.ExtractLaunchProfile(entry);
    }

    private static (byte[] ZipBytes, string Sha256) BuildPluginZip(string pluginName, string dllMarker)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var dll = zip.CreateEntry($"addons/counterstrikesharp/plugins/{pluginName}/{pluginName}.dll");
            using var s = dll.Open();
            s.Write(Encoding.UTF8.GetBytes(dllMarker));
        }
        byte[] bytes = ms.ToArray();
        return (bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static HttpResponseMessage JsonResp(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact(Timeout = 15000)]
    public async Task Orchestrator_CoordinatesPluginUpdate_SuspendsRecovery_BlocksIncompatibleBackupAndUnauthorizedStarts()
    {
        var inst = PrepareInstallation();
        string profileDir = Path.Combine(root, "profile");
        Directory.CreateDirectory(profileDir);

        var profA = MakeProfile("inst-a", 27801);
        var profB = MakeProfile("inst-b", 27802);
        InstanceLaunchProfile[] profiles = [profA, profB];

        var (v1Zip, v1Sha) = BuildPluginZip("CoordinatedMod", "V1_GOOD");
        var (v2Zip, v2Sha) = BuildPluginZip("CoordinatedMod", "V2_GOOD");
        bool publishV2 = false;

        var http = new HttpClient(new RoutingHandler(req =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/repos/org/coordmod")
                return JsonResp("""{"name":"coordmod","owner":{"login":"org"},"description":"C","html_url":"https://github.com/org/coordmod","language":"C#"}""");
            if (p == "/repos/org/coordmod/releases")
            {
                return publishV2
                    ? JsonResp($$"""[{"tag_name":"2.0.0","prerelease":false,"draft":false,"published_at":"2026-12-07T00:00:00Z","assets":[{"name":"Coord-2.0.0.zip","browser_download_url":"https://github.com/org/coordmod/releases/download/2.0.0/Coord-2.0.0.zip","size":{{v2Zip.Length}},"digest":"sha256:{{v2Sha}}"}]}]""")
                    : JsonResp($$"""[{"tag_name":"1.0.0","prerelease":false,"draft":false,"published_at":"2026-12-01T00:00:00Z","assets":[{"name":"Coord-1.0.0.zip","browser_download_url":"https://github.com/org/coordmod/releases/download/1.0.0/Coord-1.0.0.zip","size":{{v1Zip.Length}},"digest":"sha256:{{v1Sha}}"}]}]""");
            }
            if (p.EndsWith("Coord-1.0.0.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v1Zip) };
            if (p.EndsWith("Coord-2.0.0.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v2Zip) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var enteredValidating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseValidating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var rconClient = new ScriptedRconClient(async (_, cmd) =>
        {
            if (cmd == "status")
            {
                return
                [
                    "hostname : Lab",
                    "players  : 0 humans, 0 bots (10 max)",
                    "---------players--------",
                    "  id     time ping loss      state   rate adr name",
                    "#end"
                ];
            }
            if (cmd == "meta version") return ["Metamod:Source version 2.0.0"];
            if (cmd == "meta list") return ["[01] CounterStrikeSharp (1.0.381)"];
            if (cmd == "css_plugins list")
            {
                enteredValidating.TrySetResult();
                await releaseValidating.Task;
                return ["  [#1:LOADED]: \"CoordinatedMod\" (2.0.0) by org"];
            }
            return [];
        });

        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var rcon = new RconService(() => inst, lifecycle, rconClient);
        using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => true);
        autoRecovery.SetPolicy(new AutoRecoveryPolicy("inst-a", true, 1, 3, 10, false, false));

        await using var orch = new MaintenanceOrchestratorService(profileDir, () => inst, () => profiles, lifecycle, autoRecovery, rcon);
        lifecycle.SetMaintenanceStartGuard(id => orch.IsInstanceStartBlocked(id));
        await orch.InitializeAndRecoverAsync();

        var backupSvc = new BackupService(profileDir, () => inst, lifecycle, () => true, orchestrator: orch);
        var fwMgr = new FrameworkManagerService(http);
        var pm = new PluginManagerService(http);

        await pm.InstallFromInspectionAsync(inst, await pm.InspectSourceAsync("org/coordmod"), updatePolicy: PluginUpdatePolicy.Automatic);
        publishV2 = true;

        // Start only inst-a; inst-b stays stopped
        await lifecycle.StartAsync(profA);
        await Task.Delay(80);
        Assert.Equal(InstanceLifecycleState.Ready, lifecycle.GetSnapshot("inst-a").State);
        Assert.Equal(InstanceLifecycleState.Stopped, lifecycle.GetSnapshot("inst-b").State);

        await using var autoUpdate = new PluginAutoUpdateService(() => inst, () => profiles, lifecycle, autoRecovery, rcon, fwMgr, pm, backupService: backupSvc, orchestrator: orch)
        {
            PostStartReadyTimeout = TimeSpan.FromSeconds(5),
            PostUpdateValidationTimeout = TimeSpan.FromSeconds(5),
            PostUpdateValidationPollInterval = TimeSpan.FromMilliseconds(50)
        };
        await autoUpdate.InitializeAndRecoverAsync();
        await autoUpdate.CheckAllPluginsAsync(isScheduled: false);

        // Kick off coordinated plugin update -> blocks cleanly at Validating
        var updateTask = autoUpdate.ProcessAutomaticQueueAsync();
        await Task.WhenAny(enteredValidating.Task, updateTask).WaitAsync(TimeSpan.FromSeconds(5));
        if (updateTask.IsCompleted) await updateTask;

        // While Validating (AFTER maintenance.lock released):
        // 1. AutoRecovery is suspended for inst-a
        Assert.True(autoRecovery.IsSuspendedForMaintenance("inst-a"));
        // 2. Concurrent incompatible Backup is blocked by orchestrator
        await Assert.ThrowsAnyAsync<Exception>(() => backupSvc.CreateBackupAsync(
            new CreateBackupRequest("BlockedBkp", "Test", BackupMode.Custom, BackupComponents.Extensions, BackupPortabilityMode.LocalProtected)));
        // 3. Unauthorized start of stopped inst-b is blocked cleanly by lifecycle guard
        await Assert.ThrowsAsync<InvalidOperationException>(() => lifecycle.StartAsync(profB));

        // Release RCON validation
        releaseValidating.SetResult();
        await updateTask;

        // Post-update assertions:
        Assert.False(autoRecovery.IsSuspendedForMaintenance("inst-a"));
        Assert.False(orch.IsBaseLockedForIncompatible(inst.BaseDirectory, MaintenanceOperationKind.Backup));
        Assert.Equal(InstanceLifecycleState.Ready, lifecycle.GetSnapshot("inst-a").State);
        Assert.Equal(InstanceLifecycleState.Stopped, lifecycle.GetSnapshot("inst-b").State);
        Assert.Contains(orch.GetSnapshot().History, h => h.Kind == MaintenanceOperationKind.PluginUpdate && h.State == MaintenanceOperationState.Completed);
        Assert.Equal(2, launcher.StartedCfgs.Count(c => c.Contains("inst-a"))); // Initial boot + single coordinated restart
    }

    [Fact(Timeout = 15000)]
    public async Task CoordinatedBatch_GroupsPluginAndWorkshopUpdates_IntoSingleStopRestartCycle()
    {
        var inst = PrepareInstallation();
        string profileDir = Path.Combine(root, "profile-batch");
        Directory.CreateDirectory(profileDir);

        var profA = MakeProfile("inst-a", 27811);
        var profB = MakeProfile("inst-b", 27812);
        InstanceLaunchProfile[] profiles = [profA, profB];

        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var rcon = new RconService(() => inst, lifecycle, new ScriptedRconClient((_, cmd) =>
            Task.FromResult<IReadOnlyList<string>>(cmd == "status"
                ? ["hostname : Lab", "players  : 0 humans, 0 bots (10 max)", "---------players--------", "  id     time ping loss      state   rate adr name", "#end"]
                : [])));
        using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => true);

        await using var orch = new MaintenanceOrchestratorService(profileDir, () => inst, () => profiles, lifecycle, autoRecovery, rcon);
        await orch.InitializeAndRecoverAsync();

        var executedOrder = new List<MaintenanceOperationKind>();
        orch.RegisterHandler(MaintenanceOperationKind.PluginUpdate, (_, _, _) =>
        {
            executedOrder.Add(MaintenanceOperationKind.PluginUpdate);
            return Task.FromResult(new MaintenanceHandlerResult(true, "Plugin atualizado em lote."));
        });
        orch.RegisterHandler(MaintenanceOperationKind.WorkshopUpdate, (_, _, _) =>
        {
            executedOrder.Add(MaintenanceOperationKind.WorkshopUpdate);
            return Task.FromResult(new MaintenanceHandlerResult(true, "Workshop atualizado em lote."));
        });

        await lifecycle.StartAsync(profA);
        await Task.Delay(70);

        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.WorkshopUpdate, MaintenanceOperationOrigin.Automatic, "WS Batch", inst.BaseDirectory, ["inst-a"], DeduplicationKey: "ws1"));
        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Automatic, "Plug Batch", inst.BaseDirectory, ["inst-a"], DeduplicationKey: "pl1"));

        var batches = orch.TryBuildCompatibleBatch();
        var batch = Assert.Single(batches);
        Assert.Equal(2, batch.Operations.Count);

        var res = await orch.ExecuteBatchAsync(batch);
        Assert.Equal(2, res.Count);
        Assert.All(res, r => Assert.Equal(MaintenanceOperationState.Completed, r.State));
        // Dependency order: PluginUpdate before WorkshopUpdate
        Assert.Equal([MaintenanceOperationKind.PluginUpdate, MaintenanceOperationKind.WorkshopUpdate], executedOrder);
        // inst-a started ONCE initially + ONCE after whole batch (NOT twice!); inst-b never started
        Assert.Equal(2, launcher.StartedCfgs.Count(c => c.Contains("inst-a")));
        Assert.DoesNotContain(launcher.StartedCfgs, c => c.Contains("inst-b"));
    }

    [Fact(Timeout = 15000)]
    public async Task OrchestratedPluginRollbackAndSchedulerIntegration_WorkSeamlessly()
    {
        var inst = PrepareInstallation();
        string profileDir = Path.Combine(root, "profile-sched");
        Directory.CreateDirectory(profileDir);

        var prof = MakeProfile("inst-a", 27821);
        InstanceLaunchProfile[] profiles = [prof];

        var (v1Zip, v1Sha) = BuildPluginZip("FragileCoord", "GOOD_V1");
        var (v2Zip, v2Sha) = BuildPluginZip("FragileCoord", "LOADING_V2");
        bool publishV2 = false;

        var http = new HttpClient(new RoutingHandler(req =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/repos/org/fragcoord")
                return JsonResp("""{"name":"fragcoord","owner":{"login":"org"},"description":"F","html_url":"https://github.com/org/fragcoord","language":"C#"}""");
            if (p == "/repos/org/fragcoord/releases")
            {
                return publishV2
                    ? JsonResp($$"""[{"tag_name":"1.2.0","prerelease":false,"draft":false,"published_at":"2026-12-07T00:00:00Z","assets":[{"name":"Frag-1.2.0.zip","browser_download_url":"https://github.com/org/fragcoord/releases/download/1.2.0/Frag-1.2.0.zip","size":{{v2Zip.Length}},"digest":"sha256:{{v2Sha}}"}]}]""")
                    : JsonResp($$"""[{"tag_name":"1.0.0","prerelease":false,"draft":false,"published_at":"2026-12-01T00:00:00Z","assets":[{"name":"Frag-1.0.0.zip","browser_download_url":"https://github.com/org/fragcoord/releases/download/1.0.0/Frag-1.0.0.zip","size":{{v1Zip.Length}},"digest":"sha256:{{v1Sha}}"}]}]""");
            }
            if (p.EndsWith("Frag-1.0.0.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v1Zip) };
            if (p.EndsWith("Frag-1.2.0.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v2Zip) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var rconClient = new ScriptedRconClient((_, cmd) => Task.FromResult<IReadOnlyList<string>>(cmd switch
        {
            "status" => ["hostname : Lab", "players  : 0 humans, 0 bots (10 max)", "---------players--------", "  id     time ping loss      state   rate adr name", "#end"],
            "meta version" => ["Metamod:Source version 2.0.0"],
            "meta list" => ["[01] CounterStrikeSharp (1.0.381)"],
            "css_plugins list" => ["  [#1:LOADING]: \"FragileCoord\" (1.2.0) by org"],
            _ => []
        }));

        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var rcon = new RconService(() => inst, lifecycle, rconClient);
        using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, _ => prof, () => true);

        await using var orch = new MaintenanceOrchestratorService(profileDir, () => inst, () => profiles, lifecycle, autoRecovery, rcon);
        await orch.InitializeAndRecoverAsync();

        var fwMgr = new FrameworkManagerService(http);
        var pm = new PluginManagerService(http);
        var installed = await pm.InstallFromInspectionAsync(inst, await pm.InspectSourceAsync("org/fragcoord"), updatePolicy: PluginUpdatePolicy.Automatic);
        publishV2 = true;

        await lifecycle.StartAsync(prof);
        await Task.Delay(70);

        await using var autoUpdate = new PluginAutoUpdateService(() => inst, () => profiles, lifecycle, autoRecovery, rcon, fwMgr, pm, orchestrator: orch)
        {
            PostStartReadyTimeout = TimeSpan.FromSeconds(3),
            PostUpdateValidationTimeout = TimeSpan.FromMilliseconds(250),
            PostUpdateValidationPollInterval = TimeSpan.FromMilliseconds(50)
        };
        await autoUpdate.InitializeAndRecoverAsync();
        await autoUpdate.CheckAllPluginsAsync(isScheduled: false);
        await autoUpdate.ProcessAutomaticQueueAsync();

        Assert.Equal("GOOD_V1", await File.ReadAllTextAsync(Path.Combine(installed.DirectoryPath, "FragileCoord.dll")));
        Assert.Contains(orch.GetSnapshot().History, h => h.Kind == MaintenanceOperationKind.PluginUpdate && h.State == MaintenanceOperationState.Quarantined);

        // Wait briefly for post-rollback restart to reach Ready before running ServerRestartIfEmpty
        var readySw = System.Diagnostics.Stopwatch.StartNew();
        while (readySw.Elapsed < TimeSpan.FromSeconds(2) && lifecycle.GetSnapshot("inst-a").State != InstanceLifecycleState.Ready)
            await Task.Delay(25);

        // Scheduler ServerRestartIfEmpty routed cleanly through orchestrator
        await using var scheduler = new AutomationSchedulerService(new AutomationStore(profileDir), autoRecovery, lifecycle, () => inst, () => profiles, () => true, rcon, orchestrator: orch);
        await scheduler.InitializeAsync(startTimer: false);
        var taskDef = new AutomationTaskDefinition(
            "t-restart", "Reiniciar se vazio", AutomationKind.ServerRestartIfEmpty, true,
            ScheduleMode.DailyTime, new TimeOnly(4, 0), [], 60, AutomationTargetScope.SpecificInstances, ["inst-a"],
            MissedTaskPolicy.Ignore, true, 0, true, null, null, null, null, null);
        await scheduler.UpsertTaskAsync(taskDef);
        var runRes = await scheduler.RunTaskNowAsync("t-restart");
        Assert.Equal(AutomationExecutionStatus.Succeeded, runRes.Status);
        Assert.Contains(orch.GetSnapshot().History, h => h.Kind == MaintenanceOperationKind.ScheduledRestart && h.State == MaintenanceOperationState.Completed);
    }
}
