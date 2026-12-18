using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class Stage162AutoUpdateTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage162-lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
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

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(handler(request));
        }
    }

    private sealed class FakeManagedProcess : IManagedProcess
    {
        private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId { get; }
        public DateTimeOffset StartTimeUtc { get; } = DateTimeOffset.UtcNow;
        public bool HasExited { get; private set; }
        public int? ExitCode { get; private set; }
        public event Action<string, bool>? OutputLineReceived;
        public event Action<int?>? Exited;
        public FakeManagedProcess(int pid) => ProcessId = pid;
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
        public ProcessResourceMetrics? TryReadMetrics() => new(TimeSpan.FromMilliseconds(5), 32 * 1024 * 1024, 36 * 1024 * 1024);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class AutoReadyLauncher : IManagedProcessLauncher
    {
        private int nextPid = 12000;
        public List<string> StartHistory { get; } = [];
        public bool EmitReadyAutomatically { get; set; } = true;
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            var proc = new FakeManagedProcess(++nextPid);
            int cfgIdx = arguments.ToList().IndexOf("+servercfgfile");
            if (cfgIdx >= 0) StartHistory.Add(arguments[cfgIdx + 1]);
            if (EmitReadyAutomatically)
                _ = Task.Run(async () => { await Task.Delay(25); proc.EmitReady(); });
            return proc;
        }
    }

    private sealed class FakePortProbe : IPortProbe
    {
        public bool IsPortInUse(int port) => false;
    }

    private sealed class FakeProcessInspector : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => null;
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    private sealed class ScriptedRconClient(Func<int, string, CancellationToken, Task<IReadOnlyList<string>>> handler) : IRconClient
    {
        public Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            handler(port, command, cancellationToken);
    }

    private Installation PrepareInstallation(string? customRoot = null, long freeBytes = Installation.FreshInstallRequiredBytes)
    {
        string targetRoot = customRoot ?? root;
        Directory.CreateDirectory(targetRoot);
        var install = new Installation(targetRoot, freeSpaceProvider: _ => freeBytes);
        install.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "fake-cs2");
        Directory.CreateDirectory(Path.GetDirectoryName(install.ManifestPath)!);
        File.WriteAllText(install.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"20260001\"\n}\n");

        Directory.CreateDirectory(Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "metamod", "bin", "win64"));
        File.WriteAllText(Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "metamod", "bin", "win64", "server.dll"), "mm");
        File.WriteAllText(Path.Combine(install.BaseDirectory, "game", "csgo", "gameinfo.gi"), "Game csgo/addons/metamod");

        Directory.CreateDirectory(Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "bin", "win64"));
        File.WriteAllText(Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "bin", "win64", "counterstrikesharp.dll"), "css");
        return install;
    }

    private static InstanceLaunchProfile MakeProfile(string id, int port)
    {
        var entry = ProfileStore.NewInstance();
        entry["id"] = id;
        entry["name"] = "Lab " + id;
        entry["config"]!["port"] = port;
        return ServerConfigGenerator.ExtractLaunchProfile(entry);
    }

    private static (byte[] ZipBytes, string Sha256) BuildPluginZip(
        string pluginName,
        string dllMarker,
        string? defaultConfigJson = null,
        string? customCfgText = null)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var dllEntry = zip.CreateEntry($"addons/counterstrikesharp/plugins/{pluginName}/{pluginName}.dll");
            using (var s = dllEntry.Open())
                s.Write(Encoding.UTF8.GetBytes(dllMarker));

            if (defaultConfigJson is not null)
            {
                var cfgEntry = zip.CreateEntry($"addons/counterstrikesharp/configs/plugins/{pluginName}/{pluginName}.json");
                using (var s = cfgEntry.Open())
                    s.Write(Encoding.UTF8.GetBytes(defaultConfigJson));
            }

            if (customCfgText is not null)
            {
                var txtEntry = zip.CreateEntry($"addons/counterstrikesharp/configs/plugins/{pluginName}/{pluginName}.cfg");
                using (var s = txtEntry.Open())
                    s.Write(Encoding.UTF8.GetBytes(customCfgText));
            }
        }
        byte[] bytes = ms.ToArray();
        return (bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static HttpResponseMessage JsonResp(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public void ParseServerLoadStates_Regression_DistinguishesLoadingFromLoadedFailedAndUnknown()
    {
        string[] metaVer = ["Metamod:Source version 2.0.0-dev+1494"];
        string[] metaList = ["[01] CounterStrikeSharp (1.0.381) by Roflmuffin"];
        string[] cssPlugins =
        [
            "  [#1:LOADED]: \"InventorySimulator\" (3.8.4) by ianlucas",
            "  [#2:FAILED]: \"BrokenPlugin\" (1.0.0) by dev",
            "  [#3:LOADING]: \"RockTheVote\" (1.8.5) by abnerfs"
        ];

        var parsed = PluginManagerService.ParseServerLoadStates(metaVer, metaList, cssPlugins);

        Assert.Equal(PluginServerLoadState.ConfirmedLoaded, parsed["inventorysimulator"].State);
        Assert.Equal(PluginServerLoadState.FailedToLoad, parsed["brokenplugin"].State);
        Assert.Equal(PluginServerLoadState.Loading, parsed["rockthevote"].State);

        var rtvInfo = new InstalledPluginInfo(
            "css:rockthevote", "RockTheVote", "CounterStrikeSharp", "1.8.5", "abnerfs", "RTV",
            ["CounterStrikeSharp"], PluginSourceKind.GitHubRelease, "abnerfs/cs2-rockthevote", true,
            "C:\\temp\\rtv", false, null, parsed["rockthevote"].State, parsed["rockthevote"].Detail);

        Assert.Equal(PluginOperationalState.Loading, rtvInfo.OperationalState);
        Assert.Equal("A carregar", rtvInfo.OperationalStateLabel);
        Assert.Equal("A carregar no servidor", rtvInfo.ServerStateLabel);
        Assert.NotEqual("Carregado", rtvInfo.OperationalStateLabel);

        var unconfirmed = rtvInfo with { ServerLoadState = PluginServerLoadState.Unknown, ServerLoadDetail = "Sem RCON" };
        Assert.Equal("Estado desconhecido", unconfirmed.ServerStateLabel);
    }

    [Fact]
    public void VersionComparison_HandlesPrefixesSemVerHashesAndPreventsAutoDowngrade()
    {
        Assert.True(PluginSourceResolver.TryCompareVersionsSafely("v3.8.4", "3.8.4", out int eq));
        Assert.Equal(0, eq);

        Assert.True(PluginSourceResolver.TryCompareVersionsSafely("1.10.0", "v1.9.0", out int cmp));
        Assert.True(cmp > 0);

        Assert.True(PluginSourceResolver.TryCompareVersionsSafely("1.0.0+0fa7549", "1.0.0", out int sameBase));
        Assert.Equal(0, sameBase);

        Assert.False(PluginSourceResolver.TryCompareVersionsSafely("Desconhecida", "3.8.4", out _));
        Assert.False(PluginSourceResolver.TryCompareVersionsSafely("custom-branch", "1.0.0", out _));

        var sample = new InstalledPluginInfo(
            "css:inv", "InventorySimulator", "CounterStrikeSharp", "3.8.4", "ianlucas", "Desc",
            [], PluginSourceKind.GitHubRelease, "src", true, "C:\\temp", false, null,
            PluginServerLoadState.ConfirmedLoaded, "Loaded",
            GitHubRepository: "ianlucas/cs2-css-inventory-simulator", InstalledRelease: "3.8.4", LatestAvailableVersion: "3.8.3");
        Assert.False(sample.HasUpdateAvailable);
        Assert.False((sample with { LatestAvailableVersion = "Desconhecida" }).HasUpdateAvailable);
        Assert.True((sample with { LatestAvailableVersion = "3.8.5" }).HasUpdateAvailable);
    }

    [Fact]
    public async Task PoliciesAndSchedulerIntegration_RespectManualPinnedAutomaticAndNextCheckUtc()
    {
        var install = PrepareInstallation();
        var (v1Zip, v1Sha) = BuildPluginZip("AutoSample", "v100");
        var (v2Zip, v2Sha) = BuildPluginZip("AutoSample", "v110");
        bool publishV2 = false;

        var handler = new RoutingHandler(req =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/repos/org/auto-sample")
                return JsonResp("""{"name":"auto-sample","owner":{"login":"org"},"description":"Auto","html_url":"https://github.com/org/auto-sample","language":"C#"}""");
            if (p == "/repos/org/auto-sample/releases")
            {
                return publishV2
                    ? JsonResp($$"""[{"tag_name":"v1.1.0","prerelease":false,"draft":false,"published_at":"2026-12-07T00:00:00Z","assets":[{"name":"AutoSample-1.1.0.zip","browser_download_url":"https://github.com/org/auto-sample/releases/download/v1.1.0/AutoSample-1.1.0.zip","size":{{v2Zip.Length}},"digest":"sha256:{{v2Sha}}"}]},{"tag_name":"v1.0.0","prerelease":false,"draft":false,"published_at":"2026-12-01T00:00:00Z","assets":[{"name":"AutoSample-1.0.0.zip","browser_download_url":"https://github.com/org/auto-sample/releases/download/v1.0.0/AutoSample-1.0.0.zip","size":{{v1Zip.Length}},"digest":"sha256:{{v1Sha}}"}]}]""")
                    : JsonResp($$"""[{"tag_name":"v1.0.0","prerelease":false,"draft":false,"published_at":"2026-12-01T00:00:00Z","assets":[{"name":"AutoSample-1.0.0.zip","browser_download_url":"https://github.com/org/auto-sample/releases/download/v1.0.0/AutoSample-1.0.0.zip","size":{{v1Zip.Length}},"digest":"sha256:{{v1Sha}}"}]}]""");
            }
            if (p.EndsWith("AutoSample-1.0.0.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v1Zip) };
            if (p.EndsWith("AutoSample-1.1.0.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v2Zip) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var http = new HttpClient(handler);
        var fwMgr = new FrameworkManagerService(http);
        var pm = new PluginManagerService(http);
        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, _ => null, () => true);
        var time = new TestTimeProvider(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));
        var store = new PluginUpdateStore();

        var initialInspect = await pm.InspectSourceAsync("https://github.com/org/auto-sample");
        var installed = await pm.InstallFromInspectionAsync(install, initialInspect, updatePolicy: PluginUpdatePolicy.Manual);
        Assert.Equal("1.0.0", installed.DisplayVersion);

        publishV2 = true;

        await using var scheduler = new AutomationSchedulerService(new AutomationStore(root), autoRecovery, lifecycle, () => install, () => [], () => true, timeProvider: time);
        await using var autoUpdate = new PluginAutoUpdateService(() => install, () => [], lifecycle, autoRecovery, null, fwMgr, pm, store, timeProvider: time);
        scheduler.PeriodicTickAsync += autoUpdate.OnSchedulerTickAsync;

        await autoUpdate.InitializeAndRecoverAsync();
        await autoUpdate.UpdateSettingsAsync(60, onlyUpdateWhenEmptyOrStopped: true);

        // Startup tick skips re-check when NextCheckUtc is in the future
        int callsBefore = handler.Calls;
        await autoUpdate.OnSchedulerTickAsync(CancellationToken.None);
        Assert.Equal(callsBefore, handler.Calls);

        // Advance past 60m -> scheduled check detects v1.1.0, queues under Manual without overwriting v1.0.0 DLL
        time.Advance(TimeSpan.FromMinutes(61));
        await autoUpdate.OnSchedulerTickAsync(CancellationToken.None);

        var snap = autoUpdate.GetSnapshot();
        Assert.Single(snap.Queue, q => q.PluginName == "AutoSample" && q.TargetVersion == "1.1.0" && q.State == PluginUpdateQueueState.Available);
        Assert.Equal("v100", await File.ReadAllTextAsync(Path.Combine(installed.DirectoryPath, "AutoSample.dll")));

        // Calling CheckAllPluginsAsync again does NOT duplicate the queue item
        await autoUpdate.CheckAllPluginsAsync(isScheduled: false);
        Assert.Single(autoUpdate.GetSnapshot().Queue, q => q.PluginName == "AutoSample" && !q.State.IsTerminal());

        // Switching to Pinned preserves v1.0.0 and blocks automatic update
        await pm.PinSpecificVersionAsync(install, installed, null, await fwMgr.InspectAsync(install));
        await autoUpdate.ProcessAutomaticQueueAsync();
        Assert.Equal("v100", await File.ReadAllTextAsync(Path.Combine(installed.DirectoryPath, "AutoSample.dll")));

        // Switching to Automatic allows Check + ProcessAutomaticQueue to install v1.1.0 cleanly
        await pm.SetPluginUpdateSettingsAsync(install, installed, PluginUpdatePolicy.Automatic, false, pinnedVersion: null);
        await autoUpdate.CheckAllPluginsAsync(isScheduled: false);
        await autoUpdate.ProcessAutomaticQueueAsync();

        Assert.Equal("v110", await File.ReadAllTextAsync(Path.Combine(installed.DirectoryPath, "AutoSample.dll")));
        Assert.Contains(autoUpdate.GetSnapshot().History, h => h.PluginName == "AutoSample" && h.TargetVersion == "1.1.0");
    }

    [Fact]
    public async Task StoreRecoversBackupAndSanitizesSecrets()
    {
        var install = PrepareInstallation();
        var store = new PluginUpdateStore();
        var doc = new PluginUpdateStoreDocument(
            1,
            new PluginAutoUpdateSettings(CheckIntervalMinutes: 30),
            [
                new PluginUpdateQueueItem("q1", "css:demo", "Demo", "org/demo", "1.0.0", "1.1.0", "demo.zip", "https://example.com/demo.zip", null,
                    PluginUpdatePolicy.Manual, PluginUpdateQueueState.Failed, DateTimeOffset.UtcNow, 1, "rcon_password TopSecretPass!99", null, install.BaseDirectory)
            ],
            [],
            [
                new PluginUpdateHistoryEntry("h1", "css:demo", "Demo", "1.0.0", "1.1.0", DateTimeOffset.UtcNow, PluginUpdateOrigin.Manual, null, [],
                    TimeSpan.FromSeconds(1), "Falha sv_password MySecret123", null, false, null, "rcon_password SecretPwd!")
            ]);

        await store.SaveAsync(install.Root, doc);
        await store.SaveAsync(install.Root, doc); // Writes .bak

        await File.WriteAllTextAsync(PluginUpdateStore.GetStorePath(install.Root), "{broken-json");
        var recovered = await store.LoadAsync(install.Root);

        Assert.Equal(30, recovered.Settings.CheckIntervalMinutes);
        var qRec = Assert.Single(recovered.Queue);
        Assert.DoesNotContain("TopSecretPass!99", qRec.LastError ?? "");
        var hist = Assert.Single(recovered.History);
        Assert.DoesNotContain("MySecret123", hist.Result);
        Assert.DoesNotContain("SecretPwd!", hist.FailureReason ?? "");
    }

    [Fact]
    public async Task SafePreparation_RejectsLowDiskSpaceInvalidZipAndUsesExponentialBackoffWithoutQuarantine()
    {
        var install = PrepareInstallation(freeBytes: 5L * 1024 * 1024);
        var (v1Zip, v1Sha) = BuildPluginZip("BackoffMod", "v1");
        var (v2Zip, v2Sha) = BuildPluginZip("BackoffMod", "v2");
        int mode = 0; // 0 = serve v1/v2 ok, 1 = network 503, 2 = corrupt SHA
        bool publishV2 = false;

        var handler = new RoutingHandler(req =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/repos/org/backoff")
                return JsonResp("""{"name":"backoff","owner":{"login":"org"},"description":"B","html_url":"https://github.com/org/backoff","language":"C#"}""");
            if (p == "/repos/org/backoff/releases")
            {
                return publishV2
                    ? JsonResp($$"""[{"tag_name":"2.0.0","prerelease":false,"draft":false,"published_at":"2026-12-07T00:00:00Z","assets":[{"name":"BackoffMod-2.0.0.zip","browser_download_url":"https://github.com/org/backoff/releases/download/2.0.0/BackoffMod-2.0.0.zip","size":{{v2Zip.Length}},"digest":"sha256:{{v2Sha}}"}]}]""")
                    : JsonResp($$"""[{"tag_name":"1.0.0","prerelease":false,"draft":false,"published_at":"2026-12-01T00:00:00Z","assets":[{"name":"BackoffMod-1.0.0.zip","browser_download_url":"https://github.com/org/backoff/releases/download/1.0.0/BackoffMod-1.0.0.zip","size":{{v1Zip.Length}},"digest":"sha256:{{v1Sha}}"}]}]""");
            }
            if (p.EndsWith("BackoffMod-1.0.0.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v1Zip) };
            if (p.EndsWith("BackoffMod-2.0.0.zip", StringComparison.Ordinal))
            {
                if (mode == 1) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (mode == 2) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("not-matching-sha-zip")) };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v2Zip) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var http = new HttpClient(handler);
        var fwMgr = new FrameworkManagerService(http);
        var pm = new PluginManagerService(http);
        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, _ => null, () => true);
        long reportedFree = 5L * 1024 * 1024;
        var time = new TestTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));

        var initialInspect = await pm.InspectSourceAsync("org/backoff");
        await pm.InstallFromInspectionAsync(install, initialInspect, updatePolicy: PluginUpdatePolicy.Automatic);
        publishV2 = true;

        await using var autoUpdate = new PluginAutoUpdateService(() => install, () => [], lifecycle, autoRecovery, null, fwMgr, pm, freeSpaceProvider: () => reportedFree, timeProvider: time);
        await autoUpdate.InitializeAndRecoverAsync();
        await autoUpdate.CheckAllPluginsAsync(isScheduled: false);
        var q = Assert.Single(autoUpdate.GetSnapshot().Queue);

        // 1. Low disk space fails safely without touching live files or quarantining
        await autoUpdate.ApplyBatchAsync([q.Id], forceManualApply: true);
        var afterLowDisk = Assert.Single(autoUpdate.GetSnapshot().Queue);
        Assert.Equal(PluginUpdateQueueState.Failed, afterLowDisk.State);
        Assert.Contains("Espaço livre insuficiente", afterLowDisk.LastError);
        Assert.Empty(autoUpdate.GetSnapshot().Quarantine);

        // 2. Network 503 uses backoff (Failed + NextAttemptUtc) WITHOUT quarantine
        reportedFree = 500L * 1024 * 1024;
        mode = 1;
        await autoUpdate.ApplyBatchAsync([q.Id], forceManualApply: true);
        var afterHttpErr = Assert.Single(autoUpdate.GetSnapshot().Queue);
        Assert.Equal(PluginUpdateQueueState.Failed, afterHttpErr.State);
        Assert.NotNull(afterHttpErr.NextAttemptUtc);
        Assert.True(afterHttpErr.NextAttemptUtc > time.GetUtcNow());
        Assert.Empty(autoUpdate.GetSnapshot().Quarantine);

        // 3. SHA mismatch IS deterministic corruption -> quarantines immediately
        mode = 2;
        time.Advance(TimeSpan.FromMinutes(30));
        await autoUpdate.ApplyBatchAsync([q.Id], forceManualApply: true);
        var afterShaErr = Assert.Single(autoUpdate.GetSnapshot().Queue);
        Assert.Equal(PluginUpdateQueueState.Quarantined, afterShaErr.State);
        Assert.Single(autoUpdate.GetSnapshot().Quarantine);
    }

    [Fact]
    public async Task MaintenanceWindow_DefersWhenPlayersConnectedOrRconUnknown_RestartsOnlyPreviouslyActiveAndMergesConfigs()
    {
        var install = PrepareInstallation();
        var profActive = MakeProfile("inst-a", 27601);
        var profStopped = MakeProfile("inst-b", 27602);
        InstanceLaunchProfile[] profiles = [profActive, profStopped];

        var (v1Zip, v1Sha) = BuildPluginZip("LiveSample", "v100", "{\"KeepMe\":42,\"OldDefault\":1}", "// user cfg keep");
        var (v2Zip, v2Sha) = BuildPluginZip("LiveSample", "v200", "{\"KeepMe\":999,\"OldDefault\":2,\"NewFeature\":true}", "// overwrite attempt");
        bool publishV2 = false;

        var handler = new RoutingHandler(req =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/repos/org/livesample")
                return JsonResp("""{"name":"livesample","owner":{"login":"org"},"description":"L","html_url":"https://github.com/org/livesample","language":"C#"}""");
            if (p == "/repos/org/livesample/releases")
            {
                return publishV2
                    ? JsonResp($$"""[{"tag_name":"2.0.0","prerelease":false,"draft":false,"published_at":"2026-12-07T00:00:00Z","assets":[{"name":"LiveSample-2.0.0.zip","browser_download_url":"https://github.com/org/livesample/releases/download/2.0.0/LiveSample-2.0.0.zip","size":{{v2Zip.Length}},"digest":"sha256:{{v2Sha}}"}]}]""")
                    : JsonResp($$"""[{"tag_name":"1.0.0","prerelease":false,"draft":false,"published_at":"2026-12-01T00:00:00Z","assets":[{"name":"LiveSample-1.0.0.zip","browser_download_url":"https://github.com/org/livesample/releases/download/1.0.0/LiveSample-1.0.0.zip","size":{{v1Zip.Length}},"digest":"sha256:{{v1Sha}}"}]}]""");
            }
            if (p.EndsWith("LiveSample-1.0.0.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v1Zip) };
            if (p.EndsWith("LiveSample-2.0.0.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v2Zip) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        int playerScenario = 0; // 0 = 1 human, 1 = malformed RCON, 2 = 0 humans + 1 bot & LOADED
        var rconClient = new ScriptedRconClient((port, cmd, _) =>
        {
            if (cmd == "status")
            {
                if (playerScenario == 0)
                {
                    return Task.FromResult<IReadOnlyList<string>>(
                    [
                        "hostname : Lab",
                        "players  : 1 humans, 0 bots (10 max) (not hibernating)",
                        "---------players--------",
                        "  id     time ping loss      state   rate adr name",
                        "   1    01:00   12    0     active   1234 127.0.0.1 'Alice'",
                        "#end"
                    ]);
                }
                if (playerScenario == 1)
                    return Task.FromResult<IReadOnlyList<string>>(["partial unrecognized garbage output"]);

                return Task.FromResult<IReadOnlyList<string>>(
                [
                    "hostname : Lab",
                    "players  : 0 humans, 1 bots (10 max) (not hibernating)",
                    "---------players--------",
                    "  id     time ping loss      state   rate adr name",
                    "   0      BOT    0    0     active      0 'Bot'",
                    "#end"
                ]);
            }
            if (cmd == "meta version") return Task.FromResult<IReadOnlyList<string>>(["Metamod:Source version 2.0.0-dev+1494"]);
            if (cmd == "meta list") return Task.FromResult<IReadOnlyList<string>>(["[01] CounterStrikeSharp (1.0.381)"]);
            if (cmd == "css_plugins list") return Task.FromResult<IReadOnlyList<string>>(["  [#1:LOADED]: \"LiveSample\" (2.0.0) by org"]);
            return Task.FromResult<IReadOnlyList<string>>([]);
        });

        var http = new HttpClient(handler);
        var fwMgr = new FrameworkManagerService(http);
        var pm = new PluginManagerService(http);
        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var rcon = new RconService(() => install, lifecycle, rconClient);
        using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, id => profiles.FirstOrDefault(p => p.Instance.Id == id), () => true);

        await pm.InstallFromInspectionAsync(install, await pm.InspectSourceAsync("org/livesample"), updatePolicy: PluginUpdatePolicy.Automatic);
        publishV2 = true;

        await lifecycle.StartAsync(profActive);
        await Task.Delay(80);
        Assert.Equal(InstanceLifecycleState.Ready, lifecycle.GetSnapshot("inst-a").State);
        Assert.Equal(InstanceLifecycleState.Stopped, lifecycle.GetSnapshot("inst-b").State);

        await using var autoUpdate = new PluginAutoUpdateService(() => install, () => profiles, lifecycle, autoRecovery, rcon, fwMgr, pm)
        {
            PostStartReadyTimeout = TimeSpan.FromSeconds(5),
            PostUpdateValidationTimeout = TimeSpan.FromSeconds(5),
            PostUpdateValidationPollInterval = TimeSpan.FromMilliseconds(50)
        };
        await autoUpdate.InitializeAndRecoverAsync();
        await autoUpdate.CheckAllPluginsAsync(isScheduled: false);

        // 1. Human connected -> AwaitingMaintenance (do not stop inst-a!)
        int startsBefore = launcher.StartHistory.Count;
        await autoUpdate.ProcessAutomaticQueueAsync();
        Assert.Equal(PluginUpdateQueueState.AwaitingMaintenance, Assert.Single(autoUpdate.GetSnapshot().Queue).State);
        Assert.Equal(startsBefore, launcher.StartHistory.Count);

        // 2. Malformed RCON status -> AwaitingMaintenance (never assumes 0 players)
        playerScenario = 1;
        await autoUpdate.ProcessAutomaticQueueAsync();
        var deferredUnknown = Assert.Single(autoUpdate.GetSnapshot().Queue);
        Assert.Equal(PluginUpdateQueueState.AwaitingMaintenance, deferredUnknown.State);
        Assert.Contains("desconhecida", deferredUnknown.DeferReason);

        // 3. Confirmed 0 humans -> stops inst-a, applies update, preserves KeepMe=42 + adds NewFeature=true, restarts ONLY inst-a, validates LOADED
        playerScenario = 2;
        await autoUpdate.ProcessAutomaticQueueAsync();

        var qAfter = Assert.Single(autoUpdate.GetSnapshot().Queue);
        Assert.Equal(PluginUpdateQueueState.Completed, qAfter.State);
        Assert.Equal(InstanceLifecycleState.Ready, lifecycle.GetSnapshot("inst-a").State);
        Assert.Equal(InstanceLifecycleState.Stopped, lifecycle.GetSnapshot("inst-b").State);
        Assert.DoesNotContain(launcher.StartHistory, c => c.Contains("inst-b", StringComparison.OrdinalIgnoreCase));

        string cfgJsonPath = Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "configs", "plugins", "LiveSample", "LiveSample.json");
        var merged = JsonNode.Parse(await File.ReadAllTextAsync(cfgJsonPath))!.AsObject();
        Assert.Equal(42, merged["KeepMe"]!.GetValue<int>());
        Assert.True(merged["NewFeature"]!.GetValue<bool>());

        string cfgTextPath = Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "configs", "plugins", "LiveSample", "LiveSample.cfg");
        Assert.Equal("// user cfg keep", await File.ReadAllTextAsync(cfgTextPath));
    }

    [Fact]
    public async Task FailedPostUpdateLoad_TriggersAutomaticRollbackAndQuarantinesBrokenVersion()
    {
        var install = PrepareInstallation();
        var prof = MakeProfile("inst-rb", 27611);
        InstanceLaunchProfile[] profiles = [prof];

        var (v1Zip, v1Sha) = BuildPluginZip("FragileMod", "GOOD_V1", "{\"UserVal\":77}");
        var (v2Zip, v2Sha) = BuildPluginZip("FragileMod", "BROKEN_V2", "{\"UserVal\":1,\"Added\":true}");
        bool publishV2 = false;

        var handler = new RoutingHandler(req =>
        {
            string p = req.RequestUri!.AbsolutePath;
            if (p == "/repos/org/fragile")
                return JsonResp("""{"name":"fragile","owner":{"login":"org"},"description":"F","html_url":"https://github.com/org/fragile","language":"C#"}""");
            if (p == "/repos/org/fragile/releases")
            {
                return publishV2
                    ? JsonResp($$"""[{"tag_name":"1.2.0","prerelease":false,"draft":false,"published_at":"2026-12-07T00:00:00Z","assets":[{"name":"FragileMod-1.2.0.zip","browser_download_url":"https://github.com/org/fragile/releases/download/1.2.0/FragileMod-1.2.0.zip","size":{{v2Zip.Length}},"digest":"sha256:{{v2Sha}}"}]}]""")
                    : JsonResp($$"""[{"tag_name":"1.0.0","prerelease":false,"draft":false,"published_at":"2026-12-01T00:00:00Z","assets":[{"name":"FragileMod-1.0.0.zip","browser_download_url":"https://github.com/org/fragile/releases/download/1.0.0/FragileMod-1.0.0.zip","size":{{v1Zip.Length}},"digest":"sha256:{{v1Sha}}"}]}]""");
            }
            if (p.EndsWith("FragileMod-1.0.0.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v1Zip) };
            if (p.EndsWith("FragileMod-1.2.0.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(v2Zip) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var rconClient = new ScriptedRconClient((_, cmd, _) => cmd switch
        {
            "status" => Task.FromResult<IReadOnlyList<string>>(
            [
                "hostname : Lab",
                "players  : 0 humans, 0 bots (10 max)",
                "---------players--------",
                "  id     time ping loss      state   rate adr name",
                "#end"
            ]),
            "meta version" => Task.FromResult<IReadOnlyList<string>>(["Metamod:Source version 2.0.0"]),
            "meta list" => Task.FromResult<IReadOnlyList<string>>(["[01] CounterStrikeSharp (1.0.381)"]),
            "css_plugins list" => Task.FromResult<IReadOnlyList<string>>(["  [#1:LOADING]: \"FragileMod\" (1.2.0) by org"]),
            _ => Task.FromResult<IReadOnlyList<string>>([])
        });

        var http = new HttpClient(handler);
        var fwMgr = new FrameworkManagerService(http);
        var pm = new PluginManagerService(http);
        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var rcon = new RconService(() => install, lifecycle, rconClient);
        using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, _ => prof, () => true);

        var installed = await pm.InstallFromInspectionAsync(install, await pm.InspectSourceAsync("org/fragile"), updatePolicy: PluginUpdatePolicy.Automatic);
        publishV2 = true;

        await lifecycle.StartAsync(prof);
        await Task.Delay(80);

        await using var autoUpdate = new PluginAutoUpdateService(() => install, () => profiles, lifecycle, autoRecovery, rcon, fwMgr, pm)
        {
            PostStartReadyTimeout = TimeSpan.FromSeconds(3),
            PostUpdateValidationTimeout = TimeSpan.FromMilliseconds(250),
            PostUpdateValidationPollInterval = TimeSpan.FromMilliseconds(50)
        };
        await autoUpdate.InitializeAndRecoverAsync();
        await autoUpdate.CheckAllPluginsAsync(isScheduled: false);
        await autoUpdate.ProcessAutomaticQueueAsync();

        // Rolled back DLL and metadata back to 1.0.0!
        Assert.Equal("GOOD_V1", await File.ReadAllTextAsync(Path.Combine(installed.DirectoryPath, "FragileMod.dll")));
        var afterScan = Assert.Single(await pm.ScanPluginsAsync(install, await fwMgr.InspectAsync(install)));
        Assert.Equal("1.0.0", afterScan.DisplayVersion);

        var snap = autoUpdate.GetSnapshot();
        Assert.Contains(snap.Queue, q => q.PluginName == "FragileMod" && q.State == PluginUpdateQueueState.Quarantined);
        Assert.Contains(snap.History, h => h.PluginName == "FragileMod" && h.RollbackTriggered && (h.RollbackResult ?? "").Contains("restaurada", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(snap.Quarantine, qr => qr.PluginName == "FragileMod" && qr.Version == "1.2.0" && !qr.ManuallyReauthorized);

        var annotated = Assert.Single(autoUpdate.AnnotatePlugins([afterScan]));
        Assert.True(annotated.IsQuarantined);

        await autoUpdate.ProcessAutomaticQueueAsync();
        Assert.DoesNotContain(snap.History, h => h.Result.Contains("Concluída", StringComparison.OrdinalIgnoreCase));

        await autoUpdate.ClearQuarantineAsync(afterScan.Id, "1.2.0");
        Assert.False(Assert.Single(autoUpdate.AnnotatePlugins([afterScan])).IsQuarantined);
    }

    [Fact]
    public async Task InitializeAndRecoverAsync_RestoresSnapshotFromInterruptedUpdatingAndResetsDownloading()
    {
        var install = PrepareInstallation();
        var (v1Zip, _) = BuildPluginZip("CrashMod", "SNAPSHOT_V1");
        var pm = new PluginManagerService(new HttpClient(new RoutingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        var fwMgr = new FrameworkManagerService(new HttpClient(new RoutingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var autoRecovery = new AutoRecoveryCoordinator(lifecycle, _ => null, () => true);

        string v1Path = Path.Combine(root, "CrashMod-1.0.0.zip");
        await File.WriteAllBytesAsync(v1Path, v1Zip);
        var installed = await pm.ImportFromZipAsync(install, v1Path, PluginSourceKind.LocalZip, "org/crash@1.0.0");

        string snapDir = Path.Combine(install.Root, "extensions-backups", "crash-snap");
        ArchiveSecurity.CopyDirectorySafely(installed.DirectoryPath, snapDir);
        await File.WriteAllTextAsync(Path.Combine(installed.DirectoryPath, "CrashMod.dll"), "PARTIAL_CORRUPT");

        string stagingDir = Path.Combine(install.Root, "extensions-staging", "upd-orphan123");
        Directory.CreateDirectory(stagingDir);
        await File.WriteAllTextAsync(Path.Combine(stagingDir, "leftover.tmp"), "junk");

        var store = new PluginUpdateStore();
        await store.SaveAsync(install.Root, new PluginUpdateStoreDocument(
            1,
            new PluginAutoUpdateSettings(),
            [
                new PluginUpdateQueueItem("q-upd", installed.Id, installed.Name, "org/crash", "1.0.0", "1.1.0",
                    "CrashMod-1.1.0.zip", "https://example.com/1.1.0.zip", null, PluginUpdatePolicy.Automatic,
                    PluginUpdateQueueState.Updating, DateTimeOffset.UtcNow, 0, null, null, install.BaseDirectory,
                    SnapshotDirectory: snapDir, StagingDirectory: stagingDir),
                new PluginUpdateQueueItem("q-dl", "css:other", "Other", "org/other", "1.0.0", "1.1.0",
                    "Other.zip", "https://example.com/other.zip", null, PluginUpdatePolicy.Manual,
                    PluginUpdateQueueState.Downloading, DateTimeOffset.UtcNow, 0, null, null, install.BaseDirectory)
            ],
            [],
            []));

        await using var autoUpdate = new PluginAutoUpdateService(() => install, () => [], lifecycle, autoRecovery, null, fwMgr, pm, store);
        await autoUpdate.InitializeAndRecoverAsync();

        Assert.Equal("SNAPSHOT_V1", await File.ReadAllTextAsync(Path.Combine(installed.DirectoryPath, "CrashMod.dll")));
        Assert.False(Directory.Exists(stagingDir));

        var snap = autoUpdate.GetSnapshot();
        Assert.Equal(PluginUpdateQueueState.Restored, snap.Queue.First(q => q.Id == "q-upd").State);
        Assert.Equal(PluginUpdateQueueState.Available, snap.Queue.First(q => q.Id == "q-dl").State);
    }

    [Fact]
    public void ConfigMerger_FlagsStructuralConflictWithoutOverwritingUserValue()
    {
        Directory.CreateDirectory(root);
        string srcDir = Path.Combine(root, "src");
        string dstDir = Path.Combine(root, "dst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);

        File.WriteAllText(Path.Combine(srcDir, "cfg.json"), """{"Mode":{"Nested":1},"BrandNew":"ok"}""");
        File.WriteAllText(Path.Combine(dstDir, "cfg.json"), """{"Mode":"user-string"}""");

        var merge = PluginConfigMerger.MergeDirectoryPreservingCustomConfigs(srcDir, dstDir);

        Assert.NotEmpty(merge.Conflicts);
        var result = JsonNode.Parse(File.ReadAllText(Path.Combine(dstDir, "cfg.json")))!.AsObject();
        Assert.Equal("user-string", result["Mode"]!.GetValue<string>());
        Assert.Equal("ok", result["BrandNew"]!.GetValue<string>());
    }
}
