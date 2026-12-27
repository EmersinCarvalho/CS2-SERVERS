using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Tests;

public sealed class Stage164BFrameworkUpdateTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage164b-lab-" + Guid.NewGuid().ToString("N"));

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
        private int pid = 42000;
        public int StartCount { get; private set; }
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            StartCount++;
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

    private static (byte[] Bytes, string Sha256) BuildZip(params (string EntryPath, string Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (entryPath, content) in files)
            {
                var entry = zip.CreateEntry(entryPath);
                using var s = entry.Open();
                s.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        byte[] bytes = ms.ToArray();
        string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return (bytes, sha);
    }

    private (Installation Inst, string ProfileDir, InstanceLaunchProfile Profile) PrepareBase(
        bool withMetamod = true,
        bool withCss = true,
        bool cssWithRuntime = true)
    {
        string profileDir = Path.Combine(root, "profile-" + Guid.NewGuid().ToString("N")[..6]);
        string installRoot = Path.Combine(root, "install-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(installRoot);

        var inst = new Installation(installRoot, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        inst.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        File.WriteAllBytes(inst.Executable, [1, 2, 3, 4]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.ManifestPath)!);
        File.WriteAllText(inst.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"27459479\"\n}");
        File.WriteAllText(inst.OperationPath, "Concluída — Base verificada.");

        string csgoDir = Path.Combine(inst.BaseDirectory, "game", "csgo");
        string addonsDir = Path.Combine(csgoDir, "addons");
        Directory.CreateDirectory(addonsDir);
        File.WriteAllText(Path.Combine(csgoDir, "gameinfo.gi"),
            withMetamod
                ? "\"GameInfo\"\n{\n\tSearchPaths\n\t{\n\t\tGame_LowViolence\tcsgo_lv\n\t\tGame\tcsgo/addons/metamod\n\t\tGame\tcsgo\n\t}\n}"
                : "\"GameInfo\"\n{\n\tSearchPaths\n\t{\n\t\tGame_LowViolence\tcsgo_lv\n\t\tGame\tcsgo\n\t}\n}");

        if (withMetamod)
        {
            Directory.CreateDirectory(Path.Combine(addonsDir, "metamod", "bin", "win64"));
            File.WriteAllBytes(Path.Combine(addonsDir, "metamod", "bin", "win64", "metamod.2.cs2.dll"), [1, 2]);
            File.WriteAllText(Path.Combine(addonsDir, "metamod.vdf"), "\"Plugin\" {}");
        }

        if (withCss)
        {
            Directory.CreateDirectory(Path.Combine(addonsDir, "counterstrikesharp", "bin", "win64"));
            File.WriteAllText(Path.Combine(addonsDir, "counterstrikesharp", "bin", "win64", "counterstrikesharp.dll"), "v1.0.380");
            Directory.CreateDirectory(Path.Combine(addonsDir, "counterstrikesharp", "configs"));
            File.WriteAllText(Path.Combine(addonsDir, "counterstrikesharp", "configs", "core.json"), """{"ServerLanguage":"pt-PT"}""");
            Directory.CreateDirectory(Path.Combine(addonsDir, "counterstrikesharp", "plugins", "MyCustomPlugin"));
            File.WriteAllText(Path.Combine(addonsDir, "counterstrikesharp", "plugins", "MyCustomPlugin", "MyCustomPlugin.dll"), "user-plugin");

            if (cssWithRuntime)
                Directory.CreateDirectory(Path.Combine(addonsDir, "counterstrikesharp", "dotnet", "host", "fxr"));
        }

        var extStateJson = withMetamod && withCss
            ? """{"MetamodSource":{"Version":"2.0.0.1494","PluginApiVersion":17,"InstalledAtUtc":"2026-12-01T00:00:00Z"},"CounterStrikeSharp":{"Version":"v1.0.380","PluginApiVersion":17,"InstalledAtUtc":"2026-12-01T00:00:00Z"}}"""
            : withMetamod
                ? """{"MetamodSource":{"Version":"2.0.0.1494","PluginApiVersion":17,"InstalledAtUtc":"2026-12-01T00:00:00Z"}}"""
                : "{}";
        File.WriteAllText(Path.Combine(inst.Root, "extensions-state.json"), extStateJson);

        var entry = ProfileStore.NewInstance();
        entry["id"] = "lab-01";
        entry["name"] = "Lab 01";
        entry["config"]!["port"] = 27115;
        File.WriteAllText(Path.Combine(profileDir, "instances.json"), $$"""{"instances":[{{entry.ToJsonString()}}]}""");
        return (inst, profileDir, ServerConfigGenerator.ExtractLaunchProfile(entry));
    }

    [Fact]
    public void DependencyCompatibilityEvaluator_ComparesVersionsAndDependencyChainAccurately()
    {
        Assert.True(DependencyCompatibilityEvaluator.CompareVersions("v1.0.381", "1.0.380") > 0);
        Assert.True(DependencyCompatibilityEvaluator.CompareVersions("2.0.0.1500", "2.0.0.1494") > 0);
        Assert.True(DependencyCompatibilityEvaluator.CompareVersions("2.0.0-beta.1", "2.0.0") < 0);
        Assert.True(DependencyCompatibilityEvaluator.IsNewerVersion("v1.0.380", "v1.0.381"));
        Assert.False(DependencyCompatibilityEvaluator.IsNewerVersion("v1.0.381", "v1.0.380"));

        Assert.True(DependencyCompatibilityEvaluator.IsDependentOn(ManagedComponentKind.CounterStrikeSharp, ManagedComponentKind.MetamodSource));
        Assert.True(DependencyCompatibilityEvaluator.IsDependentOn(ManagedComponentKind.CounterStrikeSharp, ManagedComponentKind.Cs2Base));
        Assert.True(DependencyCompatibilityEvaluator.IsDependentOn(ManagedComponentKind.Plugins, ManagedComponentKind.CounterStrikeSharp));
        Assert.True(DependencyCompatibilityEvaluator.IsDependentOn(ManagedComponentKind.Cs2Fixes, ManagedComponentKind.MetamodSource));
        Assert.False(DependencyCompatibilityEvaluator.IsDependentOn(ManagedComponentKind.Cs2Fixes, ManagedComponentKind.CounterStrikeSharp));
    }

    [Fact]
    public async Task FrameworkCheck_UsesETag304CacheAndDetectsCssRuntimeVariant()
    {
        var (inst, profileDir, profile) = PrepareBase(withMetamod: true, withCss: true, cssWithRuntime: false);
        int callCount = 0;

        using var http = new HttpClient(new RoutingHandler(req =>
        {
            callCount++;
            string path = req.RequestUri!.AbsolutePath;
            if (req.Headers.IfNoneMatch.Any(t => t.Tag == "\"etag-1\""))
                return new HttpResponseMessage(HttpStatusCode.NotModified);

            string json;
            if (path.EndsWith("/roflmuffin/CounterStrikeSharp/releases/latest", StringComparison.Ordinal))
            {
                json = """
                {
                  "tag_name": "v1.0.381",
                  "assets": [
                    {"name":"counterstrikesharp-windows-v1.0.381.zip","browser_download_url":"https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v1.0.381/counterstrikesharp-windows-v1.0.381.zip"},
                    {"name":"counterstrikesharp-with-runtime-windows-v1.0.381.zip","browser_download_url":"https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v1.0.381/counterstrikesharp-with-runtime-windows-v1.0.381.zip"}
                  ]
                }
                """;
            }
            else if (path.Contains("/alliedmodders/metamod-source/releases", StringComparison.Ordinal))
            {
                json = """
                [{"tag_name":"2.0.0.1494","draft":false,"prerelease":false,"assets":[{"name":"mmsource-2.0.0-git1494-windows.zip","browser_download_url":"https://github.com/alliedmodders/metamod-source/releases/download/2.0.0.1494/mmsource-2.0.0-git1494-windows.zip"}]}]
                """;
            }
            else if (path.EndsWith("/Source2ZE/CS2Fixes/releases/latest", StringComparison.Ordinal))
            {
                json = """{"tag_name":"1.8","assets":[{"name":"cs2fixes-windows.zip","browser_download_url":"https://github.com/Source2ZE/CS2Fixes/releases/download/1.8/cs2fixes-windows.zip"}]}""";
            }
            else
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            resp.Headers.ETag = new EntityTagHeaderValue("\"etag-1\"");
            return resp;
        }));

        var fw = new FrameworkManagerService(http, systemDotNetRuntimeDetector: () => true);
        var store = new ComponentUpdateStore();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, new AutoReadyLauncher(), new FakePortProbe(), new FakeProcessInspector());
        var svc = new FrameworkAutoUpdateService(profileDir, () => inst, () => [profile], lifecycle, store, fw);

        var first = await svc.CheckAllFrameworksAsync(inst);
        var cssRec = first.First(c => c.ComponentKind == ManagedComponentKind.CounterStrikeSharp);
        Assert.Equal(ComponentUpdateState.UpdateAvailable, cssRec.State);
        Assert.Equal("WithoutRuntime", cssRec.ExtraMetadata!["cssRuntimeVariant"]);

        // Second check hits ETag 304 cache
        await svc.CheckAllFrameworksAsync(inst);
        var stats = fw.GetHttpStats();
        Assert.True(stats.CacheHits304 >= 3, $"Expected >=3 304 cache hits, got {stats.CacheHits304}");
    }

    [Fact]
    public async Task FrameworkCheck_BlocksMetamodPlapiMismatchAndHandlesRateLimit()
    {
        var (inst, profileDir, profile) = PrepareBase(withMetamod: true, withCss: true);
        bool triggerRateLimit = false;
        string plapiHeader = Convert.ToBase64String(Encoding.UTF8.GetBytes("#define METAMOD_PLAPI_VERSION 18\n"));
        string oldPlapiHeader = Convert.ToBase64String(Encoding.UTF8.GetBytes("#define METAMOD_PLAPI_VERSION 17\n"));

        using var http = new HttpClient(new RoutingHandler(req =>
        {
            if (triggerRateLimit)
            {
                var rl = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                return rl;
            }
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/roflmuffin/CounterStrikeSharp/releases/latest", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tag_name":"v1.0.390","assets":[{"name":"counterstrikesharp-with-runtime-windows-v1.0.390.zip","browser_download_url":"https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v1.0.390/counterstrikesharp-with-runtime-windows-v1.0.390.zip"}]}""", Encoding.UTF8, "application/json") };
            if (path.Contains("/libraries/metamod-source", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"sha":"mm-new-sha"}""", Encoding.UTF8, "application/json") };
            if (path.Contains("ISmmPluginExt.h", StringComparison.Ordinal))
            {
                string refQ = req.RequestUri.Query;
                string hdr = refQ.Contains("mm-new-sha") ? plapiHeader : oldPlapiHeader;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"content":"{{hdr}}"}""", Encoding.UTF8, "application/json") };
            }
            if (path.Contains("/alliedmodders/metamod-source/releases", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"tag_name":"2.0.0.1494","draft":false,"prerelease":false,"assets":[{"name":"mmsource-2.0.0-git1494-windows.zip","browser_download_url":"https://github.com/alliedmodders/metamod-source/releases/download/2.0.0.1494/mmsource-2.0.0-git1494-windows.zip"}]}]""", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var fw = new FrameworkManagerService(http);
        var store = new ComponentUpdateStore();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, new AutoReadyLauncher(), new FakePortProbe(), new FakeProcessInspector());
        var svc = new FrameworkAutoUpdateService(profileDir, () => inst, () => [profile], lifecycle, store, fw);

        var res = await svc.CheckAllFrameworksAsync(inst);
        var cssRec = res.First(c => c.ComponentKind == ManagedComponentKind.CounterStrikeSharp);
        Assert.Equal(ComponentUpdateState.Incompatible, cssRec.State);
        Assert.Equal(ComponentCompatibilityState.Incompatible, cssRec.CompatibilityState);
        Assert.Contains("PLAPI 18", cssRec.CompatibilityDetail ?? "");

        // Rate limit failure sets Failed & backoff cleanly
        triggerRateLimit = true;
        var rlRes = await svc.CheckAllFrameworksAsync(inst);
        Assert.All(rlRes, r =>
        {
            Assert.Equal(ComponentUpdateState.Failed, r.State);
            Assert.False(r.UpdatePending);
        });
        Assert.True(fw.GetHttpStats().RateLimitHits > 0);
    }

    [Fact]
    public async Task FrameworkUpdate_PreservesUserPluginsAndRollsBackWithoutLoopWhenRconReportsLoadingOrFailed()
    {
        var (inst, profileDir, profile) = PrepareBase(withMetamod: true, withCss: true);
        var (cssZip, cssSha) = BuildZip(
            ("addons/counterstrikesharp/bin/win64/counterstrikesharp.dll", "v1.0.381-NEW"),
            ("addons/counterstrikesharp/configs/core.json", """{"ServerLanguage":"en-US"}"""),
            ("addons/counterstrikesharp/plugins/MyCustomPlugin/MyCustomPlugin.dll", "OVERWRITTEN-BAD"),
            ("addons/counterstrikesharp/api/CounterStrikeSharp.API.dll", "api-381"));

        using var http = new HttpClient(new RoutingHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/roflmuffin/CounterStrikeSharp/releases/latest", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"tag_name":"v1.0.381","assets":[{"name":"counterstrikesharp-with-runtime-windows-v1.0.381.zip","browser_download_url":"https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v1.0.381/counterstrikesharp-with-runtime-windows-v1.0.381.zip","digest":"sha256:{{cssSha}}"}]}""", Encoding.UTF8, "application/json") };
            if (path.Contains("/alliedmodders/metamod-source/releases", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"tag_name":"2.0.0.1494","draft":false,"prerelease":false,"assets":[{"name":"mmsource-2.0.0-git1494-windows.zip","browser_download_url":"https://github.com/alliedmodders/metamod-source/releases/download/2.0.0.1494/mmsource-2.0.0-git1494-windows.zip"}]}]""", Encoding.UTF8, "application/json") };
            if (path.EndsWith("counterstrikesharp-with-runtime-windows-v1.0.381.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(cssZip) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var fw = new FrameworkManagerService(http);
        var store = new ComponentUpdateStore();
        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var rcon = new RconService(() => inst, lifecycle, new ScriptedRconClient((_, cmd) =>
            Task.FromResult<IReadOnlyList<string>>(cmd == "status"
                ? ["hostname : Lab", "players  : 0 humans, 0 bots (10 max)", "---------players--------", "#end"]
                : [])));
        using var autoRec = new AutoRecoveryCoordinator(lifecycle, id => id == profile.Instance.Id ? profile : null, () => true);
        await using var orch = new MaintenanceOrchestratorService(profileDir, () => inst, () => [profile], lifecycle, autoRec, rcon);
        await orchestratorInit(orch);

        // Start instance so post-update RCON check fires and sees LOADING (not LOADED!)
        await lifecycle.StartAsync(profile);
        for (int i = 0; i < 40 && lifecycle.GetSnapshot(profile.Instance.Id).State != InstanceLifecycleState.Ready; i++)
            await Task.Delay(25);

        bool returnLoaded = false;
        var svc = new FrameworkAutoUpdateService(
            profileDir,
            () => inst,
            () => [profile],
            lifecycle,
            store,
            fw,
            orchestrator: orch,
            customRconQuery: (_, _, _) => Task.FromResult(
                returnLoaded
                    ? new Dictionary<string, (PluginServerLoadState, string)>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["metamod:source"] = (PluginServerLoadState.ConfirmedLoaded, "OK"),
                        ["counterstrikesharp"] = (PluginServerLoadState.ConfirmedLoaded, "OK")
                    }
                    : new Dictionary<string, (PluginServerLoadState, string)>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["metamod:source"] = (PluginServerLoadState.ConfirmedLoaded, "OK"),
                        ["counterstrikesharp"] = (PluginServerLoadState.Loading, "[01] CounterStrikeSharp (LOADING)")
                    }));

        // 1. Apply update -> LOADING must NOT pass as LOADED -> triggers deterministic SHA-256 rollback
        var res = await svc.ApplyFrameworkUpdateAsync(inst, FrameworkKind.CounterStrikeSharp, MaintenanceOperationOrigin.Manual);
        Assert.False(res.Succeeded);
        Assert.True(res.RollbackSucceeded);
        Assert.True(res.ShouldQuarantine);

        string cssDll = Path.Combine(inst.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "bin", "win64", "counterstrikesharp.dll");
        Assert.Equal("v1.0.380", await File.ReadAllTextAsync(cssDll));
        string coreCfg = Path.Combine(inst.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "configs", "core.json");
        Assert.Contains("pt-PT", await File.ReadAllTextAsync(coreCfg));
        string userPlugin = Path.Combine(inst.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "plugins", "MyCustomPlugin", "MyCustomPlugin.dll");
        Assert.Equal("user-plugin", await File.ReadAllTextAsync(userPlugin));

        var doc = await store.LoadAsync(profileDir);
        var cssRec = doc.Components.First(c => c.ComponentKind == ManagedComponentKind.CounterStrikeSharp);
        Assert.Equal(ComponentUpdateState.Restored, cssRec.State);
        Assert.Contains("v1.0.381", cssRec.ExtraMetadata!["quarantinedVersions"]);
        Assert.True(doc.BaseSettings[Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(inst).BaseKey].HasPriorityAlert);

        // Quarantined version will not loop on second attempt
        var blockedAgain = await svc.ApplyFrameworkUpdateAsync(inst, FrameworkKind.CounterStrikeSharp, MaintenanceOperationOrigin.Automatic);
        Assert.False(blockedAgain.Succeeded);
        Assert.Contains("quarentena", blockedAgain.Summary, StringComparison.OrdinalIgnoreCase);

        // 2. Also test successful upgrade with Pinned=false preserves custom configs & plugins when LOADED confirmed
        // Clear quarantine for clean retest and set returnLoaded = true
        var cleared = doc.Components.Select(c =>
        {
            if (c.ComponentKind != ManagedComponentKind.CounterStrikeSharp) return c;
            var m = new Dictionary<string, string>(c.ExtraMetadata ?? new Dictionary<string, string>());
            m.Remove("quarantinedVersions");
            return c with { ExtraMetadata = m };
        }).ToArray();
        await store.SaveAsync(profileDir, doc with { Components = cleared });
        returnLoaded = true;

        var okRes = await svc.ApplyFrameworkUpdateAsync(inst, FrameworkKind.CounterStrikeSharp, MaintenanceOperationOrigin.Manual);
        Assert.True(okRes.Succeeded, okRes.Summary);
        Assert.Equal("v1.0.381-NEW", await File.ReadAllTextAsync(cssDll));
        Assert.Contains("pt-PT", await File.ReadAllTextAsync(coreCfg));
        Assert.Equal("user-plugin", await File.ReadAllTextAsync(userPlugin));
    }

    [Fact]
    public async Task PinnedPolicy_AndCs2FixesOptionalDependency_BehaveDeterministically()
    {
        var (instNoMm, profileDir, profile) = PrepareBase(withMetamod: false, withCss: false);
        using var http = new HttpClient(new RoutingHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/roflmuffin/CounterStrikeSharp/releases/latest", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tag_name":"v1.0.381","assets":[{"name":"counterstrikesharp-with-runtime-windows-v1.0.381.zip","browser_download_url":"https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v1.0.381/counterstrikesharp-with-runtime-windows-v1.0.381.zip"}]}""", Encoding.UTF8, "application/json") };
            if (path.Contains("/alliedmodders/metamod-source/releases", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"tag_name":"2.0.0.1494","draft":false,"prerelease":false,"assets":[{"name":"mmsource-2.0.0-git1494-windows.zip","browser_download_url":"https://github.com/alliedmodders/metamod-source/releases/download/2.0.0.1494/mmsource-2.0.0-git1494-windows.zip"}]}]""", Encoding.UTF8, "application/json") };
            if (path.EndsWith("/Source2ZE/CS2Fixes/releases/latest", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tag_name":"1.9","assets":[{"name":"cs2fixes-windows.zip","browser_download_url":"https://github.com/Source2ZE/CS2Fixes/releases/download/1.9/cs2fixes-windows.zip"}]}""", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var fw = new FrameworkManagerService(http);
        var store = new ComponentUpdateStore();
        await using var lifecycle = new InstanceLifecycleManager(() => instNoMm, new AutoReadyLauncher(), new FakePortProbe(), new FakeProcessInspector());
        var svc = new FrameworkAutoUpdateService(profileDir, () => instNoMm, () => [profile], lifecycle, store, fw);

        var checkNoMm = await svc.CheckAllFrameworksAsync(instNoMm);
        var fxNoMm = checkNoMm.First(c => c.ComponentKind == ManagedComponentKind.Cs2Fixes);
        Assert.Equal(ComponentCompatibilityState.DependencyMissing, fxNoMm.CompatibilityState);

        // Now check Pinned CounterStrikeSharp blocks automatic update to v1.0.381 when pinned at v1.0.380
        var (instWithCss, profileDir2, profile2) = PrepareBase(withMetamod: true, withCss: true);
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(instWithCss);
        var pinnedRec = ComponentUpdateRecord.CreateInitial(ManagedComponentKind.CounterStrikeSharp, baseKey, basePhysical) with
        {
            Policy = ComponentUpdatePolicy.Pinned,
            PinnedVersion = "v1.0.380"
        };
        await store.SaveAsync(profileDir2, new ComponentUpdateStoreDocument(1, new Dictionary<string, BaseUpdateSettings>(), [pinnedRec], []));

        var svc2 = new FrameworkAutoUpdateService(profileDir2, () => instWithCss, () => [profile2], lifecycle, store, fw);
        var pinnedRes = await svc2.ApplyFrameworkUpdateAsync(instWithCss, FrameworkKind.CounterStrikeSharp, MaintenanceOperationOrigin.Automatic);
        Assert.True(pinnedRes.Succeeded);
        Assert.Contains("Pinned", pinnedRes.Summary, StringComparison.OrdinalIgnoreCase);
    }

    private static Task orchestratorInit(MaintenanceOrchestratorService orch) => orch.InitializeAndRecoverAsync();
}
