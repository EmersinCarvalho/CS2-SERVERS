using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Operations;
using CS2Servers.Worker.Ipc;

namespace CS2Servers.Worker.Tests;

public sealed class Stage165CIpcTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage165c-ipc-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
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
        public ProcessResourceMetrics? TryReadMetrics() => new(TimeSpan.FromSeconds(1), 35L * 1024 * 1024, 42L * 1024 * 1024);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher : IManagedProcessLauncher
    {
        private int nextPid = 52000;
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            var proc = new FakeManagedProcess(Interlocked.Increment(ref nextPid), DateTimeOffset.UtcNow);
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

    private sealed class ConfigurableRconClient(Func<string, string, int, Task<IReadOnlyList<string>>> handler) : IRconClient
    {
        public Task<IReadOnlyList<string>> ExecuteAsync(
            string host,
            int port,
            string password,
            string command,
            TimeSpan? timeout = null,
            CancellationToken token = default) =>
            handler(command, password, port);
    }

    private async Task<string> SeedProfileAsync(string rconSecret)
    {
        string profDir = Path.Combine(root, "prof-" + Guid.NewGuid().ToString("N")[..6]);
        string instRoot = Path.Combine(root, "inst-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(profDir);
        Directory.CreateDirectory(instRoot);

        var inst = new Installation(instRoot, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        inst.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        File.WriteAllBytes(inst.Executable, [1, 2, 3]);
        Directory.CreateDirectory(Path.GetDirectoryName(inst.ManifestPath)!);
        File.WriteAllText(inst.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"27459479\"\n}");
        File.WriteAllText(inst.OperationPath, "Concluída — IPC Lab.");
        await InstallationPathConfig.SaveSelectedRootAsync(instRoot, profDir);

        var ps = new ProfileStore(profDir);
        var snap = await ps.ReadAsync();
        var i1 = ProfileStore.NewInstance();
        i1["id"] = "lab-01";
        i1["name"] = "Lab 01";
        i1["config"]!["port"] = 27115;
        i1["config"]!["password"] = rconSecret;
        ProfileStore.Entries(snap).Add(i1);
        await ps.SaveAsync(snap, snap.Document);
        return profDir;
    }

    [Fact]
    public void NamedPipeIpcServer_PipeSecurity_AllowsCurrentUserOnlyAndDeniesNetworkAndAnonymous()
    {
        if (!OperatingSystem.IsWindows()) return;

        var sec = NamedPipeIpcServer.BuildSecurePipeSecurity();
        var rules = sec.GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToArray();

        using var id = WindowsIdentity.GetCurrent();
        string currentSid = id.User!.Value;
        string networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null).Value;
        string anonSid = new SecurityIdentifier(WellKnownSidType.AnonymousSid, null).Value;
        string worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null).Value;

        Assert.Contains(rules, r => r.IdentityReference.Value == currentSid && r.AccessControlType == AccessControlType.Allow && r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        Assert.Contains(rules, r => r.IdentityReference.Value == networkSid && r.AccessControlType == AccessControlType.Deny);
        Assert.Contains(rules, r => r.IdentityReference.Value == anonSid && r.AccessControlType == AccessControlType.Deny);
        Assert.DoesNotContain(rules, r => r.IdentityReference.Value == worldSid && r.AccessControlType == AccessControlType.Allow);
    }

    [Fact]
    public async Task NamedPipeIpcServer_RejectsProtocolMismatch_DisallowedCommands_AndOversizedFrames()
    {
        string profDir = await SeedProfileAsync("PassIpcGuard!");
        await using var engine = new WorkerRuntimeEngine(
            profDir,
            new FakeLauncher(),
            new FakePortProbe(),
            new FakeProcessInspector());
        await engine.StartAsync();

        await using var ipc = new NamedPipeIpcServer(engine);
        ipc.Start();

        // 1. Protocol mismatch
        var mismatchReq = new IpcRequestEnvelope(999, "corr-ver", IpcCommands.Ping, null, DateTimeOffset.UtcNow);
        var mismatchResp = await SendRawEnvelopeAsync(ipc.CommandPipeName, mismatchReq);
        Assert.False(mismatchResp.Succeeded);
        Assert.Equal("corr-ver", mismatchResp.CorrelationId);
        Assert.Equal(IpcErrorCode.ProtocolMismatch, mismatchResp.ErrorCode);

        // 2. Disallowed command
        var forbiddenReq = new IpcRequestEnvelope(IpcProtocol.CurrentVersion, "corr-bad", "ExecuteArbitraryShell", null, DateTimeOffset.UtcNow);
        var forbiddenResp = await SendRawEnvelopeAsync(ipc.CommandPipeName, forbiddenReq);
        Assert.False(forbiddenResp.Succeeded);
        Assert.Equal("corr-bad", forbiddenResp.CorrelationId);
        Assert.Equal(IpcErrorCode.Unauthorized, forbiddenResp.ErrorCode);

        // 3. Oversized > 4 MiB frame header rejected without crashing Worker
        await using (var rawPipe = new NamedPipeClientStream(".", ipc.CommandPipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await rawPipe.ConnectAsync(3000);
            byte[] len = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, IpcProtocol.MaxMessageBytes + 4096);
            await rawPipe.WriteAsync(len);
            await rawPipe.FlushAsync();

            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            string? errRaw = await IpcProtocol.ReadFrameAsync(rawPipe, readCts.Token);
            if (!string.IsNullOrWhiteSpace(errRaw))
            {
                var errEnv = JsonSerializer.Deserialize<IpcResponseEnvelope>(errRaw, JsonOptions);
                Assert.NotNull(errEnv);
                Assert.False(errEnv!.Succeeded);
                Assert.Equal(IpcErrorCode.PayloadTooLarge, errEnv.ErrorCode);
            }
        }

        // Verify Worker remains completely responsive after hostile frames
        await using var client = new WorkerIpcClient(profDir);
        var pong = await client.TryPingAsync(3000);
        Assert.NotNull(pong);
        Assert.True(pong!.IsOnline);
    }

    [Fact]
    public async Task WorkerIpcClient_CorrelatesRequests_HandlesTimeout_AndRedactsCredentials()
    {
        const string secretPass = "UltraSecretDpapiRcon2026!";
        string? observedRconPass = null;
        string profDir = await SeedProfileAsync(secretPass);
        var rconClient = new ConfigurableRconClient(async (cmd, pass, _) =>
        {
            if (cmd.StartsWith("slow_cmd", StringComparison.Ordinal))
            {
                await Task.Delay(2500);
                return ["late"];
            }
            Assert.False(string.IsNullOrWhiteSpace(pass));
            observedRconPass = pass;
            return ["hostname: Test", "map: de_mirage", "players: 0 humans, 0 bots (10 max)"];
        });

        await using var engine = new WorkerRuntimeEngine(
            profDir,
            new FakeLauncher(),
            new FakePortProbe(),
            new FakeProcessInspector(),
            rconClient);
        await engine.StartAsync();

        await using var ipc = new NamedPipeIpcServer(engine);
        ipc.Start();

        await using var client = new WorkerIpcClient(profDir);
        var snap = await client.SendAsync<OperationalSnapshotDto>(IpcCommands.GetOperationalSnapshot);
        Assert.Single(snap.Instances);

        var started = await client.SendAsync<InstanceRuntimeDto>(IpcCommands.StartInstance, new InstanceCommandRequest("lab-01", "Teste IPC"));
        Assert.Contains(started.State, new[] { "ProcessCreated", "Ready" });
        await Task.Delay(80);

        var rconOk = await client.SendAsync<RconCommandResponse>(IpcCommands.SendRcon, new RconCommandRequest("lab-01", "status"));
        Assert.True(rconOk.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(observedRconPass));

        // Short client timeout must raise TimeoutException cleanly
        await Assert.ThrowsAsync<TimeoutException>(() =>
            client.SendAsync<RconCommandResponse>(IpcCommands.SendRcon, new RconCommandRequest("lab-01", "slow_cmd"), timeoutMs: 300));

        // Zero secrets (neither DPAPI .rcon.protected nor sv_password) in Worker & IPC diagnostics/logs
        var diag = await client.SendAsync<WorkerDiagnosticsDto>(IpcCommands.GetDiagnostics);
        string combinedLogs = string.Join('\n', diag.RecentWorkerLogs) + "\n" + string.Join('\n', diag.RecentIpcLogs);
        Assert.DoesNotContain(secretPass, combinedLogs);
        Assert.DoesNotContain(observedRconPass!, combinedLogs);

        var stopped = await client.SendAsync<InstanceRuntimeDto>(IpcCommands.StopInstance, new InstanceCommandRequest("lab-01", "Fim teste"));
        Assert.Equal("Stopped", stopped.State);
    }

    [Fact]
    public async Task WorkerIpcClient_SubscribesToEvents_Reconnects_AndResyncsAfterWorkerRestart()
    {
        string profDir = await SeedProfileAsync("ReconnectPass99!");
        var client = new WorkerIpcClient(profDir);

        var events = new List<IpcEventEnvelope>();
        var firstConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconnectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        client.ConnectionStateChanged += (ok, _) =>
        {
            if (ok) firstConnected.TrySetResult();
            else disconnectedTcs.TrySetResult();
        };
        client.Reconnected += () => reconnectedTcs.TrySetResult();
        client.EventReceived += evt => { lock (events) events.Add(evt); };

        // Start first Worker + IPC
        var engine1 = new WorkerRuntimeEngine(profDir, new FakeLauncher(), new FakePortProbe(), new FakeProcessInspector());
        await engine1.StartAsync();
        var ipc1 = new NamedPipeIpcServer(engine1);
        ipc1.Start();

        client.StartEventSubscription(autoReconnect: true);
        await firstConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await client.SendAsync<InstanceRuntimeDto>(IpcCommands.StartInstance, new InstanceCommandRequest("lab-01"));
        await Task.Delay(150);
        lock (events)
        {
            Assert.Contains(events, e => e.Kind is IpcEventKind.Heartbeat or IpcEventKind.InstanceStateChanged);
        }

        // Stop IPC & Worker #1 -> client detects disconnect cleanly
        await ipc1.DisposeAsync();
        await engine1.DisposeAsync(stopManagedServers: false);
        await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Start Worker #2 + IPC #2 on the same profile -> client reconnects automatically!
        await using var engine2 = new WorkerRuntimeEngine(profDir, new FakeLauncher(), new FakePortProbe(), new FakeProcessInspector());
        await engine2.StartAsync();
        await using var ipc2 = new NamedPipeIpcServer(engine2);
        ipc2.Start();

        await reconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(8));
        var freshSnap = await client.SendAsync<OperationalSnapshotDto>(IpcCommands.GetOperationalSnapshot);
        Assert.True(freshSnap.Worker.IsOnline);
        Assert.NotEqual(engine1.SessionRunId, freshSnap.Worker.SessionRunId);

        await client.DisposeAsync();
    }

    private static async Task<IpcResponseEnvelope> SendRawEnvelopeAsync(string pipeName, IpcRequestEnvelope req)
    {
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(3000);
        await IpcProtocol.WriteFrameAsync(pipe, JsonSerializer.Serialize(req, JsonOptions), CancellationToken.None);
        string? raw = await IpcProtocol.ReadFrameAsync(pipe, CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(raw));
        return JsonSerializer.Deserialize<IpcResponseEnvelope>(raw!, JsonOptions)!;
    }
}
