using System.Collections.Concurrent;
using System.Net;
using System.Text;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class MapsAndWorkshopTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "maps-lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    private Installation PrepareLabBase()
    {
        var install = new Installation(root, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        Directory.CreateDirectory(install.SteamDirectory);
        File.WriteAllText(Path.Combine(install.SteamDirectory, "steamcmd.exe"), "fake");
        Directory.CreateDirectory(MapCatalogService.GetOfficialAndCustomMapsDirectory(install.BaseDirectory));
        return install;
    }

    [Fact]
    public void ScansClassifiesFiltersAndProtectsOfficialOrActiveMaps()
    {
        var install = PrepareLabBase();
        string mapsDir = MapCatalogService.GetOfficialAndCustomMapsDirectory(install.BaseDirectory);
        File.WriteAllText(Path.Combine(mapsDir, "de_mirage.vpk"), "official");
        File.WriteAllText(Path.Combine(mapsDir, "de_mirage_vanity.vpk"), "ignore");
        File.WriteAllText(Path.Combine(mapsDir, "lobby_mapveto.vpk"), "ignore");
        File.WriteAllText(Path.Combine(mapsDir, "workshop_preview_ancient.vpk"), "ignore");
        File.WriteAllText(Path.Combine(mapsDir, "surf_utopia_custom.vpk"), "custom");

        string wsDir = Path.Combine(MapCatalogService.GetWorkshopContentDirectory(install.BaseDirectory), "3070290869");
        Directory.CreateDirectory(wsDir);
        File.WriteAllText(Path.Combine(wsDir, "aim_botz.vpk"), "workshop");

        var catalog = new MapCatalogService();
        var all = catalog.ScanMaps(install);

        Assert.Equal(3, all.Count);
        var official = Assert.Single(all, m => m.Id == "de_mirage");
        Assert.Equal(MapOrigin.Official, official.Origin);
        Assert.False(official.IsRemovable);

        var custom = Assert.Single(all, m => m.Id == "surf_utopia_custom");
        Assert.Equal(MapOrigin.Custom, custom.Origin);
        Assert.True(custom.IsRemovable);

        var ws = Assert.Single(all, m => m.WorkshopId == "3070290869");
        Assert.Equal(MapOrigin.Workshop, ws.Origin);
        Assert.Equal(MapAvailability.Available, ws.Availability);

        Assert.Single(MapCatalogService.FilterMaps(all, "utopia", MapOrigin.Custom));
        Assert.Empty(MapCatalogService.FilterMaps(all, "utopia", MapOrigin.Official));

        // Cannot remove official map
        Assert.Throws<InvalidOperationException>(() =>
            MapCatalogService.RemoveCustomOrWorkshopMap(install, official, new HashSet<string>()));

        // Cannot remove custom map used by active instance
        Assert.Throws<InvalidOperationException>(() =>
            MapCatalogService.RemoveCustomOrWorkshopMap(install, custom, new HashSet<string>(["surf_utopia_custom"], StringComparer.OrdinalIgnoreCase)));

        // Path traversal blocked
        var traversal = custom with { FullPath = Path.Combine(root, "outside.vpk") };
        File.WriteAllText(traversal.FullPath!, "keep");
        Assert.Throws<UnauthorizedAccessException>(() =>
            MapCatalogService.RemoveCustomOrWorkshopMap(install, traversal, new HashSet<string>()));
        Assert.True(File.Exists(traversal.FullPath));

        // Safe removal of unused custom map works without touching official map
        MapCatalogService.RemoveCustomOrWorkshopMap(install, custom, new HashSet<string>());
        Assert.False(File.Exists(custom.FullPath!));
        Assert.True(File.Exists(official.FullPath!));

        // Parse confirmed map from RCON status / status_json
        Assert.Equal("de_inferno", MapCatalogService.TryParseConfirmedMapFromStatus(["loaded spawngroup(  1) : de_inferno"]));
        Assert.Equal("de_nuke", MapCatalogService.TryParseConfirmedMapFromStatus(["""{"server":{"map":"de_nuke"}}"""]));
        Assert.Null(MapCatalogService.TryParseConfirmedMapFromStatus(["unknown output"]));
    }

    [Fact]
    public async Task ValidatesWorkshopUrlsFetchesCollectionMetadataAndHandlesDownloadFailureCancelDuplicate()
    {
        Assert.Equal("3070290869", SteamWorkshopService.ParseWorkshopInput("3070290869"));
        Assert.Equal("3070290869", SteamWorkshopService.ParseWorkshopInput("https://steamcommunity.com/sharedfiles/filedetails/?id=3070290869&searchtext=aim"));
        Assert.Throws<ArgumentException>(() => SteamWorkshopService.ParseWorkshopInput("https://evil.example.com/sharedfiles/filedetails/?id=3070290869"));
        Assert.Throws<ArgumentException>(() => SteamWorkshopService.ParseWorkshopInput("file:///C:/test?id=3070290869"));
        Assert.Throws<ArgumentException>(() => SteamWorkshopService.ParseWorkshopInput("01234"));
        Assert.Throws<ArgumentException>(() => SteamWorkshopService.ParseWorkshopInput("../3070290869"));

        var handler = new FakeWorkshopHttpHandler();
        var http = new HttpClient(handler);
        var install = PrepareLabBase();

        // 1. Collection metadata fetch & persistence
        var wsService = new SteamWorkshopService(http);
        var meta = await wsService.FetchMetadataAsync("https://steamcommunity.com/sharedfiles/filedetails/?id=3074033432");
        Assert.Equal(2, meta.Count);
        Assert.True(meta[0].IsCollection);
        Assert.Equal(["3070290869"], meta[0].ChildrenIds);
        Assert.Equal("Aim Lab Map", meta[1].Title);
        Assert.Equal("76561198000000001", meta[1].Author);

        await wsService.SaveLibraryItemsAsync(install.Root, meta);
        var loadedLib = await wsService.LoadLibraryAsync(install.Root);
        Assert.Equal(2, loadedLib.Count);

        // Wrong AppID rejected (e.g. AppID 440 TF2)
        await Assert.ThrowsAsync<InvalidDataException>(() => wsService.FetchMetadataAsync("999999"));

        // 2. Download success, duplicate prevention, failure and cancellation
        var gateRunner = new ControllableWorkshopRunner();
        var dlService = new SteamWorkshopService(http, gateRunner);

        var t1 = dlService.DownloadOrUpdateAsync(install, "3070290869");
        await gateRunner.Started.Task;
        await Assert.ThrowsAsync<InvalidOperationException>(() => dlService.DownloadOrUpdateAsync(install, "3070290869"));
        gateRunner.CompleteSuccess(install.BaseDirectory, "3070290869");
        var r1 = await t1;
        Assert.Equal(WorkshopOperationState.Completed, r1.State);

        var failService = new SteamWorkshopService(http, new FailingRunner());
        var rFail = await failService.DownloadOrUpdateAsync(install, "3070290868");
        Assert.Equal(WorkshopOperationState.Failed, rFail.State);

        var cancelService = new SteamWorkshopService(http, new CancellingRunner());
        var rCancel = await cancelService.DownloadOrUpdateAsync(install, "3070290867");
        Assert.Equal(WorkshopOperationState.Cancelled, rCancel.State);
    }

    [Fact]
    public async Task MapRotationStorePersistsIsolatesInstancesAndValidatesAvailability()
    {
        var store = new MapRotationStore(root);
        IReadOnlyCollection<string> available = ["de_mirage", "de_dust2", "de_inferno", "workshop:3070290869"];

        var rotA = new InstanceMapRotation("inst-a", "de_mirage", ["de_mirage", "de_inferno", "de_mirage"], "3074033432", true);
        var savedA = await store.SaveRotationAsync(rotA, available);
        Assert.Equal(["de_mirage", "de_inferno"], savedA.Maps);
        Assert.Equal("de_inferno", MapRotationStore.GetNextMap(savedA, "de_mirage"));
        Assert.Equal("de_mirage", MapRotationStore.GetNextMap(savedA, "de_inferno"));

        var rotB = new InstanceMapRotation("inst-b", "de_dust2", ["de_dust2"], null, false);
        await store.SaveRotationAsync(rotB, available);

        // Reload and verify isolation between instances A and B
        var reloadStore = new MapRotationStore(root);
        var loadedA = await reloadStore.GetRotationAsync("inst-a", "de_dust2");
        var loadedB = await reloadStore.GetRotationAsync("inst-b", "de_mirage");
        Assert.Equal("de_mirage", loadedA.InitialMap);
        Assert.Equal("3074033432", loadedA.WorkshopCollectionId);
        Assert.Equal("de_dust2", loadedB.InitialMap);
        Assert.Null(loadedB.WorkshopCollectionId);

        // Unavailable or invalid maps rejected
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.SaveRotationAsync(new InstanceMapRotation("inst-a", "de_mirage", ["de_nonexistent"], null, true), available));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.SaveRotationAsync(new InstanceMapRotation("inst-a", "de_mirage; quit", ["de_mirage"], null, true), available));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            store.SaveRotationAsync(new InstanceMapRotation("inst-a", "de_mirage", ["de_mirage"], "bad-col", true), available));

        // CFG & launch args integration
        var entry = ProfileStore.NewInstance();
        entry["id"] = "inst-a";
        var profile = ServerConfigGenerator.ExtractLaunchProfile(entry);
        string cfg = ServerConfigGenerator.BuildServerCfgContent(profile, "rcon123", savedA);
        Assert.Contains("mp_match_end_changelevel 1", cfg);
        Assert.Contains("mp_endmatch_votenextmap 0", cfg);
        Assert.Contains("nextlevel \"de_inferno\"", cfg);
        Assert.DoesNotContain("host_workshop_collection", cfg);

        var args = ServerConfigGenerator.BuildLaunchArguments(profile.Instance, "rcon123", savedA);
        Assert.Contains("+host_workshop_collection", args);
        Assert.Contains("3074033432", args);
    }

    [Fact]
    public void ParsesRealCs2StatusAndDetectsRuntimeWorkshopAndRotationReferences()
    {
        var install = PrepareLabBase();
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "fake-cs2");

        // 1. Real CS2 status spawngroup line must return 'de_mirage', never 'SV'
        Assert.Equal("de_mirage", MapCatalogService.TryParseConfirmedMapFromStatus(
        [
            "hostname : Laboratorio 01",
            "loaded spawngroup(  1)  : SV:  [1: de_mirage | main lump | mapload]",
            "loaded spawngroup(  2)  : SV:  [2: prefabs/misc/counterterrorist_team_intro | main lump | mapload | point_prefab]"
        ]));

        // 2. Real status_json with addon field returns 'workshop:<id>'
        Assert.Equal("workshop:3070452391", MapCatalogService.TryParseConfirmedMapFromStatus(
            ["""{"server":{"map":"aimtrainerbeta1","addon":"3070452391"}}"""]));

        // 3. Dual Workshop directory scan (SteamCMD content + cs2.exe runtime content)
        string runtimeWs = Path.Combine(MapCatalogService.GetCs2RuntimeWorkshopContentDirectory(install.BaseDirectory), "3070452391");
        Directory.CreateDirectory(runtimeWs);
        File.WriteAllText(Path.Combine(runtimeWs, "aimtrainerbeta1.vpk"), "ws-vpk");
        Assert.True(MapCatalogService.IsWorkshopItemInstalled(install, "3070452391"));

        var catalog = new MapCatalogService();
        var scanned = catalog.ScanMaps(install);
        var wsEntry = Assert.Single(scanned, m => m.WorkshopId == "3070452391");
        Assert.Equal(MapAvailability.Available, wsEntry.Availability);

        // 4. Rotation reference detection and active usage blocking (by Id, WorkshopId, or VPK filename)
        var rotations = new Dictionary<string, InstanceMapRotation>
        {
            ["lab-01"] = new("lab-01", "de_mirage", ["de_mirage", "workshop:3070452391"], null, true),
            ["lab-02"] = new("lab-02", "de_dust2", ["de_dust2"], null, true)
        };
        Assert.Equal(["lab-01"], MapCatalogService.FindRotationReferences(wsEntry, rotations));

        Assert.Throws<InvalidOperationException>(() =>
            MapCatalogService.RemoveCustomOrWorkshopMap(install, wsEntry, new HashSet<string>(["workshop:3070452391"], StringComparer.OrdinalIgnoreCase)));
        Assert.Throws<InvalidOperationException>(() =>
            MapCatalogService.RemoveCustomOrWorkshopMap(install, wsEntry, new HashSet<string>(["aimtrainerbeta1"], StringComparer.OrdinalIgnoreCase)));

        // Safe removal deletes both SteamCMD and CS2 runtime workshop directories
        string steamWs = Path.Combine(MapCatalogService.GetWorkshopContentDirectory(install.BaseDirectory), "3070452391");
        Directory.CreateDirectory(steamWs);
        File.WriteAllText(Path.Combine(steamWs, "aimtrainerbeta1.vpk"), "ws-vpk");
        MapCatalogService.RemoveCustomOrWorkshopMap(install, wsEntry, new HashSet<string>());
        Assert.False(Directory.Exists(runtimeWs));
        Assert.False(Directory.Exists(steamWs));
        Assert.False(MapCatalogService.IsWorkshopItemInstalled(install, "3070452391"));
    }

    [Fact]
    public async Task SupportsWorkshopInitialMapAndCleansUpInterruptedWorkshopDownloads()
    {
        var install = PrepareLabBase();
        var store = new MapRotationStore(root);
        IReadOnlyCollection<string> available = ["de_mirage", "de_inferno", "workshop:3070452391"];
        var rot = await store.SaveRotationAsync(
            new InstanceMapRotation("lab-01", "workshop:3070452391", ["workshop:3070452391", "de_inferno"], null, true),
            available);
        Assert.Equal("workshop:3070452391", rot.InitialMap);

        var cfgLines = MapRotationStore.BuildRotationCfgLines(rot);
        Assert.Contains("nextlevel \"de_inferno\"", cfgLines);

        // Next map is Workshop -> BuildRotationCfgLines must NOT emit nextlevel "workshop:..."
        var rotNextWs = new InstanceMapRotation("lab-01", "de_inferno", ["de_inferno", "workshop:3070452391"], null, true);
        Assert.DoesNotContain(MapRotationStore.BuildRotationCfgLines(rotNextWs), l => l.StartsWith("nextlevel ", StringComparison.Ordinal));

        var entry = ProfileStore.NewInstance();
        entry["id"] = "lab-01";
        var profile = ServerConfigGenerator.ExtractLaunchProfile(entry);
        var args = ServerConfigGenerator.BuildLaunchArguments(profile.Instance, "rcon123", rot);
        Assert.DoesNotContain("+map", args);
        int wsFlag = args.ToList().IndexOf("+host_workshop_map");
        Assert.True(wsFlag >= 0 && args[wsFlag + 1] == "3070452391");

        // Interrupted download cleans up downloads/730/<id> and temp/730/<id> while keeping valid content
        string validContent = Path.Combine(MapCatalogService.GetWorkshopContentDirectory(install.BaseDirectory), "3070452391");
        string partialDownload = Path.Combine(install.BaseDirectory, "steamapps", "workshop", "downloads", "730", "3070452391");
        string partialTemp = Path.Combine(install.BaseDirectory, "steamapps", "workshop", "temp", "730", "3070452391");
        Directory.CreateDirectory(validContent);
        File.WriteAllText(Path.Combine(validContent, "ok.vpk"), "keep");
        Directory.CreateDirectory(partialDownload);
        File.WriteAllText(Path.Combine(partialDownload, "part.bin"), "tmp");
        Directory.CreateDirectory(partialTemp);
        File.WriteAllText(Path.Combine(partialTemp, "tmp.bin"), "tmp");

        var cancelService = new SteamWorkshopService(new HttpClient(new FakeWorkshopHttpHandler()), new CancellingRunner());
        var cancelResult = await cancelService.DownloadOrUpdateAsync(install, "3070452391");
        Assert.Equal(WorkshopOperationState.Cancelled, cancelResult.State);
        Assert.False(Directory.Exists(partialDownload));
        Assert.False(Directory.Exists(partialTemp));
        Assert.True(File.Exists(Path.Combine(validContent, "ok.vpk")));
    }

    [Fact]
    public async Task LifecycleManagerAdvancesDynamicRotationAndWorkshopIntermissionIsolatedPerInstance()
    {
        var install = PrepareLabBase();
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "fake-cs2");

        var rotations = new Dictionary<string, InstanceMapRotation>
        {
            ["lab-01"] = new("lab-01", "de_mirage", ["de_mirage", "de_inferno", "workshop:3070452391"], null, true),
            ["lab-02"] = new("lab-02", "de_dust2", ["de_dust2", "de_nuke"], null, true)
        };

        var fakeRcon = new RecordingRconClient();
        var fakeLauncher = new FakeManagedLauncher();
        await using var mgr = new InstanceLifecycleManager(
            () => install,
            launcher: fakeLauncher,
            portProbe: new AlwaysFreePortProbe(),
            readinessTimeout: TimeSpan.FromSeconds(10),
            stopGracePeriod: TimeSpan.FromSeconds(1),
            resolveRotation: id => Task.FromResult<InstanceMapRotation?>(rotations[id]),
            rconClient: fakeRcon);

        var e1 = ProfileStore.NewInstance();
        e1["id"] = "lab-01";
        ((System.Text.Json.Nodes.JsonObject)e1["config"]!)["port"] = 27115;
        var p1 = ServerConfigGenerator.ExtractLaunchProfile(e1);

        var e2 = ProfileStore.NewInstance();
        e2["id"] = "lab-02";
        ((System.Text.Json.Nodes.JsonObject)e2["config"]!)["port"] = 27125;
        var p2 = ServerConfigGenerator.ExtractLaunchProfile(e2);

        await mgr.StartAsync(p1);
        await mgr.StartAsync(p2);

        var proc1 = fakeLauncher.Processes[0];
        var proc2 = fakeLauncher.Processes[1];

        proc1.Emit("SV:  64 player server started");
        proc1.Emit("Host activate: Loading (de_mirage)");
        proc2.Emit("SV:  64 player server started");
        proc2.Emit("Host activate: Loading (de_dust2)");

        await fakeRcon.WaitForCountAsync(2);
        Assert.Contains((27115, "nextlevel \"de_inferno\""), fakeRcon.Commands);
        Assert.Contains((27125, "nextlevel \"de_nuke\""), fakeRcon.Commands);

        // lab-01 advances to de_inferno -> next is workshop:3070452391 so nextlevel is cleared before intermission
        proc1.Emit("Host activate: Changelevel (de_inferno)");
        await fakeRcon.WaitForCountAsync(3);
        Assert.Equal((27115, "nextlevel \"\""), fakeRcon.Commands.Last());

        // Going to intermission triggers host_workshop_map 3070452391 on lab-01 ONLY
        proc1.Emit("Going to intermission...");
        await fakeRcon.WaitForCountAsync(4, TimeSpan.FromSeconds(5));
        Assert.Equal((27115, "host_workshop_map 3070452391"), fakeRcon.Commands.Last());
        Assert.DoesNotContain(fakeRcon.Commands, c => c.Port == 27125 && c.Command.Contains("3070452391"));

        // Loading Workshop addon mounts SV: addon + Host activate updates CurrentMap and sets nextlevel back to de_mirage
        proc1.Emit("SV:  addon='3070452391'");
        proc1.Emit("Host activate: Changelevel (aimtrainerbeta1)");
        await fakeRcon.WaitForCountAsync(5);
        Assert.Equal("workshop:3070452391", mgr.GetCurrentMap("lab-01"));
        Assert.Equal((27115, "nextlevel \"de_mirage\""), fakeRcon.Commands.Last());

        // Live RefreshRotation updates nextlevel immediately without affecting lab-02
        mgr.RefreshRotation("lab-02", new InstanceMapRotation("lab-02", "de_dust2", ["de_dust2", "de_ancient"], null, true));
        await fakeRcon.WaitForCountAsync(6);
        Assert.Equal((27125, "nextlevel \"de_ancient\""), fakeRcon.Commands.Last());

        proc1.TriggerExit(0);
        proc2.TriggerExit(0);
    }

    private sealed class FakeWorkshopHttpHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            string json;
            if (request.RequestUri!.AbsolutePath.Contains("GetCollectionDetails", StringComparison.Ordinal))
            {
                json = body.Contains("3074033432")
                    ? """{"response":{"collectiondetails":[{"result":1,"children":[{"publishedfileid":"3070290869"}]}]}}"""
                    : """{"response":{"collectiondetails":[{"result":1,"children":[]}]}}""";
            }
            else if (body.Contains("999999"))
            {
                json = """{"response":{"publishedfiledetails":[{"publishedfileid":"999999","result":1,"title":"TF2 Map","consumer_app_id":440}]}}""";
            }
            else if (body.Contains("3074033432"))
            {
                json = """{"response":{"publishedfiledetails":[{"publishedfileid":"3074033432","result":1,"title":"Comp Pack","creator":"76561198000000001","consumer_app_id":730,"file_type":2}]}}""";
            }
            else
            {
                json = """{"response":{"publishedfiledetails":[{"publishedfileid":"3070290869","result":1,"title":"Aim Lab Map","creator":"76561198000000001","preview_url":"https://steamuserimages-a.akamaihd.net/ugc/test.jpg","file_size":1048576,"time_updated":1730000000,"consumer_app_id":730,"file_type":0}]}}""";
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class ControllableWorkshopRunner : IProcessRunner
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<int> RunAsync(string executable, string directory, IReadOnlyList<string> arguments, Action<string> output, CancellationToken token)
        {
            Started.TrySetResult();
            output("Update state (0x61) downloading, progress: 50.00 (50 / 100)");
            return tcs.Task.WaitAsync(token);
        }

        public void CompleteSuccess(string baseDirectory, string workshopId)
        {
            string dir = Path.Combine(MapCatalogService.GetWorkshopContentDirectory(baseDirectory), workshopId);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "map.vpk"), "vpk-data");
            tcs.TrySetResult(0);
        }
    }

    private sealed class FailingRunner : IProcessRunner
    {
        public Task<int> RunAsync(string executable, string directory, IReadOnlyList<string> arguments, Action<string> output, CancellationToken token) =>
            Task.FromResult(1);
    }

    private sealed class CancellingRunner : IProcessRunner
    {
        public Task<int> RunAsync(string executable, string directory, IReadOnlyList<string> arguments, Action<string> output, CancellationToken token) =>
            throw new OperationCanceledException();
    }

    private sealed class AlwaysFreePortProbe : IPortProbe
    {
        public bool IsPortInUse(int port) => false;
    }

    private sealed class RecordingRconClient : IRconClient
    {
        private readonly ConcurrentQueue<(int Port, string Command)> commands = new();
        private readonly SemaphoreSlim signal = new(0);
        public IReadOnlyList<(int Port, string Command)> Commands => commands.ToArray();

        public Task<IReadOnlyList<string>> ExecuteAsync(
            string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            commands.Enqueue((port, command));
            signal.Release();
            return Task.FromResult<IReadOnlyList<string>>(["ok"]);
        }

        public async Task WaitForCountAsync(int expectedCount, TimeSpan? maxWait = null)
        {
            var deadline = DateTime.UtcNow + (maxWait ?? TimeSpan.FromSeconds(3));
            while (commands.Count < expectedCount)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero || !await signal.WaitAsync(remaining))
                    throw new TimeoutException($"Expected {expectedCount} RCON command(s), observed {commands.Count}.");
            }
        }
    }

    private sealed class FakeManagedLauncher : IManagedProcessLauncher
    {
        private int nextPid = 41000;
        public List<FakeManagedProcess> Processes { get; } = [];

        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            var proc = new FakeManagedProcess(++nextPid);
            Processes.Add(proc);
            return proc;
        }
    }

    private sealed class FakeManagedProcess(int pid) : IManagedProcess
    {
        private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId { get; } = pid;
        public DateTimeOffset StartTimeUtc { get; } = DateTimeOffset.UtcNow;
        public bool HasExited { get; private set; }
        public int? ExitCode { get; private set; }
        public event Action<string, bool>? OutputLineReceived;
        public event Action<int?>? Exited;

        public void Emit(string line, bool isError = false) => OutputLineReceived?.Invoke(line, isError);
        public void TriggerExit(int code)
        {
            if (HasExited) return;
            HasExited = true;
            ExitCode = code;
            exitTcs.TrySetResult();
            Exited?.Invoke(code);
        }

        public Task<bool> TryWriteLineAsync(string line, CancellationToken token = default) => Task.FromResult(true);
        public void KillTree() => TriggerExit(0);
        public Task WaitForExitAsync(CancellationToken token = default) => exitTcs.Task.WaitAsync(token);
        public ProcessResourceMetrics? TryReadMetrics() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
