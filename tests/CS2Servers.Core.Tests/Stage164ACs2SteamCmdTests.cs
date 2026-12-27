using System.Net;
using System.Net.Http;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Tests;

public sealed class Stage164ACs2SteamCmdTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage164a-lab-" + Guid.NewGuid().ToString("N"));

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
        public Func<IReadOnlyList<string>, Action<string>, int>? ScriptedRun { get; set; }

        public Task<int> RunAsync(
            string executable,
            string workingDirectory,
            IReadOnlyList<string> args,
            Action<string> onOutput,
            CancellationToken token)
        {
            Invocations.Add([.. args]);
            int code = ScriptedRun?.Invoke(args, onOutput) ?? 0;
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
        private int pid = 41000;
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

    private sealed class DummyHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private (Installation Inst, string ProfileDir, FakeProcessRunner Runner, InstanceLaunchProfile Profile) PrepareEnvironment(
        string localBuildId = "27459479",
        long freeBytes = 50L * 1024 * 1024 * 1024)
    {
        string profileDir = Path.Combine(root, "profile");
        string installRoot = Path.Combine(root, "install");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(installRoot);

        var runner = new FakeProcessRunner();
        var inst = new Installation(installRoot, runner, _ => freeBytes);
        inst.PrepareRoot();
        Directory.CreateDirectory(inst.SteamDirectory);
        File.WriteAllBytes(Path.Combine(inst.SteamDirectory, "steamcmd.exe"), [1, 2, 3, 4]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        File.WriteAllBytes(inst.Executable, [1, 2, 3, 4]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.ManifestPath)!);
        File.WriteAllText(inst.ManifestPath,
            $"\"AppState\"\n{{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"{localBuildId}\"\n}}");
        File.WriteAllText(inst.OperationPath, "Concluída — Base verificada pelo SteamCMD.");

        string csgoDir = Path.Combine(inst.BaseDirectory, "game", "csgo");
        Directory.CreateDirectory(Path.Combine(csgoDir, "cfg"));
        File.WriteAllText(Path.Combine(csgoDir, "gameinfo.gi"),
            "\"GameInfo\"\n{\n\tSearchPaths\n\t{\n\t\tGame_LowViolence\tcsgo_lv\n\t\tGame\tcsgo\n\t}\n}");

        var entry = ProfileStore.NewInstance();
        entry["id"] = "lab-01";
        entry["name"] = "Lab 01";
        entry["config"]!["port"] = 27115;
        File.WriteAllText(Path.Combine(profileDir, "instances.json"),
            $$"""{"instances":[{{entry.ToJsonString()}}]}""");
        var launchProfile = ServerConfigGenerator.ExtractLaunchProfile(entry);
        return (inst, profileDir, runner, launchProfile);
    }

    [Fact]
    public void ComponentStatesAndPinningRules_RespectRequiredContracts()
    {
        var allStates = Enum.GetValues<ComponentUpdateState>();
        Assert.Equal(11, allStates.Length);
        var labels = allStates.Select(s => s.ToDisplayLabel()).ToArray();
        Assert.All(labels, l => Assert.False(string.IsNullOrWhiteSpace(l)));
        Assert.Equal(allStates.Length, labels.Distinct(StringComparer.Ordinal).Count());

        Assert.False(ManagedComponentKind.Cs2Base.SupportsPinning());
        Assert.False(ManagedComponentKind.SteamCmd.SupportsPinning());
        Assert.True(ManagedComponentKind.MetamodSource.SupportsPinning());
        Assert.True(ManagedComponentKind.CounterStrikeSharp.SupportsPinning());
        Assert.True(ManagedComponentKind.Cs2Fixes.SupportsPinning());
        Assert.True(ManagedComponentKind.Plugins.SupportsPinning());
        Assert.True(ManagedComponentKind.Workshop.SupportsPinning());
    }

    [Fact]
    public async Task ComponentUpdateStore_SavesAtomicallyRecoversBackupAndSanitizesCredentials()
    {
        string profileDir = Path.Combine(root, "store-test");
        Directory.CreateDirectory(profileDir);
        var store = new ComponentUpdateStore();

        var initial = ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Cs2Base, "c:/lab/cs2", @"C:\lab\cs2");
        var forcedIllegalPin = initial with
        {
            Policy = ComponentUpdatePolicy.Pinned,
            PinnedVersion = "12345",
            LastResultSummary = "Erro com rcon_password \"SuperSecret123!\" e sv_password \"Pass999\""
        };

        var doc = new ComponentUpdateStoreDocument(
            ComponentUpdateStore.CurrentSchemaVersion,
            new Dictionary<string, BaseUpdateSettings>
            {
                ["c:/lab/cs2"] = new BaseUpdateSettings("c:/lab/cs2", AutomaticUpdatesEnabled: false)
            },
            [forcedIllegalPin],
            []);

        await store.SaveAsync(profileDir, doc);
        // Save a second time so .bak exists
        await store.SaveAsync(profileDir, doc);
        // Corrupt main file and verify .bak fallback recovery + sanitization + Pinned normalization
        await File.WriteAllTextAsync(ComponentUpdateStore.GetStorePath(profileDir), "{ invalid json");

        var loaded = await store.LoadAsync(profileDir);
        var rec = Assert.Single(loaded.Components);
        Assert.Equal(ComponentUpdatePolicy.Manual, rec.Policy);
        Assert.Null(rec.PinnedVersion);
        Assert.DoesNotContain("SuperSecret123!", rec.LastResultSummary ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("Pass999", rec.LastResultSummary ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckCs2BaseAsync_DetectsUpToDateAndNewBuildWithoutValidationOrDownload()
    {
        var (inst, profileDir, runner, profile) = PrepareEnvironment(localBuildId: "27459479");
        var store = new ComponentUpdateStore();
        using var http = new HttpClient(new DummyHttpHandler());
        var fwService = new FrameworkManagerService(http);
        await using var lifecycle = new InstanceLifecycleManager(
            () => inst, new AutoReadyLauncher(), new FakePortProbe(), new FakeProcessInspector());

        string? remoteToReturn = "27459479";
        runner.ScriptedRun = (args, onOut) =>
        {
            Assert.DoesNotContain("+app_update", args);
            Assert.DoesNotContain("validate", args);
            if (remoteToReturn is null)
                return 8;
            onOut($"\"depots\" {{ \"branches\" {{ \"public\" {{ \"buildid\" \"{remoteToReturn}\" }} }} }}");
            return 0;
        };

        var svc = new Cs2AndSteamCmdUpdateService(
            profileDir, () => inst, () => [profile], lifecycle, store, fwService);

        var upToDate = await svc.CheckCs2BaseAsync(inst);
        Assert.Equal(ComponentUpdateState.UpToDate, upToDate.State);
        Assert.False(upToDate.UpdatePending);
        Assert.Equal("27459479", upToDate.InstalledVersion);
        Assert.Equal("27459479", upToDate.LatestAvailableVersion);
        Assert.Equal(0, upToDate.FailureCount);

        // Remote has newer build
        remoteToReturn = "27500001";
        var available = await svc.CheckCs2BaseAsync(inst);
        Assert.Equal(ComponentUpdateState.UpdateAvailable, available.State);
        Assert.True(available.UpdatePending);
        Assert.Equal("27500001", available.LatestAvailableVersion);

        // Remote failure sets Failed, clears UpdatePending, and applies exponential backoff
        remoteToReturn = null;
        var failed = await svc.CheckCs2BaseAsync(inst);
        Assert.Equal(ComponentUpdateState.Failed, failed.State);
        Assert.False(failed.UpdatePending);
        Assert.Equal(1, failed.FailureCount);
        Assert.NotNull(failed.BackoffUntilUtc);
    }

    [Fact]
    public async Task CheckAndUpdateSteamCmdAsync_RunsSelfUpdateAndBlocksWhenMaintenanceLocked()
    {
        var (inst, profileDir, runner, profile) = PrepareEnvironment();
        var store = new ComponentUpdateStore();
        using var http = new HttpClient(new DummyHttpHandler());
        var fwService = new FrameworkManagerService(http);
        await using var lifecycle = new InstanceLifecycleManager(
            () => inst, new AutoReadyLauncher(), new FakePortProbe(), new FakeProcessInspector());

        var svc = new Cs2AndSteamCmdUpdateService(
            profileDir, () => inst, () => [profile], lifecycle, store, fwService);

        var check = await svc.CheckSteamCmdAsync(inst);
        Assert.Equal(ComponentUpdateState.UpToDate, check.State);

        var updateRes = await svc.ApplySteamCmdUpdateAsync(inst, MaintenanceOperationOrigin.Manual);
        Assert.True(updateRes.Succeeded, updateRes.Summary);
        Assert.Contains(runner.Invocations, inv => inv.Contains("+quit"));

        // Lock maintenance.lock externally -> SteamCMD check reports WaitingForMaintenance and update blocks
        using (inst.AcquireMaintenance())
        {
            var busyCheck = await svc.CheckSteamCmdAsync(inst);
            Assert.Equal(ComponentUpdateState.WaitingForMaintenance, busyCheck.State);

            var busyUpdate = await svc.ApplySteamCmdUpdateAsync(inst, MaintenanceOperationOrigin.Manual);
            Assert.False(busyUpdate.Succeeded);
            Assert.Contains("bloqueado", busyUpdate.Summary, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task ApplyCs2BaseUpdateAsync_CreatesRecoveryPointRepairsGameInfoAndAlertsOnIncompatibleFrameworks()
    {
        var (inst, profileDir, runner, profile) = PrepareEnvironment(localBuildId: "27459000");
        string addonsDir = Path.Combine(inst.BaseDirectory, "game", "csgo", "addons");
        Directory.CreateDirectory(Path.Combine(addonsDir, "metamod", "bin", "win64"));
        File.WriteAllBytes(Path.Combine(addonsDir, "metamod", "bin", "win64", "metamod.2.cs2.dll"), [1, 2]);
        Directory.CreateDirectory(Path.Combine(addonsDir, "counterstrikesharp", "bin", "win64"));
        File.WriteAllBytes(Path.Combine(addonsDir, "counterstrikesharp", "bin", "win64", "counterstrikesharp.dll"), [1, 2]);

        var store = new ComponentUpdateStore();
        using var http = new HttpClient(new DummyHttpHandler());
        var fwService = new FrameworkManagerService(http);
        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(
            () => inst, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var autoRecovery = new AutoRecoveryCoordinator(
            lifecycle, id => id == profile.Instance.Id ? profile : null, () => true);

        await using var orchestrator = new MaintenanceOrchestratorService(
            profileDir, () => inst, () => [profile], lifecycle, autoRecovery);
        await orchestrator.InitializeAndRecoverAsync();

        var backupStore = new BackupMetadataStore(profileDir);
        string backupStorage = Path.Combine(root, "backups");
        var bkpSettings = new BackupSettings(backupStorage, BackupComponents.DefaultFull, new BackupRetentionPolicy(5, 30, null), AutoRecoveryPointsEnabled: true);
        await backupStore.SaveSettingsAsync(bkpSettings);
        var backupService = new BackupService(profileDir, () => inst, lifecycle, () => true, backupStore, orchestrator: orchestrator);
        await backupService.SaveSettingsAsync(bkpSettings);

        // Simulate SteamCMD overwriting gameinfo.gi without Metamod line & bumping buildid
        runner.ScriptedRun = (args, onOut) =>
        {
            if (args.Contains("+app_update"))
            {
                File.WriteAllText(Path.Combine(inst.BaseDirectory, "game", "csgo", "gameinfo.gi"),
                    "\"GameInfo\"\n{\n\tSearchPaths\n\t{\n\t\tGame_LowViolence\tcsgo_lv\n\t\tGame\tcsgo\n\t}\n}");
                File.WriteAllText(inst.ManifestPath,
                    "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"27459479\"\n}");
                onOut("Success! App '730' fully installed.");
            }
            return 0;
        };

        // Start instance so orchestrator stops it, updates CS2, repairs gameinfo.gi, restarts it once, and detects post-update CSS failure
        await lifecycle.StartAsync(profile);
        Assert.Equal(1, launcher.StartCount);

        var svc = new Cs2AndSteamCmdUpdateService(
            profileDir,
            () => inst,
            () => [profile],
            lifecycle,
            store,
            fwService,
            orchestrator: orchestrator,
            backupService: backupService,
            customRconExtensionQuery: (_, _, _) => Task.FromResult(new Dictionary<string, (PluginServerLoadState, string)>(StringComparer.OrdinalIgnoreCase)
            {
                ["metamod:source"] = (PluginServerLoadState.ConfirmedLoaded, "Metamod OK"),
                ["counterstrikesharp"] = (PluginServerLoadState.FailedToLoad, "CSS symbol mismatch")
            }));

        var res = await svc.ApplyCs2BaseUpdateAsync(inst, MaintenanceOperationOrigin.Manual);
        Assert.False(res.Succeeded);
        Assert.True(res.RequiresRecovery);
        Assert.Equal(2, launcher.StartCount); // initial start + single post-update restart (no infinite loop)
        Assert.True(FrameworkManagerService.IsGameInfoConfigured(Path.Combine(inst.BaseDirectory, "game", "csgo", "gameinfo.gi")));
        Assert.NotNull(res.BackupReference);
        Assert.True(File.Exists(res.BackupReference));

        var doc = await store.LoadAsync(profileDir);
        var (baseKey, _) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(inst);
        Assert.True(doc.BaseSettings[baseKey].HasPriorityAlert);
        Assert.Equal(ComponentUpdateState.Incompatible, doc.Components.First(c => c.ComponentKind == ManagedComponentKind.Cs2Base).State);
        Assert.Equal(ComponentUpdateState.Incompatible, doc.Components.First(c => c.ComponentKind == ManagedComponentKind.CounterStrikeSharp).State);
    }

    [Fact]
    public async Task ApplyCs2BaseUpdateAsync_FailsCleanlyOnInsufficientDiskSpace()
    {
        var (inst, profileDir, _, profile) = PrepareEnvironment(freeBytes: 500L * 1024 * 1024); // only 500 MiB free
        var store = new ComponentUpdateStore();
        using var http = new HttpClient(new DummyHttpHandler());
        var fwService = new FrameworkManagerService(http);
        await using var lifecycle = new InstanceLifecycleManager(
            () => inst, new AutoReadyLauncher(), new FakePortProbe(), new FakeProcessInspector());

        var svc = new Cs2AndSteamCmdUpdateService(
            profileDir, () => inst, () => [profile], lifecycle, store, fwService);

        var res = await svc.ApplyCs2BaseUpdateAsync(inst, MaintenanceOperationOrigin.Manual);
        Assert.False(res.Succeeded);
        Assert.Contains("Espaço insuficiente", res.Summary, StringComparison.OrdinalIgnoreCase);
    }
}
