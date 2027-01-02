using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Integrations;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Retake;
using Xunit;

namespace CS2Servers.Worker.Tests;

public sealed class AutomaticRetakeWorkerTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "worker-retake-" + Guid.NewGuid().ToString("N"));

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
        private int nextPid = 63000;
        public List<IReadOnlyList<string>> LaunchArguments { get; } = [];
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            LaunchArguments.Add(arguments.ToArray());
            var proc = new FakeManagedProcess(Interlocked.Increment(ref nextPid), DateTimeOffset.UtcNow);
            _ = Task.Run(async () => { await Task.Delay(20); proc.EmitReady(); });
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

    private sealed class FakeRconClient : IRconClient
    {
        public Func<int, string, IReadOnlyList<string>> Handler { get; set; } = (_, _) => [];
        public Task<IReadOnlyList<string>> ExecuteAsync(
            string host, int port, string password, string command,
            TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Handler(port, command));
    }

    private static async Task<(string ProfileDir, string InstallDir)> SeedAsync(string baseRoot)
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

        // Shared Metamod + CSS + Brics
        string csgoDir = Path.Combine(inst.BaseDirectory, "game", "csgo");
        string cssBinDir = Path.Combine(csgoDir, "addons", "counterstrikesharp", "bin", "win64");
        Directory.CreateDirectory(cssBinDir);
        await File.WriteAllBytesAsync(Path.Combine(cssBinDir, "counterstrikesharp.dll"), [1, 2, 3]);
        string bricsDir = Path.Combine(csgoDir, "addons", "counterstrikesharp", "plugins", "Brics");
        Directory.CreateDirectory(bricsDir);
        await File.WriteAllBytesAsync(Path.Combine(bricsDir, "Brics.dll"), [1, 2, 3]);
        Directory.CreateDirectory(Path.Combine(csgoDir, "addons", "metamod"));
        await File.WriteAllTextAsync(Path.Combine(csgoDir, "addons", "metamod", "counterstrikesharp.vdf"), "vdf");

        await InstallationPathConfig.SaveSelectedRootAsync(installDir, profileDir);

        var ps = new ProfileStore(profileDir);
        var snap = await ps.ReadAsync();
        var i1 = ProfileStore.NewInstance();
        i1["id"] = "lab-01";
        i1["name"] = "Lab 01";
        i1["config"]!["port"] = 27115;
        i1["config"]!["map"] = "de_mirage";
        i1["config"]!["game_mode"] = "casual";
        i1["config"]!["rcon_password"] = "rcon-lab";
        ProfileStore.Entries(snap).Add(i1);
        await ps.SaveAsync(snap, snap.Document);

        var siteStore = new SiteIntegrationStore(profileDir);
        await siteStore.SaveAsync(new SiteIntegrationStoreDocument
        {
            Sites =
            [
                new PersistedSiteIntegrationRecord
                {
                    Id = "site-dotrak",
                    Name = "Dotrak",
                    ApiUrl = "https://api.mixcs2.pt/api/integrations/cs2-servers/sync",
                    InstallationId = "node-worker-test",
                    Enabled = true,
                    Mappings = [new PersistedSiteInstanceState { ManagerInstanceId = "lab-01", SiteServerId = 1177, Enabled = true }]
                }
            ]
        });
        await siteStore.SetCredentialAsync("site-dotrak", "token-secret");

        return (profileDir, installDir);
    }

    [Fact]
    public async Task WorkerRuntimeEngine_RunsAutonomousRetake_EmitsIpcEvent_AndSupportsIpcCommands()
    {
        var (profileDir, _) = await SeedAsync(root);
        var clock = new MutableTimeProvider(new DateTimeOffset(2027, 1, 2, 18, 0, 0, TimeSpan.Zero));
        var provider = new SimulatedDotrakReservationProvider(clock);
        var launcher = new FakeLauncher();
        var rcon = new FakeRconClient();

        rcon.Handler = (_, cmd) =>
        {
            if (cmd == "meta list") return ["Listing 1 plugin:", "[01] CounterStrikeSharp (1.0.381)"];
            if (cmd == "css_plugins list")
            {
                bool hasRetake = launcher.LaunchArguments.LastOrDefault()?.Contains("retakes") == true;
                return hasRetake
                    ? ["Listing 0 plugins:"]
                    : ["Listing 1 plugin:", "  [#1:LOADED]: \"Brics\" (2.4.8) by MIXCS2"];
            }
            return [];
        };

        await using var engine = new WorkerRuntimeEngine(
            profileDirectoryOverride: profileDir,
            customLauncher: launcher,
            customPortProbe: new FakePortProbe(),
            customProcessInspector: new FakeProcessInspector(),
            customRconClient: rcon,
            timeProvider: clock,
            customReservationProvider: provider);

        var events = new List<IpcEventKind>();
        engine.EventEmitted += evt => { lock (events) events.Add(evt.Kind); };

        await engine.StartAsync(CancellationToken.None);

        // 1. Validate command
        var cfg = AutomaticRetakeInstanceConfigDto.DefaultFor("lab-01") with
        {
            Enabled = true,
            FreeModeEngine = RetakeModeEngineKind.NativeCs2Retakes,
            FreeGameMode = "retakes",
            ReservedGameMode = "casual",
            RetakeInitialMap = "de_mirage",
            WarnPlayersBeforeRestart = false,
            StartupTimeoutSeconds = 10
        };
        var validation = await engine.ValidateAutomaticRetakeConfigAsync(new SaveAutomaticRetakeConfigRequest(cfg, ValidateOnly: true));
        Assert.True(validation.IsValid, validation.Summary);

        // 2. Save command
        var saved = await engine.SaveAutomaticRetakeConfigAsync(new SaveAutomaticRetakeConfigRequest(cfg));
        Assert.True(saved.Succeeded, saved.Message);

        // 3. Free server -> CheckNow starts Retake autonomously with overlay (+game_alias retakes)
        provider.SetReservation(new DotrakServerReservation(1177, 1, null, false, 0, 10, 0, false, "livre", false, false, false, false, true, true, clock.GetUtcNow()));
        var checkFree = await engine.ExecuteAutomaticRetakeActionAsync(new AutomaticRetakeActionRequest("lab-01", RetakeManualActionKind.CheckNow));
        Assert.True(checkFree.Succeeded, checkFree.Message);
        Assert.Equal(RetakeRuntimeProfileKind.Retake, checkFree.InstanceStatus!.CurrentProfile);
        Assert.Contains("+game_alias", launcher.LaunchArguments.Last());
        Assert.Contains("retakes", launcher.LaunchArguments.Last());

        // 4. Two captains confirmed -> transitions to Casual with Brics loaded
        clock.Advance(TimeSpan.FromSeconds(5));
        provider.SetReservation(new DotrakServerReservation(1177, 1, 888, true, 10, 10, 2, true, "banindo_mapas", false, false, false, false, false, false, clock.GetUtcNow()));
        var checkMix = await engine.ExecuteAutomaticRetakeActionAsync(new AutomaticRetakeActionRequest("lab-01", RetakeManualActionKind.CheckNow));
        Assert.True(checkMix.Succeeded, checkMix.Message);
        Assert.Equal(RetakeRuntimeProfileKind.CasualMix, checkMix.InstanceStatus!.CurrentProfile);
        Assert.True(checkMix.InstanceStatus.BricsConfirmedLoaded);

        // 5. Snapshot reflects state and events include AutomaticRetakeChanged
        var snap = await engine.GetAutomaticRetakeSnapshotAsync();
        Assert.True(snap.WorkerOnline);
        Assert.Single(snap.Instances);
        Assert.Equal(888, snap.Instances[0].RoomId);
        lock (events)
            Assert.Contains(IpcEventKind.AutomaticRetakeChanged, events);
    }
}
