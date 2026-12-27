using System.Net;
using System.Net.Http;
using System.Text;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Tests;

public sealed class Stage164CWorkshopUpdateTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage164c-lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public List<string[]> Invocations { get; } = [];
        public Func<IReadOnlyList<string>, Action<string>, int>? OnRun { get; set; }

        public Task<int> RunAsync(string executable, string workingDirectory, IReadOnlyList<string> args, Action<string> onOutput, CancellationToken token)
        {
            Invocations.Add([.. args]);
            int code = OnRun?.Invoke(args, onOutput) ?? 0;
            return Task.FromResult(code);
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
        private int pid = 43000;
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            var proc = new FakeManagedProcess(++pid);
            _ = Task.Run(async () => { await Task.Delay(20); proc.EmitReady(); });
            return proc;
        }
    }

    private sealed class FakePortProbe : IPortProbe { public bool IsPortInUse(int port) => false; }
    private sealed class FakeProcessInspector : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => null;
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class ScriptedRconClient(Func<int, string, Task<IReadOnlyList<string>>> handler) : IRconClient
    {
        public Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            handler(port, command);
    }

    private (Installation Inst, string ProfileDir, FakeProcessRunner Runner, InstanceLaunchProfile Profile) PrepareEnvironment()
    {
        string profileDir = Path.Combine(root, "profile-" + Guid.NewGuid().ToString("N")[..6]);
        string installRoot = Path.Combine(root, "install-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(installRoot);

        var runner = new FakeProcessRunner();
        var inst = new Installation(installRoot, runner, _ => Installation.FreshInstallRequiredBytes);
        inst.PrepareRoot();
        Directory.CreateDirectory(inst.SteamDirectory);
        File.WriteAllBytes(Path.Combine(inst.SteamDirectory, "steamcmd.exe"), [1, 2, 3, 4]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        File.WriteAllBytes(inst.Executable, [1, 2, 3, 4]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.ManifestPath)!);
        File.WriteAllText(inst.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"27459479\"\n}");
        File.WriteAllText(inst.OperationPath, "Concluída — Base verificada.");

        var entry = ProfileStore.NewInstance();
        entry["id"] = "lab-01";
        entry["name"] = "Lab 01";
        entry["config"]!["port"] = 27115;
        entry["config"]!["map"] = "workshop:3070244462";
        File.WriteAllText(Path.Combine(profileDir, "instances.json"), $$"""{"instances":[{{entry.ToJsonString()}}]}""");
        return (inst, profileDir, runner, ServerConfigGenerator.ExtractLaunchProfile(entry));
    }

    private static void SeedWorkshopVpk(Installation inst, string workshopId, string fileName = "map.vpk")
    {
        string dir = Path.Combine(MapCatalogService.GetWorkshopContentDirectory(inst.BaseDirectory), workshopId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, fileName), "vpk-data");
    }

    [Fact]
    public async Task CheckWorkshopAsync_AvoidsRedundantDownloadWhenUnchangedAndDetectsTimestampAndCollectionChanges()
    {
        var (inst, profileDir, runner, profile) = PrepareEnvironment();
        SeedWorkshopVpk(inst, "3070244462");

        long mapUnix = 1765000000;
        bool failApi = false;
        bool includeNewCollectionChild = false;

        using var http = new HttpClient(new RoutingHandler(req =>
        {
            if (failApi)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            string form = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            if (req.RequestUri!.AbsolutePath.Contains("GetCollectionDetails", StringComparison.OrdinalIgnoreCase))
            {
                string colJson = includeNewCollectionChild
                    ? """{"response":{"collectiondetails":[{"publishedfileid":"99990001","result":1,"children":[{"publishedfileid":"3070244462"},{"publishedfileid":"3070999999"}]}]}}"""
                    : """{"response":{"collectiondetails":[{"publishedfileid":"99990001","result":1,"children":[{"publishedfileid":"3070244462"}]}]}}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(colJson, Encoding.UTF8, "application/json") };
            }

            string json = $$"""
            {
              "response": {
                "publishedfiledetails": [
                  {"publishedfileid":"3070244462","result":1,"title":"Lab Aim","creator":"Mapper","file_size":102400,"time_updated":{{mapUnix}},"consumer_app_id":730,"file_type":0},
                  {"publishedfileid":"3070999999","result":1,"title":"New Collection Map","creator":"Mapper","file_size":204800,"time_updated":{{mapUnix}},"consumer_app_id":730,"file_type":0},
                  {"publishedfileid":"99990001","result":1,"title":"Lab Collection","creator":"Mapper","file_size":0,"time_updated":{{mapUnix}},"consumer_app_id":730,"file_type":2}
                ]
              }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }));

        var ws = new SteamWorkshopService(http, runner);
        await ws.SaveLibraryItemsAsync(inst.Root,
        [
            new WorkshopItemMetadata("3070244462", "Lab Aim", "Mapper", null, 102400, DateTimeOffset.FromUnixTimeSeconds(mapUnix), false, [], 730)
        ]);
        var rotStore = new MapRotationStore(profileDir);
        await rotStore.SaveRotationAsync(new InstanceMapRotation("lab-01", "workshop:3070244462", ["workshop:3070244462"], "99990001", true));

        var store = new ComponentUpdateStore();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, new AutoReadyLauncher(), new FakePortProbe(), new FakeProcessInspector());
        var svc = new WorkshopAutoUpdateService(profileDir, () => inst, () => [profile], lifecycle, store, ws, rotStore);

        // 1. Timestamps match + file on disk => UpToDate & 0 SteamCMD runs
        var up = await svc.CheckWorkshopAsync(inst);
        Assert.Equal(ComponentUpdateState.UpToDate, up.State);
        Assert.False(up.UpdatePending);
        Assert.Empty(runner.Invocations);

        // 2. Newer timestamp OR missing collection child => UpdateAvailable
        mapUnix += 3600;
        includeNewCollectionChild = true;
        var avail = await svc.CheckWorkshopAsync(inst);
        Assert.Equal(ComponentUpdateState.UpdateAvailable, avail.State);
        Assert.True(avail.UpdatePending);
        string pendingCsv = avail.ExtraMetadata!["pendingWorkshopIds"];
        Assert.Contains("3070244462", pendingCsv);
        Assert.Contains("3070999999", pendingCsv);

        // 3. Apply updates preserves rotations & downloads new child
        runner.OnRun = (args, onOut) =>
        {
            int idx = args.ToList().IndexOf("+workshop_download_item");
            string wid = args[idx + 2];
            SeedWorkshopVpk(inst, wid, "updated.vpk");
            onOut($"Success. Downloaded item {wid}");
            return 0;
        };

        var applyRes = await svc.ApplyWorkshopUpdatesAsync(inst, MaintenanceOperationOrigin.Manual);
        Assert.True(applyRes.Succeeded, applyRes.Summary);
        Assert.True(MapCatalogService.IsWorkshopItemInstalled(inst, "3070999999"));
        var rotAfter = await rotStore.GetRotationAsync("lab-01", "workshop:3070244462");
        Assert.Equal("99990001", rotAfter.WorkshopCollectionId);
        Assert.Contains("workshop:3070244462", rotAfter.Maps);

        // 4. Steam API error transitions cleanly to Failed with UpdatePending cleared and backoff
        failApi = true;
        var failed = await svc.CheckWorkshopAsync(inst);
        Assert.Equal(ComponentUpdateState.Failed, failed.State);
        Assert.False(failed.UpdatePending);
        Assert.NotNull(failed.BackoffUntilUtc);
    }

    [Fact]
    public async Task UnavailableWorkshopItem_RaisesWarningAlertWithoutDeletingLocalFilesOrBreakingRotations()
    {
        var (inst, profileDir, runner, profile) = PrepareEnvironment();
        SeedWorkshopVpk(inst, "3070244462", "keep-me.vpk");

        using var http = new HttpClient(new RoutingHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"response":{"publishedfiledetails":[{"publishedfileid":"3070244462","result":9}]}}""", Encoding.UTF8, "application/json")
            }));

        var ws = new SteamWorkshopService(http, runner);
        var rotStore = new MapRotationStore(profileDir);
        await rotStore.SaveRotationAsync(new InstanceMapRotation("lab-01", "workshop:3070244462", ["workshop:3070244462", "de_mirage"], null, true));
        var store = new ComponentUpdateStore();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, new AutoReadyLauncher(), new FakePortProbe(), new FakeProcessInspector());
        var svc = new WorkshopAutoUpdateService(profileDir, () => inst, () => [profile], lifecycle, store, ws, rotStore);

        var check = await svc.CheckWorkshopAsync(inst);
        Assert.Equal(ComponentCompatibilityState.Warning, check.CompatibilityState);
        Assert.Contains("3070244462", check.ExtraMetadata!["unavailableWorkshopIds"]);
        Assert.True(MapCatalogService.IsWorkshopItemInstalled(inst, "3070244462"));

        var rot = await rotStore.GetRotationAsync("lab-01", "workshop:3070244462");
        Assert.Contains("workshop:3070244462", rot.Maps);
    }

    [Fact]
    public async Task ActiveMapProtection_DefersWhenInstanceRunningDirectlyAndUpdatesCleanlyWhenOrchestrated()
    {
        var (inst, profileDir, runner, profile) = PrepareEnvironment();
        SeedWorkshopVpk(inst, "3070244462");

        long remoteUnix = 1766000000;
        using var http = new HttpClient(new RoutingHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"response\":{\"publishedfiledetails\":[{\"publishedfileid\":\"3070244462\",\"result\":1,\"title\":\"Lab Aim\",\"creator\":\"Mapper\",\"file_size\":102400,\"time_updated\":" + remoteUnix + ",\"consumer_app_id\":730,\"file_type\":0}]}}", Encoding.UTF8, "application/json")
            }));

        runner.OnRun = (args, onOut) =>
        {
            SeedWorkshopVpk(inst, "3070244462");
            onOut("Success. Downloaded item 3070244462");
            return 0;
        };

        var ws = new SteamWorkshopService(http, runner);
        var rotStore = new MapRotationStore(profileDir);
        var store = new ComponentUpdateStore();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, new AutoReadyLauncher(), new FakePortProbe(), new FakeProcessInspector());
        await lifecycle.StartAsync(profile);
        for (int i = 0; i < 40 && lifecycle.GetSnapshot("lab-01").State != InstanceLifecycleState.Ready; i++)
            await Task.Delay(25);

        // Without orchestrator while instance is actively running workshop:3070244462 => deferred safely, 0 downloads
        var directSvc = new WorkshopAutoUpdateService(
            profileDir, () => inst, () => [profile], lifecycle, store, ws, rotStore,
            customActiveMapProbe: (_, _) => Task.FromResult<string?>("workshop:3070244462"));
        await directSvc.CheckWorkshopAsync(inst);
        var deferred = await directSvc.ApplyWorkshopUpdatesAsync(inst, MaintenanceOperationOrigin.Manual, ["3070244462"]);
        Assert.False(deferred.Succeeded);
        Assert.Contains("em uso ativo", deferred.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(runner.Invocations);

        // With orchestrator => stops server safely, updates workshop item, and restarts cleanly
        using var rcon = new RconService(() => inst, lifecycle, new ScriptedRconClient((_, _) => Task.FromResult<IReadOnlyList<string>>([])));
        using var autoRec = new AutoRecoveryCoordinator(lifecycle, id => id == profile.Instance.Id ? profile : null, () => true);
        await using var orch = new MaintenanceOrchestratorService(profileDir, () => inst, () => [profile], lifecycle, autoRec, rcon);
        await orch.InitializeAndRecoverAsync();

        var orchestratedSvc = new WorkshopAutoUpdateService(
            profileDir, () => inst, () => [profile], lifecycle, store, ws, rotStore, orchestrator: orch);
        var ok = await orchestratedSvc.ApplyWorkshopUpdatesAsync(inst, MaintenanceOperationOrigin.Manual, ["3070244462"]);
        Assert.True(ok.Succeeded, ok.Summary);
        Assert.Single(runner.Invocations);
    }
}
