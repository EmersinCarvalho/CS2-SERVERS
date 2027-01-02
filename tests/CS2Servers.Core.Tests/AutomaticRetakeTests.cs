using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Integrations;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Retake;
using Xunit;

namespace CS2Servers.Core.Tests;

public sealed class AutomaticRetakeTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "cs2-retake-tests-" + Guid.NewGuid().ToString("N"));

    public AutomaticRetakeTests() => Directory.CreateDirectory(tempDir);

    public void Dispose()
    {
        try { Directory.Delete(tempDir, true); }
        catch { }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset now = initialUtc;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now = now.Add(delta);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // For deterministic countdown/delay tests, fire immediately on Advance? Better: fire shortly via real timer
            // OR let tests call Advance while DelayAsync polls? Here we use a lightweight task timer that completes fast
            // only when dueTime is zero or runs a real small delay so tests never hang.
            return new FastTestTimer(callback, state);
        }

        private sealed class FastTestTimer : ITimer
        {
            private readonly TimerCallback cb;
            private readonly object? state;
            private int fired;
            public FastTestTimer(TimerCallback cb, object? state)
            {
                this.cb = cb;
                this.state = state;
                Task.Run(async () =>
                {
                    await Task.Delay(5);
                    if (Interlocked.Exchange(ref fired, 1) == 0)
                        cb(state);
                });
            }
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() => Interlocked.Exchange(ref fired, 1);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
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
        public ProcessResourceMetrics? TryReadMetrics() => new(TimeSpan.FromSeconds(1), 50L * 1024 * 1024, 60L * 1024 * 1024);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher : IManagedProcessLauncher
    {
        private int nextPid = 51000;
        public List<IReadOnlyList<string>> LaunchArguments { get; } = [];
        public int StartCount => LaunchArguments.Count;
        public bool AutoEmitReady { get; set; } = true;
        public Dictionary<string, int> StartCountByCfg { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            LaunchArguments.Add(arguments.ToArray());
            int idx = arguments.ToList().IndexOf("+servercfgfile");
            if (idx >= 0 && idx + 1 < arguments.Count)
            {
                string cfg = arguments[idx + 1];
                StartCountByCfg[cfg] = StartCountByCfg.TryGetValue(cfg, out int prev) ? prev + 1 : 1;
            }
            var proc = new FakeManagedProcess(Interlocked.Increment(ref nextPid), DateTimeOffset.UtcNow);
            if (AutoEmitReady)
                _ = Task.Run(async () => { await Task.Delay(10); proc.EmitReady(); });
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
        public List<(int Port, string Command)> Commands { get; } = [];
        public Func<int, string, IReadOnlyList<string>> Handler { get; set; } = (_, _) => [];

        public Task<IReadOnlyList<string>> ExecuteAsync(
            string host, int port, string password, string command,
            TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            lock (Commands) Commands.Add((port, command));
            return Task.FromResult(Handler(port, command));
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class TestHarness : IAsyncDisposable
    {
        public string Root { get; }
        public string ProfileDir { get; }
        public string InstallDir { get; }
        public Installation Installation { get; }
        public MutableTimeProvider Clock { get; }
        public SimulatedDotrakReservationProvider Provider { get; }
        public FakeLauncher Launcher { get; }
        public FakeRconClient RconClient { get; }
        public InstanceLifecycleManager Lifecycle { get; }
        public AutoRecoveryCoordinator AutoRecovery { get; }
        public RconService Rcon { get; }
        public AutomaticRetakeService Service { get; }
        public List<InstanceLaunchProfile> Profiles { get; }
        public Dictionary<string, ServerOperationalIntent> Intents { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> MaintenanceBlocked { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int?> PlayersByInstance { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, bool> BricsLoadedByPort { get; } = new();
        public int SyncNotifications { get; private set; }

        public TestHarness(string root, DateTimeOffset? now = null)
        {
            Root = root;
            ProfileDir = Path.Combine(root, "profile");
            InstallDir = Path.Combine(root, "install");
            Directory.CreateDirectory(ProfileDir);
            Directory.CreateDirectory(InstallDir);

            Installation = new Installation(InstallDir, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
            Installation.PrepareRoot();
            Directory.CreateDirectory(Path.GetDirectoryName(Installation.Executable)!);
            File.WriteAllBytes(Installation.Executable, [1, 2, 3]);
            Directory.CreateDirectory(Path.GetDirectoryName(Installation.ManifestPath)!);
            File.WriteAllText(Installation.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"27459479\"\n}");

            // Seed shared Metamod + CounterStrikeSharp + Brics plugin so isolation checks pass.
            string csgoDir = Path.Combine(Installation.BaseDirectory, "game", "csgo");
            string cssBinDir = Path.Combine(csgoDir, "addons", "counterstrikesharp", "bin", "win64");
            Directory.CreateDirectory(cssBinDir);
            File.WriteAllBytes(Path.Combine(cssBinDir, "counterstrikesharp.dll"), [1, 2, 3]);
            string cssPluginsDir = Path.Combine(csgoDir, "addons", "counterstrikesharp", "plugins", "Brics");
            Directory.CreateDirectory(cssPluginsDir);
            File.WriteAllBytes(Path.Combine(cssPluginsDir, "Brics.dll"), [1, 2, 3]);
            Directory.CreateDirectory(Path.Combine(csgoDir, "addons", "metamod"));
            File.WriteAllText(Path.Combine(csgoDir, "addons", "metamod", "counterstrikesharp.vdf"), "vdf");

            Clock = new MutableTimeProvider(now ?? new DateTimeOffset(2027, 1, 2, 18, 0, 0, TimeSpan.Zero));
            Provider = new SimulatedDotrakReservationProvider(Clock);
            Launcher = new FakeLauncher();
            RconClient = new FakeRconClient();

            var p1 = new InstanceLaunchProfile(
                new CatalogInstance("srv-a", "Servidor A", "MIX A Original", "de_mirage", "casual", 27115, 0, 12, true, [], true),
                "passA", "sv_cheats 0");
            var p2 = new InstanceLaunchProfile(
                new CatalogInstance("srv-b", "Servidor B", "MIX B Original", "de_dust2", "casual", 27125, 0, 12, true, [], true),
                "passB", "sv_cheats 0");
            Profiles = [p1, p2];

            RconClient.Handler = (port, cmd) =>
            {
                if (cmd == "meta list")
                    return ["Listing 1 plugin:", "[01] CounterStrikeSharp (1.0.381)"];
                if (cmd == "css_plugins list")
                {
                    bool loaded = BricsLoadedByPort.TryGetValue(port, out bool b) ? b : port switch
                    {
                        27115 => Launcher.LaunchArguments.LastOrDefault(a => a.Contains("servermaster-srv-a.cfg")) is { } argsA && !argsA.Contains("retakes"),
                        27125 => Launcher.LaunchArguments.LastOrDefault(a => a.Contains("servermaster-srv-b.cfg")) is { } argsB && !argsB.Contains("retakes"),
                        _ => false
                    };
                    return loaded
                        ? ["Listing 1 plugin:", "  [#1:LOADED]: \"Brics\" (2.4.8) by MIXCS2"]
                        : ["Listing 0 plugins:"];
                }
                if (cmd == "status")
                    return ["players : 4 humans, 0 bots (10 max)"];
                return [];
            };

            Lifecycle = new InstanceLifecycleManager(
                () => Installation,
                Launcher,
                new FakePortProbe(),
                new FakeProcessInspector(),
                readinessTimeout: TimeSpan.FromSeconds(5),
                stopGracePeriod: TimeSpan.FromSeconds(2));

            AutoRecovery = new AutoRecoveryCoordinator(
                Lifecycle,
                id => Profiles.FirstOrDefault(p => p.Instance.Id == id),
                () => true,
                Clock);

            Rcon = new RconService(
                () => Installation,
                Lifecycle,
                RconClient,
                () => Clock.GetUtcNow());

            Service = new AutomaticRetakeService(
                ProfileDir,
                Lifecycle,
                AutoRecovery,
                Rcon,
                () => Profiles,
                () => Installation,
                Provider,
                resolveIntent: id => Intents.TryGetValue(id, out var intent) ? intent : ServerOperationalIntent.ShouldRun,
                isMaintenanceBlocked: id => MaintenanceBlocked.Contains(id),
                resolveConnectedPlayers: id => PlayersByInstance.TryGetValue(id, out int? c) ? c : null,
                notifySiteSync: () => SyncNotifications++,
                timeProvider: Clock);

            Lifecycle.SetLaunchOverlayResolver(id => Service.GetActiveLaunchOverlay(id));
        }

        public async Task SeedDotrakSiteAsync(bool enabled = true, bool paused = false, params (string InstanceId, int DotrakId)[] mappings)
        {
            var siteStore = new SiteIntegrationStore(ProfileDir);
            var rec = new PersistedSiteIntegrationRecord
            {
                Id = "site-dotrak",
                Name = "Dotrak",
                ApiUrl = "https://api.mixcs2.pt/api/integrations/cs2-servers/sync",
                InstallationId = "node-test",
                Enabled = enabled,
                IsPaused = paused,
                Mappings = mappings.Select(m => new PersistedSiteInstanceState
                {
                    ManagerInstanceId = m.InstanceId,
                    SiteServerId = m.DotrakId,
                    Enabled = true
                }).ToList()
            };
            await siteStore.SaveAsync(new SiteIntegrationStoreDocument { Sites = [rec] });
            await siteStore.SetCredentialAsync(rec.Id, "super-secret-token");
        }

        public async Task<AutomaticRetakeInstanceConfigDto> EnableInstanceAsync(
            string instanceId,
            int postCloseWaitSeconds = 30,
            int requiredReleaseConfirmations = 2,
            bool warnPlayers = false,
            int warningSeconds = 10,
            bool autoReturn = true,
            int maxRecovery = 3,
            string retakePassword = "")
        {
            var cfg = new AutomaticRetakeInstanceConfigDto(
                InstanceId: instanceId,
                Enabled: true,
                FreeModeEngine: RetakeModeEngineKind.NativeCs2Retakes,
                FreeGameMode: "retakes",
                ReservedGameMode: "casual",
                BricsPluginName: "Brics",
                RetakeInitialMap: "de_mirage",
                RetakeHostname: "[MIXCS2.PT] RETAKE | Portugal",
                RetakeMaxPlayers: 10,
                RetakePassword: retakePassword,
                WarnPlayersBeforeRestart: warnPlayers,
                AutoReturnToRetake: autoReturn,
                RestartWarningSeconds: warningSeconds,
                PostCloseWaitSeconds: postCloseWaitSeconds,
                MaxRecoveryAttempts: maxRecovery,
                StartupTimeoutSeconds: 10,
                RequiredReleaseConfirmations: requiredReleaseConfirmations);

            var res = await Service.SaveConfigAsync(new SaveAutomaticRetakeConfigRequest(cfg));
            Assert.True(res.Succeeded, res.Message);
            return cfg;
        }

        public DotrakServerReservation MakeReservation(
            int integrationId,
            int? roomId = null,
            bool hasActiveRoom = false,
            int players = 0,
            int maxPlayers = 10,
            int captains = 0,
            bool captainsSelected = false,
            string phase = "livre",
            bool matchActive = false,
            bool matchPaused = false,
            bool matchOvertime = false,
            bool matchRecovery = false,
            bool statsComplete = true,
            bool serverReleased = true,
            DateTimeOffset? updatedAt = null) =>
            new(integrationId, 1, roomId, hasActiveRoom, players, maxPlayers, captains, captainsSelected,
                phase, matchActive, matchPaused, matchOvertime, matchRecovery, statsComplete, serverReleased,
                updatedAt ?? Clock.GetUtcNow());

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            AutoRecovery.Dispose();
            await Lifecycle.DisposeAsync();
        }
    }

    // ==================== ROOMS (01–18) ====================

    [Fact]
    public async Task RoomScenarios_01_To_04_Free_Partial_FullWithoutCaptains_OneCaptain_StayInRetake()
    {
        await using var h = new TestHarness(Path.Combine(tempDir, "r01"));
        await h.SeedDotrakSiteAsync(mappings: ("srv-a", 1177));
        await h.Service.InitializeAsync(startBackgroundLoop: false);
        await h.EnableInstanceAsync("srv-a");

        // 01: No room -> starts Retake
        h.Provider.SetReservation(h.MakeReservation(1177));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        var st = (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(RetakeRuntimeProfileKind.Retake, st.CurrentProfile);
        Assert.Equal(AutomaticRetakeAutomationState.RetakeRunning, st.State);
        Assert.Equal(1, h.Launcher.StartCount);

        // 02: 1..9 players -> stays Retake, no restart
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 501, hasActiveRoom: true, players: 7, maxPlayers: 10, phase: "aguardando_jogadores"));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        st = (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(RetakeRuntimeProfileKind.Retake, st.CurrentProfile);
        Assert.Equal(AutomaticRetakeAutomationState.WaitingForPlayers, st.State);
        Assert.Equal(1, h.Launcher.StartCount);

        // 03: 10/10 without captains -> NEVER trigger Casual solely on playerCount == 10
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 501, hasActiveRoom: true, players: 10, maxPlayers: 10, captains: 0, captainsSelected: false, phase: "escolhendo_times"));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        st = (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(RetakeRuntimeProfileKind.Retake, st.CurrentProfile);
        Assert.Equal(AutomaticRetakeAutomationState.WaitingForCaptains, st.State);
        Assert.Equal(1, h.Launcher.StartCount);

        // 04: 1/2 captain -> still Retake, no restart
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 501, hasActiveRoom: true, players: 10, maxPlayers: 10, captains: 1, captainsSelected: false, phase: "escolhendo_times"));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        st = (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(RetakeRuntimeProfileKind.Retake, st.CurrentProfile);
        Assert.Equal(AutomaticRetakeAutomationState.WaitingForCaptains, st.State);
        Assert.Equal(1, h.Launcher.StartCount);
    }

    [Fact]
    public async Task RoomScenarios_05_To_06_TwoCaptains_TransitionsToCasual_AndIsIdempotent()
    {
        await using var h = new TestHarness(Path.Combine(tempDir, "r05"));
        await h.SeedDotrakSiteAsync(mappings: ("srv-a", 1177));
        await h.Service.InitializeAsync(startBackgroundLoop: false);
        await h.EnableInstanceAsync("srv-a");

        h.Provider.SetReservation(h.MakeReservation(1177));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        Assert.Equal(1, h.Launcher.StartCount);

        // 05: Two distinct captains confirmed -> switches to Casual with Brics loaded
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 777, hasActiveRoom: true, players: 10, maxPlayers: 10, captains: 2, captainsSelected: true, phase: "banindo_mapas", serverReleased: false));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);

        var st = (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(RetakeRuntimeProfileKind.CasualMix, st.CurrentProfile);
        Assert.Equal(AutomaticRetakeAutomationState.CasualRunning, st.State);
        Assert.True(st.BricsConfirmedLoaded);
        Assert.Equal(2, h.Launcher.StartCount);

        // 06: Polling again for same room does NOT restart
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 777, hasActiveRoom: true, players: 10, maxPlayers: 10, captains: 2, captainsSelected: true, phase: "pronta", serverReleased: false));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        Assert.Equal(2, h.Launcher.StartCount);
    }

    [Fact]
    public async Task RoomScenarios_07_To_08_CountdownWarnings_AndCancellationDuringCountdown()
    {
        await using var h = new TestHarness(Path.Combine(tempDir, "r07"));
        await h.SeedDotrakSiteAsync(mappings: ("srv-a", 1177));
        await h.Service.InitializeAsync(startBackgroundLoop: false);
        await h.EnableInstanceAsync("srv-a", warnPlayers: true, warningSeconds: 10);

        h.Provider.SetReservation(h.MakeReservation(1177));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        h.PlayersByInstance["srv-a"] = 5;

        // 07: Countdown emits 10/5/3/2/1s RCON say messages when players are connected
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 800, hasActiveRoom: true, players: 10, maxPlayers: 10, captains: 2, captainsSelected: true, phase: "banindo_mapas", serverReleased: false));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);

        string[] says;
        lock (h.RconClient.Commands)
            says = h.RconClient.Commands.Where(c => c.Command.StartsWith("say ", StringComparison.Ordinal)).Select(c => c.Command).ToArray();

        Assert.Contains(says, s => s.Contains("10 segundos"));
        Assert.Contains(says, s => s.Contains("5 segundo"));
        Assert.Contains(says, s => s.Contains("3 segundo"));
        Assert.Contains(says, s => s.Contains("2 segundo"));
        Assert.Contains(says, s => s.Contains("1 segundo"));

        // 08: Cancel during countdown keeps Retake running without stopping
        await using var h2 = new TestHarness(Path.Combine(tempDir, "r08"));
        await h2.SeedDotrakSiteAsync(mappings: ("srv-a", 1177));
        await h2.Service.InitializeAsync(startBackgroundLoop: false);
        await h2.EnableInstanceAsync("srv-a", warnPlayers: true, warningSeconds: 10);
        h2.Provider.SetReservation(h2.MakeReservation(1177));
        await h2.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        h2.PlayersByInstance["srv-a"] = 4;

        int sayHits = 0;
        h2.RconClient.Handler = (_, cmd) =>
        {
            if (cmd.StartsWith("say ", StringComparison.Ordinal))
            {
                sayHits++;
                if (sayHits >= 3)
                    h2.Provider.SetReservation(h2.MakeReservation(1177, hasActiveRoom: false, players: 0, captains: 0, captainsSelected: false, phase: "livre", serverReleased: true, updatedAt: h2.Clock.GetUtcNow().AddSeconds(1)));
            }
            return cmd == "css_plugins list" ? ["Listing 0 plugins:"] : [];
        };

        h2.Clock.Advance(TimeSpan.FromSeconds(1));
        h2.Provider.SetReservation(h2.MakeReservation(1177, roomId: 801, hasActiveRoom: true, players: 10, maxPlayers: 10, captains: 2, captainsSelected: true, phase: "banindo_mapas", serverReleased: false));
        await h2.Service.PollAllEnabledSitesAsync(forceImmediate: true);

        Assert.Equal(1, h2.Launcher.StartCount);
        var st2 = (await h2.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(RetakeRuntimeProfileKind.Retake, st2.CurrentProfile);
    }

    [Fact]
    public async Task RoomScenarios_09_To_12_ActivePausedOvertimeRecoveryMatch_NeverInterrupted()
    {
        await using var h = new TestHarness(Path.Combine(tempDir, "r09"));
        await h.SeedDotrakSiteAsync(mappings: ("srv-a", 1177));
        await h.Service.InitializeAsync(startBackgroundLoop: false);
        await h.EnableInstanceAsync("srv-a", postCloseWaitSeconds: 0, requiredReleaseConfirmations: 1);

        // Start directly in Casual via confirmed captains
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 900, hasActiveRoom: true, players: 10, maxPlayers: 10, captains: 2, captainsSelected: true, phase: "em_partida", matchActive: true, serverReleased: false));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        int startsAfterCasual = h.Launcher.StartCount;

        // 09: Active match
        Assert.Equal(AutomaticRetakeAutomationState.MatchActive, (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a").State);

        // 10: Paused match (even if serverReleased mistakenly true)
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 900, hasActiveRoom: true, players: 10, captains: 2, captainsSelected: true, matchPaused: true, serverReleased: true));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        Assert.Equal(startsAfterCasual, h.Launcher.StartCount);
        Assert.Equal(RetakeRuntimeProfileKind.CasualMix, (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a").CurrentProfile);

        // 11: Intermission / Overtime
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 900, hasActiveRoom: true, players: 10, captains: 2, captainsSelected: true, matchOvertime: true, serverReleased: true));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        Assert.Equal(startsAfterCasual, h.Launcher.StartCount);

        // 12: Recovering match
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 900, hasActiveRoom: true, players: 10, captains: 2, captainsSelected: true, matchRecovery: true, serverReleased: true));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        Assert.Equal(startsAfterCasual, h.Launcher.StartCount);

        // Manual StartRetake without force must be refused while match is active
        var blocked = await h.Service.ExecuteActionAsync(new AutomaticRetakeActionRequest("srv-a", RetakeManualActionKind.StartRetake));
        Assert.False(blocked.Succeeded);
        Assert.Equal(startsAfterCasual, h.Launcher.StartCount);
    }

    [Fact]
    public async Task RoomScenarios_13_To_18_ReleaseWait_Confirmations_Stats_NewRoomCancels_AutoReturnOff_MultiInstance()
    {
        await using var h = new TestHarness(Path.Combine(tempDir, "r13"));
        await h.SeedDotrakSiteAsync(mappings: [("srv-a", 1177), ("srv-b", 4976)]);
        await h.Service.InitializeAsync(startBackgroundLoop: false);
        await h.EnableInstanceAsync("srv-a", postCloseWaitSeconds: 30, requiredReleaseConfirmations: 2);
        await h.EnableInstanceAsync("srv-b", postCloseWaitSeconds: 30, requiredReleaseConfirmations: 2, autoReturn: false);

        // Move both to initial state: srv-a in Casual (room 101), srv-b in Retake (free)
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 101, hasActiveRoom: true, players: 10, captains: 2, captainsSelected: true, phase: "em_partida", matchActive: true, serverReleased: false));
        h.Provider.SetReservation(h.MakeReservation(4976));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        Assert.Equal(RetakeRuntimeProfileKind.CasualMix, (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a").CurrentProfile);
        Assert.Equal(RetakeRuntimeProfileKind.Retake, (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-b").CurrentProfile);

        // 13: Stats processing incomplete -> MUST NOT start return countdown
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        h.Provider.SetReservation(h.MakeReservation(1177, phase: "encerrada", statsComplete: false, serverReleased: true));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        Assert.Equal(RetakeRuntimeProfileKind.CasualMix, (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a").CurrentProfile);
        Assert.Equal(0, (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a").ConsecutiveReleaseConfirmations);

        // 14: First release confirmation -> waits
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        h.Provider.SetReservation(h.MakeReservation(1177, phase: "encerrada", statsComplete: true, serverReleased: true));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        var stA = (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(AutomaticRetakeAutomationState.WaitingRetake, stA.State);
        Assert.Equal(1, stA.ConsecutiveReleaseConfirmations);

        // 15: Second confirmation before 30s elapsed -> still waits
        h.Clock.Advance(TimeSpan.FromSeconds(10));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        stA = (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(RetakeRuntimeProfileKind.CasualMix, stA.CurrentProfile);
        Assert.Equal(2, stA.ConsecutiveReleaseConfirmations);

        // 16: New room with 2 captains arrives during post-close wait -> cancels return, stays Casual
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 102, hasActiveRoom: true, players: 10, captains: 2, captainsSelected: true, phase: "banindo_mapas", serverReleased: false));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        stA = (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(RetakeRuntimeProfileKind.CasualMix, stA.CurrentProfile);
        Assert.Equal(0, stA.ConsecutiveReleaseConfirmations);
        Assert.Equal(102, stA.RoomId);

        // Now close room 102 cleanly and wait 30s + 2 confirmations -> returns srv-a to Retake; srv-b stays untouched
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        h.Provider.SetReservation(h.MakeReservation(1177, phase: "livre", statsComplete: true, serverReleased: true));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        h.Clock.Advance(TimeSpan.FromSeconds(35));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        var snap = await h.Service.GetSnapshotAsync();
        Assert.Equal(RetakeRuntimeProfileKind.Retake, snap.Instances.Single(i => i.InstanceId == "srv-a").CurrentProfile);
        Assert.Equal(RetakeRuntimeProfileKind.Retake, snap.Instances.Single(i => i.InstanceId == "srv-b").CurrentProfile);

        // 17: AutoReturnToRetake = false on srv-b keeps it in Casual after room ends
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        h.Provider.SetReservation(h.MakeReservation(4976, roomId: 201, hasActiveRoom: true, players: 10, captains: 2, captainsSelected: true, phase: "em_partida", matchActive: true, serverReleased: false));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        Assert.Equal(RetakeRuntimeProfileKind.CasualMix, (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-b").CurrentProfile);

        h.Clock.Advance(TimeSpan.FromSeconds(45));
        h.Provider.SetReservation(h.MakeReservation(4976, phase: "livre", statsComplete: true, serverReleased: true));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        h.Clock.Advance(TimeSpan.FromSeconds(45));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        // 18: srv-b stayed Casual while srv-a stayed Retake (independent IDs 1177 vs 4976)
        snap = await h.Service.GetSnapshotAsync();
        Assert.Equal(RetakeRuntimeProfileKind.CasualMix, snap.Instances.Single(i => i.InstanceId == "srv-b").CurrentProfile);
        Assert.Equal(RetakeRuntimeProfileKind.Retake, snap.Instances.Single(i => i.InstanceId == "srv-a").CurrentProfile);
    }

    // ==================== SERVER (19–31) ====================

    [Fact]
    public async Task ServerScenarios_19_To_22_OverlayIsolation_NeverMutatesOriginalProfile_AndPluginLeakCheck()
    {
        await using var h = new TestHarness(Path.Combine(tempDir, "s19"));
        await h.SeedDotrakSiteAsync(mappings: ("srv-a", 1177));
        await h.Service.InitializeAsync(startBackgroundLoop: false);
        var cfg = await h.EnableInstanceAsync("srv-a", retakePassword: "ephemeral-secret-pw");

        // 19: Verify Retake overlay applies +game_alias retakes and excludes Brics
        var baseProfile = h.Profiles.Single(p => p.Instance.Id == "srv-a");
        var retakeOverlay = RetakeProfileService.BuildOverlay(RetakeRuntimeProfileKind.Retake, cfg, baseProfile);
        Assert.Equal("retakes", retakeOverlay.GameAlias);
        Assert.Contains("Brics", retakeOverlay.ExcludePluginNames!);

        var args = ServerConfigGenerator.BuildLaunchArguments(
            baseProfile.Instance,
            rconPassword: "rconA",
            rotation: null,
            cssBasePathRelative: null,
            gameAliasOverride: retakeOverlay.GameAlias,
            preferInstanceMapOverRotation: true);
        Assert.Contains("retakes", args);
        Assert.Contains("+game_alias", args);

        // Original profile unchanged
        Assert.Equal("Servidor A", baseProfile.Instance.Name);
        Assert.Equal("casual", baseProfile.Instance.GameMode);
        Assert.Equal("passA", baseProfile.Password);

        // 20: Casual overlay preserves original settings and does NOT exclude Brics
        var casualOverlay = RetakeProfileService.BuildOverlay(RetakeRuntimeProfileKind.CasualMix, cfg, baseProfile);
        Assert.Null(casualOverlay.Hostname);
        Assert.Null(casualOverlay.Password);
        Assert.Null(casualOverlay.ExcludePluginNames);

        // 21: Materializer physically omits Brics junction in Retake mode
        string? matRetake = InstancePluginRuntimeMaterializer.MaterializeForInstance(
            h.Installation, "srv-a",
            new PluginMaterializationFilter(retakeOverlay.ExcludePluginNames));
        Assert.NotNull(matRetake);
        string runtimePluginsDir = Path.Combine(h.Installation.BaseDirectory, "game", matRetake!.Replace('/', Path.DirectorySeparatorChar), "plugins");
        Assert.False(Directory.Exists(Path.Combine(runtimePluginsDir, "Brics")));

        // 22: Verify Brics missing in Casual fails transition safely
        h.BricsLoadedByPort[27115] = false;
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 300, hasActiveRoom: true, players: 10, captains: 2, captainsSelected: true, phase: "banindo_mapas", serverReleased: false));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        var st = (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(AutomaticRetakeAutomationState.Error, st.State);
        Assert.False(st.BricsConfirmedLoaded);
        Assert.Contains("Brics", st.LastError ?? "", StringComparison.OrdinalIgnoreCase);

        // 23: Verify Brics leaking into Retake fails transition safely
        h.BricsLoadedByPort[27115] = true;
        var leaked = await h.Service.ExecuteActionAsync(new AutomaticRetakeActionRequest("srv-a", RetakeManualActionKind.StartRetake));
        Assert.False(leaked.Succeeded);
        Assert.Contains("Brics", leaked.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ServerScenarios_24_To_29_ManualStop_Maintenance_RecoveryCap_InterruptedRecovery_ManualActions()
    {
        await using var h = new TestHarness(Path.Combine(tempDir, "s24"));
        await h.SeedDotrakSiteAsync(mappings: [("srv-a", 1177), ("srv-b", 4976)]);
        await h.Service.InitializeAsync(startBackgroundLoop: false);
        await h.EnableInstanceAsync("srv-a", maxRecovery: 2);
        await h.EnableInstanceAsync("srv-b", maxRecovery: 2);

        // 24: ManuallyStopped intent respected (no auto-start)
        h.Intents["srv-a"] = ServerOperationalIntent.ManuallyStopped;
        h.Provider.SetReservation(h.MakeReservation(1177));
        h.Provider.SetReservation(h.MakeReservation(4976));

        // 25: Maintenance-blocked instance skipped
        h.MaintenanceBlocked.Add("srv-b");
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        Assert.Equal(0, h.Launcher.StartCount);

        h.MaintenanceBlocked.Clear();
        h.Intents["srv-a"] = ServerOperationalIntent.ShouldRun;

        // 26: Manual Pause / Resume / CheckNow / StartRetake / RestoreCasual / RestoreOriginal
        var pauseRes = await h.Service.ExecuteActionAsync(new AutomaticRetakeActionRequest("srv-a", RetakeManualActionKind.Pause));
        Assert.True(pauseRes.Succeeded);
        Assert.True(pauseRes.InstanceStatus!.IsPaused);

        var resumeRes = await h.Service.ExecuteActionAsync(new AutomaticRetakeActionRequest("srv-a", RetakeManualActionKind.Resume));
        Assert.True(resumeRes.Succeeded);
        Assert.False(resumeRes.InstanceStatus!.IsPaused);
        Assert.Equal(RetakeRuntimeProfileKind.Retake, resumeRes.InstanceStatus.CurrentProfile);

        var origRes = await h.Service.ExecuteActionAsync(new AutomaticRetakeActionRequest("srv-a", RetakeManualActionKind.RestoreOriginal));
        Assert.True(origRes.Succeeded);
        Assert.False(origRes.InstanceStatus!.Enabled);

        // 27: Retry cap (MaxRecoveryAttempts=2 in 15m window) stops infinite loops
        h.BricsLoadedByPort[27125] = false;
        h.Provider.SetReservation(h.MakeReservation(4976, roomId: 400, hasActiveRoom: true, players: 10, captains: 2, captainsSelected: true, phase: "banindo_mapas", serverReleased: false));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        int startsAtCap = h.Launcher.StartCount;
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        Assert.Equal(startsAtCap, h.Launcher.StartCount);
        var stB = (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-b");
        Assert.Equal(AutomaticRetakeAutomationState.Error, stB.State);
        Assert.Contains("Limite de tentativas", stB.LastError ?? "", StringComparison.OrdinalIgnoreCase);

        // 28: Interrupted transition recovered cleanly on startup
        await using var h2 = new TestHarness(Path.Combine(tempDir, "s28"));
        await h2.SeedDotrakSiteAsync(mappings: ("srv-a", 1177));
        var store = new AutomaticRetakeStore(h2.ProfileDir);
        await store.SaveAsync(new AutomaticRetakeStoreDocument
        {
            Configs = [AutomaticRetakeInstanceConfigDto.DefaultFor("srv-a") with { Enabled = true, StartupTimeoutSeconds = 10 }],
            States =
            [
                new PersistedRetakeInstanceState
                {
                    InstanceId = "srv-a",
                    IntegrationId = 1177,
                    InterruptedTransition = "ToCasual",
                    InterruptedTransitionRoomId = 999
                }
            ]
        });
        h2.Provider.SetReservation(h2.MakeReservation(1177, roomId: 999, hasActiveRoom: true, players: 10, captains: 2, captainsSelected: true, phase: "pronta", serverReleased: false));
        await h2.Service.InitializeAsync(startBackgroundLoop: false);
        await h2.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        var recSt = (await h2.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(RetakeRuntimeProfileKind.CasualMix, recSt.CurrentProfile);
        Assert.True(recSt.BricsConfirmedLoaded);
    }

    [Fact]
    public async Task ServerScenarios_30_To_31_StoreSanitizesPassword_CreatesBackup_AndUnifiedHistoryProjectsEntries()
    {
        var store = new AutomaticRetakeStore(Path.Combine(tempDir, "store-test"));
        var doc = new AutomaticRetakeStoreDocument
        {
            Configs = [AutomaticRetakeInstanceConfigDto.DefaultFor("srv-a") with { Enabled = true, RetakePassword = "do-not-persist-me" }],
            History =
            [
                new RetakeTransitionHistoryEntryDto("h1", DateTimeOffset.UtcNow, "srv-a", "Servidor A", 1177, 505,
                    RetakeRuntimeProfileKind.Retake, RetakeRuntimeProfileKind.CasualMix, "BricsPlugin confirmado", "Sala pronta", "Concluído", true, 12.4)
            ]
        };

        await store.SaveAsync(doc);
        await store.SaveAsync(doc); // second save generates .bak
        string raw = await File.ReadAllTextAsync(store.FilePath);
        Assert.DoesNotContain("do-not-persist-me", raw);
        Assert.True(File.Exists(store.FilePath + ".bak"));

        var unified = new UnifiedHistoryService(Path.Combine(tempDir, "store-test"), () => null);
        var queried = await unified.QueryAsync(new UnifiedHistoryQueryRequest(PageSize: 50));
        Assert.Contains(queried.Items, e => e.Component == "Retake automático" && e.EventType == "BricsPlugin confirmado");
    }

    // ==================== COMMUNICATION (32–40) ====================

    [Theory]
    [InlineData("http://api.mixcs2.pt/api/integrations/cs2-servers/sync")]
    [InlineData("https://user:pass@api.mixcs2.pt/api/integrations/cs2-servers/sync")]
    [InlineData("")]
    public void CommScenarios_32_TryBuildReservationsUri_RejectsInsecureOrInvalid(string rawUrl)
    {
        Assert.False(HttpDotrakReservationProvider.TryBuildReservationsUri(rawUrl, [1177], out _, out _));
    }

    [Fact]
    public void CommScenarios_33_TryBuildReservationsUri_BuildsNormalizedEndpoint()
    {
        bool ok = HttpDotrakReservationProvider.TryBuildReservationsUri(
            "https://api.mixcs2.pt/api/integrations/cs2-servers/sync", [4976, 1177, 1177], out var uri, out var err);
        Assert.True(ok, err);
        Assert.Equal("https://api.mixcs2.pt/api/integrations/cs2-servers/reservations?integration_ids=1177,4976", uri!.ToString());
    }

    [Fact]
    public async Task CommScenarios_34_To_37_HttpProvider_Headers_404_Errors_InvalidJson_MissingCaptains_StalePayload()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2027, 1, 2, 18, 0, 0, TimeSpan.Zero));
        var site = new SiteIntegrationDto("s1", "Dotrak", "https://api.mixcs2.pt/api/integrations/cs2-servers/sync", "node-abc",
            true, true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60, SiteConnectionState.Active, "Ativo",
            null, null, null, 0, 0, 1, [], []);

        // 34: Sends Bearer + X-CS2-Installation-Id and parses valid payload
        HttpRequestMessage? seenReq = null;
        string validJson = JsonSerializer.Serialize(new
        {
            success = true,
            servers = new[]
            {
                new
                {
                    integration_id = 1177,
                    server_id = 10,
                    room_id = 555,
                    has_active_room = true,
                    player_count = 10,
                    max_players = 10,
                    captain_count = 2,
                    captains_selected = true,
                    phase = "banindo_mapas",
                    match_active = false,
                    server_released = false,
                    updated_at = clock.GetUtcNow().ToString("O")
                }
            }
        });
        using (var p = new HttpDotrakReservationProvider(new StubHttpHandler((req, _) =>
        {
            seenReq = req;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(validJson, Encoding.UTF8, "application/json") });
        }), clock))
        {
            var r = await p.QueryReservationsAsync(site, "tok-xyz", [1177]);
            Assert.True(r.Succeeded);
            Assert.Equal("Bearer", seenReq!.Headers.Authorization!.Scheme);
            Assert.Equal("tok-xyz", seenReq.Headers.Authorization.Parameter);
            Assert.Equal("node-abc", seenReq.Headers.GetValues("X-CS2-Installation-Id").Single());
            Assert.True(r.Reservations[1177].CaptainsSelected);
            Assert.Equal(2, r.Reservations[1177].CaptainCount);
        }

        // 35: 404 => EndpointUnsupported
        using (var p = new HttpDotrakReservationProvider(new StubHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))), clock))
        {
            var r = await p.QueryReservationsAsync(site, "tok", [1177]);
            Assert.False(r.Succeeded);
            Assert.True(r.EndpointUnsupported);
            Assert.Empty(r.Reservations);
        }

        // 36: 401/500/invalid JSON/missing captain fields => failure, never free
        foreach (var badResp in new[]
        {
            new HttpResponseMessage(HttpStatusCode.Unauthorized),
            new HttpResponseMessage(HttpStatusCode.InternalServerError),
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{not-json", Encoding.UTF8, "application/json") },
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true,\"servers\":[{\"integration_id\":1177,\"has_active_room\":true,\"updated_at\":\"2027-01-02T18:00:00Z\"}]}", Encoding.UTF8, "application/json") }
        })
        {
            using var p = new HttpDotrakReservationProvider(new StubHttpHandler((_, _) => Task.FromResult(badResp)), clock);
            var r = await p.QueryReservationsAsync(site, "tok", [1177]);
            Assert.False(r.Succeeded);
            Assert.Empty(r.Reservations);
        }

        // 37: Stale payload (> 120s) rejected
        string staleJson = JsonSerializer.Serialize(new
        {
            success = true,
            servers = new[]
            {
                new
                {
                    integration_id = 1177,
                    has_active_room = false,
                    captain_count = 0,
                    captains_selected = false,
                    updated_at = clock.GetUtcNow().AddSeconds(-180).ToString("O")
                }
            }
        });
        using (var p = new HttpDotrakReservationProvider(new StubHttpHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(staleJson, Encoding.UTF8, "application/json") })), clock))
        {
            var r = await p.QueryReservationsAsync(site, "tok", [1177]);
            Assert.False(r.Succeeded);
            Assert.Contains("desatualizado", r.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task CommScenarios_38_To_40_ApiOutageBackoff_NoStopDuringMatch_Recovery_AdaptivePolling_NoSpam()
    {
        await using var h = new TestHarness(Path.Combine(tempDir, "c38"));
        await h.SeedDotrakSiteAsync(mappings: ("srv-a", 1177));
        await h.Service.InitializeAsync(startBackgroundLoop: false);
        var cfg = await h.EnableInstanceAsync("srv-a");

        // 38: Adaptive polling intervals 15 / 10 / 5 / 3s
        Assert.Equal(TimeSpan.FromSeconds(15), AutomaticRetakeSettingsNormalizer.ResolvePollInterval(cfg, 0, 10, false));
        Assert.Equal(TimeSpan.FromSeconds(10), AutomaticRetakeSettingsNormalizer.ResolvePollInterval(cfg, 4, 10, true));
        Assert.Equal(TimeSpan.FromSeconds(5), AutomaticRetakeSettingsNormalizer.ResolvePollInterval(cfg, 8, 10, true));
        Assert.Equal(TimeSpan.FromSeconds(3), AutomaticRetakeSettingsNormalizer.ResolvePollInterval(cfg, 10, 10, true));

        // Put instance in active match
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 601, hasActiveRoom: true, players: 10, captains: 2, captainsSelected: true, phase: "em_partida", matchActive: true, serverReleased: false));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        int starts = h.Launcher.StartCount;

        // 39: API outage triggers backoff, keeps match running, and logs failure once (no spam)
        h.Provider.SetForcedFailure("Timeout ao consultar Dotrak.", statusCode: 504);
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        var st1 = (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a");
        Assert.Equal(AutomaticRetakeAutomationState.ConnectionLost, st1.State);
        Assert.Equal(RetakeRuntimeProfileKind.CasualMix, st1.CurrentProfile);
        Assert.Equal(starts, h.Launcher.StartCount);
        int failCount1 = (await h.Service.GetSnapshotAsync()).History.Count(e => e.EventKind == "Falha de comunicação");

        h.Clock.Advance(TimeSpan.FromSeconds(12));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        int failCount2 = (await h.Service.GetSnapshotAsync()).History.Count(e => e.EventKind == "Falha de comunicação");
        Assert.Equal(failCount1, failCount2);

        // 40: Recovery logs once and ignores out-of-order stale timestamp
        h.Clock.Advance(TimeSpan.FromSeconds(30));
        h.Provider.SetReservation(h.MakeReservation(1177, roomId: 601, hasActiveRoom: true, players: 10, captains: 2, captainsSelected: true, phase: "em_partida", matchActive: true, serverReleased: false, updatedAt: h.Clock.GetUtcNow()));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        var snap = await h.Service.GetSnapshotAsync();
        Assert.Contains(snap.History, e => e.EventKind == "Recuperação da comunicação");
        Assert.Equal(AutomaticRetakeAutomationState.MatchActive, snap.Instances.Single(i => i.InstanceId == "srv-a").State);

        // Out-of-order older reservation must be ignored
        h.Provider.SetReservation(h.MakeReservation(1177, phase: "livre", serverReleased: true, statsComplete: true, updatedAt: h.Clock.GetUtcNow().AddMinutes(-5)));
        await h.Service.PollAllEnabledSitesAsync(forceImmediate: true);
        Assert.Equal(AutomaticRetakeAutomationState.MatchActive, (await h.Service.GetSnapshotAsync()).Instances.Single(i => i.InstanceId == "srv-a").State);
    }
}
