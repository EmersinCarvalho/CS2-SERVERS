using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Integrations;
using CS2Servers.Core.Operations;

namespace CS2Servers.Worker.Tests;

public sealed class WorkerSiteIntegrationTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "worker-site-int-" + Guid.NewGuid().ToString("N"));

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
        private DateTimeOffset now = initialUtc;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now = now.Add(delta);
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
        public ProcessResourceMetrics? TryReadMetrics() => new(TimeSpan.FromSeconds(1), 40L * 1024 * 1024, 50L * 1024 * 1024);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher : IManagedProcessLauncher
    {
        private int nextPid = 62000;
        public Dictionary<string, FakeManagedProcess> ByConfig { get; } = new(StringComparer.OrdinalIgnoreCase);
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            var proc = new FakeManagedProcess(Interlocked.Increment(ref nextPid), DateTimeOffset.UtcNow);
            int idx = arguments.ToList().IndexOf("+servercfgfile");
            if (idx >= 0 && idx + 1 < arguments.Count)
                ByConfig[arguments[idx + 1]] = proc;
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

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private static async Task<(string ProfileDir, string InstallDir)> SeedLabEnvironmentAsync(string baseRoot)
    {
        string profileDir = Path.Combine(baseRoot, "profile");
        string installDir = Path.Combine(baseRoot, "install");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(installDir);

        var inst = new Installation(installDir, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        inst.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        await File.WriteAllBytesAsync(inst.Executable, [1, 2, 3]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.ManifestPath)!);
        await File.WriteAllTextAsync(inst.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"27459479\"\n}");
        await InstallationPathConfig.SaveSelectedRootAsync(installDir, profileDir);

        var ps = new ProfileStore(profileDir);
        var snap = await ps.ReadAsync();
        var i1 = ProfileStore.NewInstance();
        i1["id"] = "lab-01";
        i1["name"] = "Lab 01";
        i1["config"]!["port"] = 27115;
        i1["config"]!["map"] = "de_mirage";
        var i2 = ProfileStore.NewInstance();
        i2["id"] = "lab-02";
        i2["name"] = "Lab 02";
        i2["config"]!["port"] = 27125;
        i2["config"]!["map"] = "de_dust2";
        ProfileStore.Entries(snap).Add(i1);
        ProfileStore.Entries(snap).Add(i2);
        await ps.SaveAsync(snap, snap.Document);
        return (profileDir, installDir);
    }

    [Fact]
    public async Task Worker_SynchronizesTwoInstancesIpChangesStopCrashPauseAndAuthErrorsWithoutUi()
    {
        var (profileDir, _) = await SeedLabEnvironmentAsync(root);
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 15, 0, 0, TimeSpan.Zero));
        string publicIp = "198.51.100.10";
        var launcher = new FakeLauncher();
        bool rejectAuth = false;
        var payloads = new List<string>();
        const string tokenValue = "worker-dotrak-secret-556677";

        var httpHandler = new FakeHttpHandler(async (req, ct) =>
        {
            if (rejectAuth)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent($"invalid token {tokenValue}", Encoding.UTF8, "text/plain")
                };
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/health", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"contract_version\":1}", Encoding.UTF8, "application/json")
                };
            }

            string body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            lock (payloads) payloads.Add(body);
            string resp = JsonSerializer.Serialize(new
            {
                success = true,
                contract_version = 1,
                applied_count = 2,
                stale_count = 0,
                rejected_count = 0,
                results = new[]
                {
                    new { site_server_id = 4976, accepted = true, status = "APPLIED", message = "OK" },
                    new { site_server_id = 7633, accepted = true, status = "APPLIED", message = "OK" }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(resp, Encoding.UTF8, "application/json")
            };
        });

        var ipDiscovery = new PublicIpDiscoveryService(
            publicIpLoader: _ => Task.FromResult<string?>(publicIp),
            timeProvider: clock);

        var emittedEvents = new List<IpcEventKind>();
        await using var engine = new WorkerRuntimeEngine(
            profileDirectoryOverride: profileDir,
            customLauncher: launcher,
            customPortProbe: new FakePortProbe(),
            customProcessInspector: new FakeProcessInspector(),
            customHttpHandler: httpHandler,
            timeProvider: clock,
            customPublicIpDiscovery: ipDiscovery,
            allowLoopbackSiteSync: true);
        engine.EventEmitted += evt => { lock (emittedEvents) emittedEvents.Add(evt.Kind); };
        await engine.StartAsync();

        var save = await engine.SaveSiteIntegrationAsync(new SaveSiteIntegrationRequest(
            null, "Dotrak", "https://127.0.0.1:8443/api/integrations/cs2-servers",
            "worker-lab", tokenValue, true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [
                new SiteInstanceMappingInput("lab-01", 4976, true),
                new SiteInstanceMappingInput("lab-02", 7633, true)
            ]));
        Assert.True(save.Succeeded, save.Message);
        string siteId = save.Site!.Id;

        var testRes = await engine.TestSiteIntegrationAsync(siteId);
        Assert.True(testOkOrInfo(testRes), testRes.Message);

        // Start both instances and wait for simulated CS2 ready output
        var start1 = await engine.StartInstanceAsync("lab-01");
        var start2 = await engine.StartInstanceAsync("lab-02");
        Assert.True(start1.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready, $"lab-01 state={start1.State} msg={start1.Message}");
        Assert.True(start2.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready, $"lab-02 state={start2.State} msg={start2.Message}");
        await WaitForStateAsync(engine, "lab-01", InstanceLifecycleState.Ready);
        await WaitForStateAsync(engine, "lab-02", InstanceLifecycleState.Ready);

        var sync1 = await engine.SyncSiteIntegrationNowAsync(siteId);
        Assert.True(sync1.Succeeded, sync1.Message);
        string last1;
        lock (payloads) last1 = payloads[^1];
        Assert.Contains("198.51.100.10", last1, StringComparison.Ordinal);
        Assert.Contains("27115", last1, StringComparison.Ordinal);
        Assert.Contains("27125", last1, StringComparison.Ordinal);
        Assert.Equal(2, last1.Split("\"published_status\":\"online\"").Length - 1);

        // Change public IP and sync again
        publicIp = "203.0.113.42";
        var sync2 = await engine.SyncSiteIntegrationNowAsync(siteId);
        Assert.True(sync2.Succeeded, sync2.Message);
        string last2;
        lock (payloads) last2 = payloads[^1];
        Assert.Contains("203.0.113.42", last2, StringComparison.Ordinal);

        // Stop lab-01 and crash lab-02 -> both become offline
        var stop1 = await engine.StopInstanceAsync("lab-01");
        Assert.Equal(InstanceLifecycleState.Stopped, stop1.State);
        if (launcher.ByConfig.TryGetValue("servermaster-lab-02.cfg", out var proc2))
            proc2.Crash();
        await Task.Delay(120);

        var sync3 = await engine.SyncSiteIntegrationNowAsync(siteId);
        Assert.True(sync3.Succeeded, sync3.Message);
        string last3;
        lock (payloads) last3 = payloads[^1];
        Assert.Equal(2, last3.Split("\"published_status\":\"offline\"").Length - 1);

        // Pause integration
        var paused = await engine.SetSiteIntegrationPausedAsync(siteId, true);
        Assert.True(paused.Succeeded);
        Assert.True(paused.Site!.IsPaused);
        Assert.Equal(SiteConnectionState.Paused, paused.Site.ConnectionState);

        // Resume and test wrong credential (never leaks token)
        var resumed = await engine.SetSiteIntegrationPausedAsync(siteId, false);
        Assert.True(resumed.Succeeded);
        Assert.False(resumed.Site!.IsPaused);

        rejectAuth = true;
        var authFail = await engine.SyncSiteIntegrationNowAsync(siteId);
        Assert.False(authFail.Succeeded);
        Assert.Equal(SiteConnectionState.AuthError, authFail.Site!.ConnectionState);
        Assert.DoesNotContain(tokenValue, authFail.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(tokenValue, JsonSerializer.Serialize(await engine.GetSiteIntegrationsAsync()), StringComparison.Ordinal);

        lock (emittedEvents)
            Assert.Contains(IpcEventKind.SiteIntegrationsChanged, emittedEvents);

        var del = await engine.DeleteSiteIntegrationAsync(siteId);
        Assert.True(del.Succeeded);
        Assert.DoesNotContain((await engine.GetSiteIntegrationsAsync()).Sites, s => s.Id == siteId);

        static bool testOkOrInfo(SiteSyncActionResultDto r) => r.Succeeded;
    }

    private static async Task WaitForStateAsync(WorkerRuntimeEngine engine, string instanceId, InstanceLifecycleState expected)
    {
        string expectedStr = expected.ToString();
        for (int i = 0; i < 40; i++)
        {
            var snap = await engine.BuildOperationalSnapshotAsync();
            if (string.Equals(snap.Instances.FirstOrDefault(x => x.InstanceId == instanceId)?.State, expectedStr, StringComparison.OrdinalIgnoreCase))
                return;
            await Task.Delay(25);
        }
        var last = (await engine.BuildOperationalSnapshotAsync()).Instances.FirstOrDefault(x => x.InstanceId == instanceId);
        Assert.Fail($"Instance {instanceId} did not reach {expected}; last state was {last?.State}");
    }
}
