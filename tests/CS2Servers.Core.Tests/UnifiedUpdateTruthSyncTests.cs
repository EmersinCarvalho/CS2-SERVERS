using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Tests;

public sealed class UnifiedUpdateTruthSyncTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "unified-sync-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class FailIfCalledHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
        }
    }

    private sealed class DummyProcessLauncher : IManagedProcessLauncher
    {
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments) =>
            throw new NotSupportedException();
    }

    private sealed class DummyPortProbe : IPortProbe
    {
        public bool IsPortInUse(int port) => false;
    }

    private sealed class DummyProcessInspector : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => null;
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    private (Installation Inst, string ProfileDir) SetupBase(
        bool withMetamod = true,
        bool withCss = true,
        bool withCs2Fixes = false,
        string? pluginFolder = "Brics")
    {
        string baseRoot = Path.Combine(root, "Laboratory");
        string profileDir = Path.Combine(root, "Profile");
        string csgoDir = Path.Combine(baseRoot, "cs2-base", "game", "csgo");
        string addonsDir = Path.Combine(csgoDir, "addons");
        string steamDir = Path.Combine(baseRoot, "steamcmd");
        string appDir = Path.Combine(baseRoot, "cs2-base", "steamapps");
        string binDir = Path.Combine(baseRoot, "cs2-base", "game", "bin", "win64");
        Directory.CreateDirectory(addonsDir);
        Directory.CreateDirectory(steamDir);
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(profileDir);

        File.WriteAllText(Path.Combine(baseRoot, "cs2servers-v2-base.json"), """{"owner":"cs2servers-v2"}""");
        File.WriteAllText(Path.Combine(baseRoot, "operation.json"), """{"Status":"Concluída"}""");
        File.WriteAllText(Path.Combine(steamDir, "steamcmd.exe"), "steamcmd");
        File.WriteAllText(Path.Combine(binDir, "cs2.exe"), "cs2");
        File.WriteAllText(Path.Combine(appDir, "appmanifest_730.acf"), """
            "AppState"
            {
                "appid" "730"
                "StateFlags" "4"
                "buildid" "27459479"
            }
            """);

        if (withMetamod)
        {
            string mmBin = Path.Combine(addonsDir, "metamod", "bin", "win64");
            Directory.CreateDirectory(mmBin);
            File.WriteAllText(Path.Combine(mmBin, "metamod.2.cs2.dll"), "mm");
            File.WriteAllText(Path.Combine(addonsDir, "metamod.vdf"), "mm");
            File.WriteAllText(Path.Combine(csgoDir, "gameinfo.gi"), "SearchPaths { Game csgo/addons/metamod Game csgo }");
        }

        if (withCss)
        {
            string cssBin = Path.Combine(addonsDir, "counterstrikesharp", "bin", "win64");
            Directory.CreateDirectory(cssBin);
            File.WriteAllText(Path.Combine(cssBin, "counterstrikesharp.dll"), "css");
        }

        if (withCs2Fixes)
        {
            string fxBin = Path.Combine(addonsDir, "cs2fixes", "bin", "win64");
            Directory.CreateDirectory(fxBin);
            File.WriteAllText(Path.Combine(fxBin, "cs2fixes.dll"), "fx");
        }

        if (pluginFolder is not null)
        {
            string pDir = Path.Combine(addonsDir, "counterstrikesharp", "plugins", pluginFolder);
            Directory.CreateDirectory(pDir);
            File.WriteAllText(Path.Combine(pDir, $"{pluginFolder}.dll"), "dll");
        }

        var fwState = new Dictionary<string, object>();
        if (withMetamod)
            fwState["MetamodSource"] = new { Version = "2.0.0.1494", PluginApiVersion = 17, InstalledAtUtc = DateTimeOffset.UtcNow };
        if (withCss)
            fwState["CounterStrikeSharp"] = new { Version = "v1.0.381", PluginApiVersion = 17, InstalledAtUtc = DateTimeOffset.UtcNow };
        if (withCs2Fixes)
            fwState["Cs2Fixes"] = new { Version = "v2.2.1", PluginApiVersion = (int?)null, InstalledAtUtc = DateTimeOffset.UtcNow };
        File.WriteAllText(Path.Combine(baseRoot, "extensions-state.json"), JsonSerializer.Serialize(fwState));

        var inst = Installation.TryCreate(baseRoot, out string? error);
        Assert.NotNull(inst);
        Assert.True(string.IsNullOrEmpty(error), error);
        return (inst!, profileDir);
    }

    private async Task<(CentralUpdateCoordinatorService Coord, ComponentUpdateStore Store, InstanceLifecycleManager Lifecycle, AutoRecoveryCoordinator AutoRec, MaintenanceOrchestratorService Orch)>
        CreateCoordinatorAsync(Installation inst, string profileDir, HttpMessageHandler handler)
    {
        var http = new HttpClient(handler);
        var store = new ComponentUpdateStore();
        var lifecycle = new InstanceLifecycleManager(() => inst, new DummyProcessLauncher(), new DummyPortProbe(), new DummyProcessInspector());
        var autoRec = new AutoRecoveryCoordinator(lifecycle, _ => null, () => false);
        var orch = new MaintenanceOrchestratorService(profileDir, () => inst, () => [], lifecycle, autoRec);
        var fw = new FrameworkManagerService(http);
        var pl = new PluginManagerService(http);
        var ws = new SteamWorkshopService(http);
        var coord = new CentralUpdateCoordinatorService(
            profileDir, () => inst, () => [], lifecycle, orch, fw, ws, pl, store: store);
        await orch.InitializeAndRecoverAsync();
        return (coord, store, lifecycle, autoRec, orch);
    }

    [Fact]
    public async Task ReproducesAndFixes_OptionalCs2FixesAndStalePluginPending_ZeroNetworkCalls()
    {
        var (inst, profileDir) = SetupBase(withMetamod: true, withCss: true, withCs2Fixes: false, pluginFolder: "Brics");
        var checkedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(inst);

        // Persisted canonical verification results: Metamod, CSS and Brics are all UpToDate!
        var verState = new Dictionary<FrameworkKind, FrameworkVerificationRecord>
        {
            [FrameworkKind.MetamodSource] = new(FrameworkKind.MetamodSource, inst.Root, true, "2.0.0.1494", "2.0.0.1494", 17, ExtensionCheckOutcome.UpToDate, checkedAt),
            [FrameworkKind.CounterStrikeSharp] = new(FrameworkKind.CounterStrikeSharp, inst.Root, true, "v1.0.381", "v1.0.381", 17, ExtensionCheckOutcome.UpToDate, checkedAt),
            [FrameworkKind.Cs2Fixes] = new(FrameworkKind.Cs2Fixes, inst.Root, false, null, "v2.2.1", null, ExtensionCheckOutcome.UpToDate, checkedAt)
        };
        File.WriteAllText(Path.Combine(inst.Root, FrameworkManagerService.VerificationStateFileName), JsonSerializer.Serialize(verState));

        var pluginMeta = new[]
        {
            new
            {
                Id = "css:brics",
                Name = "Brics",
                Framework = "CounterStrikeSharp",
                Version = "2.4.7",
                Author = "Brics",
                Description = "Lab plugin",
                Dependencies = Array.Empty<string>(),
                SourceKind = PluginSourceKind.GitHubRelease,
                SourceReference = "example/brics",
                GitHubRepository = "example/brics",
                OfficialRepoUrl = "https://github.com/example/brics",
                InstalledRelease = "2.4.7",
                LatestAvailableVersion = "2.4.7",
                LastCheckedUtc = checkedAt,
                CheckedBaseRoot = inst.Root,
                CheckedInstalledVersion = "2.4.7",
                CheckOutcome = ExtensionCheckOutcome.UpToDate
            }
        };
        File.WriteAllText(Path.Combine(inst.Root, "plugins-metadata.json"), JsonSerializer.Serialize(pluginMeta));

        // Seed stale component-updates.json matching the real user bug:
        // Cs2Fixes = Unknown (poisoning Frameworks to '?') and Plugins = UpdateAvailable (+1 pendente)
        var store = new ComponentUpdateStore();
        await store.SaveAsync(profileDir, new ComponentUpdateStoreDocument(
            1,
            new Dictionary<string, BaseUpdateSettings> { [baseKey] = new(baseKey) },
            [
                ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Cs2Base, baseKey, basePhysical) with
                { InstalledVersion = "27459479", LatestAvailableVersion = "27459479", State = ComponentUpdateState.UpToDate, LastCheckUtc = checkedAt },
                ComponentUpdateRecord.CreateInitial(ManagedComponentKind.SteamCmd, baseKey, basePhysical) with
                { InstalledVersion = "20261216", LatestAvailableVersion = "20261216", State = ComponentUpdateState.UpToDate, LastCheckUtc = checkedAt },
                ComponentUpdateRecord.CreateInitial(ManagedComponentKind.MetamodSource, baseKey, basePhysical) with
                { InstalledVersion = "2.0.0.1494", LatestAvailableVersion = "2.0.0.1494", State = ComponentUpdateState.UpToDate, LastCheckUtc = checkedAt },
                ComponentUpdateRecord.CreateInitial(ManagedComponentKind.CounterStrikeSharp, baseKey, basePhysical) with
                { InstalledVersion = "v1.0.381", LatestAvailableVersion = "v1.0.381", State = ComponentUpdateState.UpToDate, LastCheckUtc = checkedAt },
                ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Cs2Fixes, baseKey, basePhysical) with
                { InstalledVersion = null, LatestAvailableVersion = "v2.2.1", State = ComponentUpdateState.Unknown, UpdatePending = false, LastCheckUtc = checkedAt },
                ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Plugins, baseKey, basePhysical) with
                { InstalledVersion = "1 instalado(s)", LatestAvailableVersion = "+1 pendente(s)", State = ComponentUpdateState.UpdateAvailable, UpdatePending = true, LastCheckUtc = checkedAt.AddMinutes(-1) },
                ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Workshop, baseKey, basePhysical) with
                { InstalledVersion = "0 itens", LatestAvailableVersion = "0 itens", State = ComponentUpdateState.UpToDate, LastCheckUtc = checkedAt }
            ],
            []));

        var handler = new FailIfCalledHandler();
        var (coord, _, lifecycle, autoRec, orch) = await CreateCoordinatorAsync(inst, profileDir, handler);
        using var da1 = autoRec;
        await using var d1 = coord;
        await using var d2 = lifecycle;
        await using var d3 = orch;

        await coord.InitializeAsync();
        var summary = coord.GetDashboardSummary();

        // Zero network requests, zero stale pending, no '?' from optional uninstalled CS2Fixes, server offline/RCON ignored!
        Assert.Equal(0, handler.Calls);
        Assert.Equal(ComponentUpdateState.UpToDate, summary.BaseCs2State);
        Assert.Equal(ComponentUpdateState.UpToDate, summary.FrameworksState);
        Assert.Equal(ComponentUpdateState.UpToDate, summary.VerifiedFrameworksState);
        Assert.Equal(ComponentUpdateState.UpToDate, summary.PluginsState);
        Assert.Equal(ComponentUpdateState.UpToDate, summary.WorkshopState);
        Assert.Equal(0, summary.PendingUpdatesCount);
        Assert.Equal(0, summary.ConfirmedPendingItemsCount);

        // Simulated restart with fresh coordinator preserves exact same UpToDate states
        var (coord2, _, lifecycle2, autoRec2, orch2) = await CreateCoordinatorAsync(inst, profileDir, handler);
        using var da2 = autoRec2;
        await using var d4 = coord2;
        await using var d5 = lifecycle2;
        await using var d6 = orch2;

        await coord2.InitializeAsync();
        var afterRestart = coord2.GetDashboardSummary();
        Assert.Equal(0, handler.Calls);
        Assert.Equal(ComponentUpdateState.UpToDate, afterRestart.FrameworksState);
        Assert.Equal(ComponentUpdateState.UpToDate, afterRestart.PluginsState);
        Assert.Equal(0, afterRestart.ConfirmedPendingItemsCount);
    }

    [Fact]
    public async Task FailedChecksAndUnverifiedGitHubPlugins_NeverReportUpToDateOrStalePending()
    {
        var (inst, profileDir) = SetupBase(withMetamod: true, withCss: true, withCs2Fixes: false, pluginFolder: "Brics");
        var checkedAt = DateTimeOffset.UtcNow;

        // 1. Framework check failed
        var verState = new Dictionary<FrameworkKind, FrameworkVerificationRecord>
        {
            [FrameworkKind.MetamodSource] = new(FrameworkKind.MetamodSource, inst.Root, true, "2.0.0.1494", null, null, ExtensionCheckOutcome.Failed, checkedAt, "HTTP 500"),
            [FrameworkKind.CounterStrikeSharp] = new(FrameworkKind.CounterStrikeSharp, inst.Root, true, "v1.0.381", "v1.0.381", 17, ExtensionCheckOutcome.UpToDate, checkedAt)
        };
        File.WriteAllText(Path.Combine(inst.Root, FrameworkManagerService.VerificationStateFileName), JsonSerializer.Serialize(verState));

        // 2. Plugin check failed
        var pluginMeta = new[]
        {
            new
            {
                Id = "css:brics",
                Name = "Brics",
                Framework = "CounterStrikeSharp",
                Version = "2.4.7",
                Author = "Brics",
                Description = "Lab plugin",
                Dependencies = Array.Empty<string>(),
                SourceKind = PluginSourceKind.GitHubRelease,
                SourceReference = "example/brics",
                GitHubRepository = "example/brics",
                InstalledRelease = "2.4.7",
                LastCheckedUtc = checkedAt,
                CheckedBaseRoot = inst.Root,
                CheckedInstalledVersion = "2.4.7",
                CheckOutcome = ExtensionCheckOutcome.Failed,
                CheckErrorMessage = "Rate limit exceeded"
            }
        };
        File.WriteAllText(Path.Combine(inst.Root, "plugins-metadata.json"), JsonSerializer.Serialize(pluginMeta));

        var handler = new FailIfCalledHandler();
        var (coord, _, lifecycle, autoRec, orch) = await CreateCoordinatorAsync(inst, profileDir, handler);
        using var da1 = autoRec;
        await using var d1 = coord;
        await using var d2 = lifecycle;
        await using var d3 = orch;

        int notifications = 0;
        coord.StateChanged += () => notifications++;
        await coord.InitializeAsync();
        var sum = coord.GetDashboardSummary();

        Assert.Equal(ComponentUpdateState.Failed, sum.VerifiedFrameworksState);
        Assert.Equal(ComponentUpdateState.Failed, sum.PluginsState);
        Assert.Equal(0, sum.PendingUpdatesCount);
        Assert.True(notifications > 0);

        // 3. Unverified GitHub plugin maps to Unknown ('?'), NOT UpToDate
        var unverifiedMeta = new[]
        {
            new
            {
                Id = "css:brics",
                Name = "Brics",
                Framework = "CounterStrikeSharp",
                Version = "2.4.7",
                Author = "Brics",
                Description = "Lab plugin",
                Dependencies = Array.Empty<string>(),
                SourceKind = PluginSourceKind.GitHubRelease,
                SourceReference = "example/brics",
                GitHubRepository = "example/brics",
                InstalledRelease = "2.4.7",
                CheckOutcome = ExtensionCheckOutcome.NotChecked
            }
        };
        File.WriteAllText(Path.Combine(inst.Root, "plugins-metadata.json"), JsonSerializer.Serialize(unverifiedMeta));
        var synced = await coord.SyncFromPersistedVerificationAsync();
        Assert.Equal(ComponentUpdateState.Unknown, synced.PluginsState);
    }

    [Fact]
    public async Task LegacyUnknownWithFailureCount_AndWorkshopGhostPending_AreNormalized()
    {
        var (inst, profileDir) = SetupBase(withMetamod: false, withCss: false, withCs2Fixes: false, pluginFolder: null);
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(inst);
        var store = new ComponentUpdateStore();
        await store.SaveAsync(profileDir, new ComponentUpdateStoreDocument(
            1,
            new Dictionary<string, BaseUpdateSettings> { [baseKey] = new(baseKey) },
            [
                ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Cs2Base, baseKey, basePhysical) with
                { State = ComponentUpdateState.Unknown, FailureCount = 2, UpdatePending = true, LastCheckUtc = DateTimeOffset.UtcNow },
                ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Workshop, baseKey, basePhysical) with
                { InstalledVersion = "0 itens", LatestAvailableVersion = "0 itens", State = ComponentUpdateState.UpdateAvailable, UpdatePending = true, LastCheckUtc = DateTimeOffset.UtcNow }
            ],
            []));

        var (coord, _, lifecycle, autoRec, orch) = await CreateCoordinatorAsync(inst, profileDir, new FailIfCalledHandler());
        using var da = autoRec;
        await using var d1 = coord;
        await using var d2 = lifecycle;
        await using var d3 = orch;

        await coord.InitializeAsync();
        var sum = coord.GetDashboardSummary();

        Assert.Equal(ComponentUpdateState.Failed, sum.BaseCs2State);
        Assert.Equal(ComponentUpdateState.UpToDate, sum.WorkshopState);
        Assert.Equal(0, sum.PendingUpdatesCount);
        Assert.Equal(0, sum.ConfirmedPendingItemsCount);
    }
}
