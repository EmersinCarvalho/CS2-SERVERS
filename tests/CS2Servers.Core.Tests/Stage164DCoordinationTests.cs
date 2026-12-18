using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Tests;

public sealed class Stage164DCoordinationTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage164d-lab-" + Guid.NewGuid().ToString("N"));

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
        private int pid = 44000;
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

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public int RunCount { get; private set; }
        public Task<int> RunAsync(string executable, string workingDirectory, IReadOnlyList<string> args, Action<string> onOutput, CancellationToken token)
        {
            RunCount++;
            return Task.FromResult(0);
        }
    }

    private sealed class DummyHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private (Installation Inst, string ProfileDir, InstanceLaunchProfile Profile, FakeProcessRunner Runner) PrepareEnv()
    {
        string profileDir = Path.Combine(root, "profile-" + Guid.NewGuid().ToString("N")[..6]);
        string installRoot = Path.Combine(root, "install-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(installRoot);

        var runner = new FakeProcessRunner();
        var inst = new Installation(installRoot, runner, _ => Installation.FreshInstallRequiredBytes);
        inst.PrepareRoot();
        Directory.CreateDirectory(inst.SteamDirectory);
        File.WriteAllBytes(Path.Combine(inst.SteamDirectory, "steamcmd.exe"), [1, 2, 3]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        File.WriteAllBytes(inst.Executable, [1, 2, 3]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.ManifestPath)!);
        File.WriteAllText(inst.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"27459479\"\n}");
        File.WriteAllText(inst.OperationPath, "Concluída — Base verificada.");

        string csgoDir = Path.Combine(inst.BaseDirectory, "game", "csgo");
        Directory.CreateDirectory(Path.Combine(csgoDir, "addons", "metamod"));
        File.WriteAllText(Path.Combine(csgoDir, "gameinfo.gi"), "Game\tcsgo/addons/metamod");

        var entry = ProfileStore.NewInstance();
        entry["id"] = "lab-01";
        entry["name"] = "Lab 01";
        entry["config"]!["port"] = 27115;
        File.WriteAllText(Path.Combine(profileDir, "instances.json"), $$"""{"instances":[{{entry.ToJsonString()}}]}""");
        return (inst, profileDir, ServerConfigGenerator.ExtractLaunchProfile(entry), runner);
    }

    [Fact]
    public async Task ExecuteBatchAsync_Orders14StepPipelineSingleRestartAndRunsPostRestartValidatorInsideLease()
    {
        var (inst, profileDir, profile, _) = PrepareEnv();
        var launcher = new AutoReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, launcher, new FakePortProbe(), new FakeProcessInspector());
        using var rcon = new RconService(() => inst, lifecycle, new ScriptedRconClient((_, cmd) =>
            Task.FromResult<IReadOnlyList<string>>(cmd == "status"
                ? ["hostname : Lab", "players  : 0 humans, 0 bots (10 max)", "---------players--------", "#end"]
                : [])));
        using var autoRec = new AutoRecoveryCoordinator(lifecycle, id => id == profile.Instance.Id ? profile : null, () => true);
        await using var orch = new MaintenanceOrchestratorService(profileDir, () => inst, () => [profile], lifecycle, autoRec, rcon);
        await orch.InitializeAndRecoverAsync();

        await lifecycle.StartAsync(profile);
        for (int i = 0; i < 40 && lifecycle.GetSnapshot("lab-01").State != InstanceLifecycleState.Ready; i++)
            await Task.Delay(25);
        int startsBeforeBatch = launcher.StartCount;

        var executedOrder = new List<string>();
        bool leaseHeldDuringPostValidator = false;

        orch.RegisterHandler(MaintenanceOperationKind.SteamCmdUpdate, (_, _, _) => { executedOrder.Add("SteamCmd"); return Task.FromResult(new MaintenanceHandlerResult(true, "OK")); });
        orch.RegisterHandler(MaintenanceOperationKind.Cs2BaseUpdate, (_, _, _) => { executedOrder.Add("Cs2Base"); return Task.FromResult(new MaintenanceHandlerResult(true, "OK")); });
        orch.RegisterHandler(MaintenanceOperationKind.FrameworkUpdate, (op, _, _) => { executedOrder.Add($"Framework:{op.PayloadJson}"); return Task.FromResult(new MaintenanceHandlerResult(true, "OK")); });
        orch.RegisterHandler(MaintenanceOperationKind.PluginUpdate, (_, _, _) => { executedOrder.Add("Plugins"); return Task.FromResult(new MaintenanceHandlerResult(true, "OK")); });
        orch.RegisterHandler(MaintenanceOperationKind.WorkshopUpdate, (_, _, _) => { executedOrder.Add("Workshop"); return Task.FromResult(new MaintenanceHandlerResult(true, "OK")); });

        orch.RegisterPostRestartValidator(MaintenanceOperationKind.Cs2BaseUpdate, (_, _, prior, _) =>
        {
            // An unauthorized external instance or out-of-scope caller must still see the active lease held during post-restart validation
            leaseHeldDuringPostValidator = orch.IsInstanceStartBlocked("lab-02", inst.BaseDirectory);
            executedOrder.Add("PostValidate:Cs2Base");
            return Task.FromResult(prior with { Summary = "Validado pós-reinício" });
        });

        // Enqueue deliberately out of order: Workshop first, CSS before Metamod, Cs2Base last.
        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.WorkshopUpdate, MaintenanceOperationOrigin.Manual, "WS", inst.BaseDirectory, ["lab-01"], DeduplicationKey: "k1", ForceAuthorization: true));
        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Manual, "Plugins", inst.BaseDirectory, ["lab-01"], DeduplicationKey: "k2", ForceAuthorization: true));
        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.FrameworkUpdate, MaintenanceOperationOrigin.Manual, "CSS", inst.BaseDirectory, ["lab-01"], DeduplicationKey: "k3", PayloadJson: "CounterStrikeSharp", ForceAuthorization: true));
        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.FrameworkUpdate, MaintenanceOperationOrigin.Manual, "MM", inst.BaseDirectory, ["lab-01"], DeduplicationKey: "k4", PayloadJson: "MetamodSource", ForceAuthorization: true));
        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.Cs2BaseUpdate, MaintenanceOperationOrigin.Manual, "CS2", inst.BaseDirectory, ["lab-01"], DeduplicationKey: "k5", ForceAuthorization: true));
        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.SteamCmdUpdate, MaintenanceOperationOrigin.Manual, "SteamCMD", inst.BaseDirectory, ["lab-01"], DeduplicationKey: "k6", ForceAuthorization: true));

        await orch.ProcessPendingAsync();

        Assert.Equal(["SteamCmd", "Cs2Base", "Framework:MetamodSource", "Framework:CounterStrikeSharp", "Plugins", "Workshop", "PostValidate:Cs2Base"], executedOrder);
        Assert.True(leaseHeldDuringPostValidator);
        // Single unified restart after all 6 operations in the batch
        Assert.Equal(startsBeforeBatch + 1, launcher.StartCount);
        Assert.False(orch.IsBaseLockedForIncompatible(inst.BaseDirectory, MaintenanceOperationKind.Cs2BaseUpdate));
    }

    [Fact]
    public async Task ExecuteBatchAsync_AbortsDependentDownstreamStepsWhenUpstreamFails()
    {
        var (inst, profileDir, profile, _) = PrepareEnv();
        await using var lifecycle = new InstanceLifecycleManager(() => inst, new AutoReadyLauncher(), new FakePortProbe(), new FakeProcessInspector());
        using var autoRec = new AutoRecoveryCoordinator(lifecycle, _ => null, () => true);
        await using var orch = new MaintenanceOrchestratorService(profileDir, () => inst, () => [profile], lifecycle, autoRec);
        await orch.InitializeAndRecoverAsync();

        var ran = new List<string>();
        orch.RegisterHandler(MaintenanceOperationKind.FrameworkUpdate, (op, _, _) =>
        {
            ran.Add(op.PayloadJson ?? "");
            bool ok = op.PayloadJson != "MetamodSource";
            return Task.FromResult(new MaintenanceHandlerResult(ok, ok ? "OK" : "Falha simulada no Metamod"));
        });
        orch.RegisterHandler(MaintenanceOperationKind.PluginUpdate, (_, _, _) => { ran.Add("Plugins"); return Task.FromResult(new MaintenanceHandlerResult(true, "OK")); });
        orch.RegisterHandler(MaintenanceOperationKind.WorkshopUpdate, (_, _, _) => { ran.Add("Workshop"); return Task.FromResult(new MaintenanceHandlerResult(true, "OK")); });

        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.FrameworkUpdate, MaintenanceOperationOrigin.Manual, "Metamod", inst.BaseDirectory, [], DeduplicationKey: "mm", PayloadJson: "MetamodSource", ForceAuthorization: true));
        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.FrameworkUpdate, MaintenanceOperationOrigin.Manual, "CSS", inst.BaseDirectory, [], DeduplicationKey: "css", PayloadJson: "CounterStrikeSharp", ForceAuthorization: true));
        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Manual, "Plugins", inst.BaseDirectory, [], DeduplicationKey: "plug", ForceAuthorization: true));
        await orch.EnqueueAsync(new MaintenanceOperationRequest(MaintenanceOperationKind.WorkshopUpdate, MaintenanceOperationOrigin.Manual, "Workshop", inst.BaseDirectory, [], DeduplicationKey: "ws", ForceAuthorization: true));

        await orch.ProcessPendingAsync();

        // CounterStrikeSharp and Plugins MUST be aborted because MetamodSource failed; Workshop does not depend on Metamod.
        Assert.Equal(["MetamodSource", "Workshop"], ran);
        var allOps = orch.GetSnapshot().Queue.Concat(orch.GetSnapshot().History).ToArray();
        var cssRec = allOps.First(h => h.PayloadJson == "CounterStrikeSharp");
        Assert.Contains("Etapa dependente cancelada", cssRec.FailureReason ?? cssRec.ResultSummary ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CentralUpdateCoordinator_EnforcesPinRulesHonorsNextCheckScheduleAndNeverFalselyReportsUpToDate()
    {
        var (inst, profileDir, profile, runner) = PrepareEnv();
        var fwHttpCalls = 0;
        using var http = new HttpClient(new DummyHttpHandler(req =>
        {
            fwHttpCalls++;
            if (req.RequestUri!.AbsolutePath.EndsWith("/roflmuffin/CounterStrikeSharp/releases/latest", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"tag_name":"v1.0.381","assets":[{"name":"counterstrikesharp-with-runtime-windows-v1.0.381.zip","browser_download_url":"https://github.com/roflmuffin/CounterStrikeSharp/releases/download/v1.0.381/counterstrikesharp-with-runtime-windows-v1.0.381.zip"}]}""", Encoding.UTF8, "application/json") };
            if (req.RequestUri.AbsolutePath.Contains("/alliedmodders/metamod-source/releases", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"tag_name":"2.0.0.1494","draft":false,"prerelease":false,"assets":[{"name":"mmsource-2.0.0-git1494-windows.zip","browser_download_url":"https://github.com/alliedmodders/metamod-source/releases/download/2.0.0.1494/mmsource-2.0.0-git1494-windows.zip"}]}]""", Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        await using var lifecycle = new InstanceLifecycleManager(() => inst, new AutoReadyLauncher(), new FakePortProbe(), new FakeProcessInspector());
        using var autoRec = new AutoRecoveryCoordinator(lifecycle, id => id == profile.Instance.Id ? profile : null, () => true);
        await using var orch = new MaintenanceOrchestratorService(profileDir, () => inst, () => [profile], lifecycle, autoRec);
        await orch.InitializeAndRecoverAsync();

        var fw = new FrameworkManagerService(http);
        var ws = new SteamWorkshopService(http, runner);
        var pm = new PluginManagerService(http);
        var compStore = new ComponentUpdateStore();

        // Pre-seed NextCheckUtc in the future for all components to verify startup scheduler tick does NOT flood remote APIs.
        var futureNow = DateTimeOffset.UtcNow.AddHours(1);
        var (baseKey, basePhysical) = Cs2AndSteamCmdUpdateService.ResolveBaseIdentity(inst);
        var seeded = Enum.GetValues<ManagedComponentKind>()
            .Select(k => ComponentUpdateRecord.CreateInitial(k, baseKey, basePhysical, futureNow) with
            {
                LastCheckUtc = DateTimeOffset.UtcNow.AddMinutes(-2),
                State = ComponentUpdateState.Unknown
            })
            .ToArray();
        await compStore.SaveAsync(profileDir, new ComponentUpdateStoreDocument(1, new Dictionary<string, BaseUpdateSettings> { [baseKey] = new BaseUpdateSettings(baseKey) }, seeded, []));

        await using var coord = new CentralUpdateCoordinatorService(
            profileDir,
            () => inst,
            () => [profile],
            lifecycle,
            orch,
            fw,
            ws,
            pm,
            store: compStore,
            queryRemoteBuild: (_, _) => Task.FromResult(new Cs2RemoteBuildCheckResult(true, "27459479", "OK")));

        await coord.InitializeAsync();

        // Unchecked / Unknown summary must NEVER claim "Atualizado"
        var summary = coord.GetDashboardSummary();
        Assert.DoesNotContain("Atualizado", summary.BaseCs2Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Atualizado", summary.FrameworksText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Atualizado", summary.WorkshopText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Não verificado", summary.BaseCs2Text);

        // Scheduler tick skips fresh records -> 0 remote calls
        await coord.OnSchedulerTickAsync();
        Assert.Equal(0, fwHttpCalls);
        Assert.Equal(0, runner.RunCount);

        // Disallow Pinned on CS2 Base & SteamCMD
        await Assert.ThrowsAsync<ArgumentException>(() => coord.UpdateComponentPolicyAsync(ManagedComponentKind.Cs2Base, ComponentUpdatePolicy.Pinned, false, 15, "123"));
        await Assert.ThrowsAsync<ArgumentException>(() => coord.UpdateComponentPolicyAsync(ManagedComponentKind.SteamCmd, ComponentUpdatePolicy.Pinned, false, 1440, "123"));

        // Allow Pinned on CounterStrikeSharp
        var cssUpdated = await coord.UpdateComponentPolicyAsync(ManagedComponentKind.CounterStrikeSharp, ComponentUpdatePolicy.Pinned, false, 180, "v1.0.381");
        Assert.Equal(ComponentUpdatePolicy.Pinned, cssUpdated.Policy);
        Assert.Equal(180, cssUpdated.CheckIntervalMinutes);
    }
}
