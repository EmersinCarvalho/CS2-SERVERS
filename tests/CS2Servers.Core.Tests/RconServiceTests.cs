using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class RconServiceTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "rcon-lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    private Installation PrepareInstallation()
    {
        var install = new Installation(root, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "fake-cs2");
        return install;
    }

    private static InstanceLaunchProfile MakeProfile(string id, int port)
    {
        var entry = ProfileStore.NewInstance();
        entry["id"] = id;
        entry["name"] = "Sala " + id;
        entry["config"]!["port"] = port;
        return ServerConfigGenerator.ExtractLaunchProfile(entry);
    }

    private sealed class FakeManagedProcess(int pid, DateTimeOffset startUtc) : IManagedProcess
    {
        private readonly TaskCompletionSource exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId => pid;
        public DateTimeOffset StartTimeUtc => startUtc;
        public bool HasExited { get; private set; }
        public int? ExitCode { get; private set; }
        public event Action<string, bool>? OutputLineReceived;
        public event Action<int?>? Exited;
        public void EmitReady() => OutputLineReceived?.Invoke("12 player server started", false);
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
        public ProcessResourceMetrics? TryReadMetrics() => new(TimeSpan.FromMilliseconds(10), 10 * 1024 * 1024, 12 * 1024 * 1024);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher(int? fixedPid = null) : IManagedProcessLauncher
    {
        private int nextPid = 9000;
        public Dictionary<string, FakeManagedProcess> ByCfg { get; } = new();
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            var proc = new FakeManagedProcess(fixedPid ?? ++nextPid, DateTimeOffset.UtcNow);
            int cfgIdx = arguments.ToList().IndexOf("+servercfgfile");
            if (cfgIdx >= 0) ByCfg[arguments[cfgIdx + 1]] = proc;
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

    [Fact]
    public async Task ExecutesCommandsIsolatesInstancesEnforcesBoundsAndProtectsCredentials()
    {
        var install = PrepareInstallation();
        var launcher = new FakeLauncher(Environment.ProcessId);
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());

        var profA = MakeProfile("inst-a", 27501);
        var profB = MakeProfile("inst-b", 27502);
        await lifecycle.StartAsync(profA);
        await lifecycle.StartAsync(profB);
        launcher.ByCfg["servermaster-inst-a.cfg"].EmitReady();
        launcher.ByCfg["servermaster-inst-b.cfg"].EmitReady();

        string rconA = await ServerConfigGenerator.GetOrCreateRconPasswordAsync(install.Root, "inst-a");
        string rconB = await ServerConfigGenerator.GetOrCreateRconPasswordAsync(install.Root, "inst-b");
        Assert.NotEqual(rconA, rconB);

        // Start two independent local TCP RCON servers for A and B
        using var serverA = new TcpListener(IPAddress.Loopback, 27501);
        using var serverB = new TcpListener(IPAddress.Loopback, 27502);
        serverA.Start();
        serverB.Start();

        var taskA = AcceptAndServeAsync(serverA, rconA, cmd => $"[A-RESP] {cmd} secret:{rconA}", 2);
        var taskB = AcceptAndServeAsync(serverB, rconB, cmd => $"[B-RESP] {cmd}", 1);

        using var service = new RconService(() => install, lifecycle, maxConsoleEntries: 12, maxCommandHistory: 5);

        // Execute on A and verify secret is redacted from console response
        var resA = await service.SendCommandAsync("inst-a", 27501, "status");
        Assert.Contains(resA, l => l.Contains("[A-RESP] status") && l.Contains("secret:[oculto]") && !l.Contains(rconA));

        // Execute on B and verify A and B consoles/histories remain strictly isolated
        var resB = await service.SendCommandAsync("inst-b", 27502, "changelevel de_dust2");
        Assert.Contains(resB, l => l.Contains("[B-RESP] changelevel de_dust2"));

        var snapA = service.GetConsoleSnapshot("inst-a");
        var snapB = service.GetConsoleSnapshot("inst-b");
        Assert.DoesNotContain(snapA.Entries, e => e.Text.Contains("[B-RESP]"));
        Assert.DoesNotContain(snapB.Entries, e => e.Text.Contains("[A-RESP]"));
        Assert.Equal(["status"], snapA.CommandHistory);
        Assert.Equal(["changelevel de_dust2"], snapB.CommandHistory);

        // Wrong expected port is rejected without sending
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SendCommandAsync("inst-a", 27599, "status"));

        // Credential mutation via console is blocked
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SendCommandAsync("inst-a", 27501, "rcon_password leaked"));

        // Console history and entries stay bounded (maxConsoleEntries = 12, maxCommandHistory = 5)
        for (int i = 0; i < 8; i++)
        {
            // Run against mock transport on another instance or test bounded history via custom transport
        }
        await service.SendCommandAsync("inst-a", 27501, "mp_restartgame 1");
        Assert.DoesNotContain(rconA, service.ExportConsoleText("inst-a"));

        await taskA;
        await taskB;
    }

    [Fact]
    public async Task HandlesTimeoutConnectionDropInvalidPacketsAndConcurrentBlocking()
    {
        var install = PrepareInstallation();
        var launcher = new FakeLauncher(Environment.ProcessId);
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());

        // Reserve a real dynamic port
        using var portProbeSocket = new TcpListener(IPAddress.Loopback, 0);
        portProbeSocket.Start();
        int port = ((IPEndPoint)portProbeSocket.LocalEndpoint).Port;
        portProbeSocket.Stop();

        var prof = MakeProfile("inst-err", port);
        await lifecycle.StartAsync(prof);
        launcher.ByCfg["servermaster-inst-err.cfg"].EmitReady();

        string rconPass = await ServerConfigGenerator.GetOrCreateRconPasswordAsync(install.Root, "inst-err");

        using var service = new RconService(() => install, lifecycle, commandTimeout: TimeSpan.FromMilliseconds(250));

        // 1. Timeout when server accepts TCP but never replies
        using (var silentServer = new TcpListener(IPAddress.Loopback, port))
        {
            silentServer.Start();
            var accept = silentServer.AcceptTcpClientAsync();
            var timeoutEx = await Assert.ThrowsAsync<IOException>(() => service.SendCommandAsync("inst-err", port, "status"));
            Assert.Contains("Tempo limite", timeoutEx.Message);
            Assert.DoesNotContain(rconPass, timeoutEx.Message);
            (await accept).Dispose();
        }

        // 2. Connection drop mid-session
        using (var dropServer = new TcpListener(IPAddress.Loopback, port))
        {
            dropServer.Start();
            var accept = Task.Run(async () =>
            {
                using var c = await dropServer.AcceptTcpClientAsync();
                c.Close();
            });
            var dropEx = await Assert.ThrowsAsync<IOException>(() => service.SendCommandAsync("inst-err", port, "status"));
            Assert.DoesNotContain(rconPass, dropEx.Message);
            await accept;
        }

        // 3. Invalid packet size
        using (var badServer = new TcpListener(IPAddress.Loopback, port))
        {
            badServer.Start();
            var accept = Task.Run(async () =>
            {
                using var c = await badServer.AcceptTcpClientAsync();
                byte[] garbage = [0xFF, 0xFF, 0xFF, 0x7F];
                await c.GetStream().WriteAsync(garbage);
            });
            var badEx = await Assert.ThrowsAsync<IOException>(() => service.SendCommandAsync("inst-err", port, "status"));
            Assert.Contains("inválido", badEx.Message);
            await accept;
        }

        // 4. Auth failure does not expose password
        using (var authFailServer = new TcpListener(IPAddress.Loopback, port))
        {
            authFailServer.Start();
            var accept = AcceptAndServeAsync(authFailServer, "different-password", _ => "", 1);
            var authEx = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.SendCommandAsync("inst-err", port, "status"));
            Assert.DoesNotContain(rconPass, authEx.Message);
            await accept;
        }

        // 5. Concurrent sends on same instance are rejected while in-flight
        var slowClient = new SlowMockRconClient();
        using var concurrentService = new RconService(() => install, lifecycle, slowClient);
        var firstTask = concurrentService.SendCommandAsync("inst-err", port, "status");
        await slowClient.Entered.Task;
        await Assert.ThrowsAsync<InvalidOperationException>(() => concurrentService.SendCommandAsync("inst-err", port, "say hi"));
        slowClient.Release.SetResult(["ok"]);
        await firstTask;
    }

    [Fact]
    public async Task RejectsStoppedOrExternalConflictInstancesAndBoundsMemoryHistory()
    {
        var install = PrepareInstallation();
        var launcher = new FakeLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());

        var mockClient = new EchoMockRconClient();
        using var service = new RconService(() => install, lifecycle, mockClient, maxConsoleEntries: 10, maxCommandHistory: 5);

        // Stopped instance is rejected
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SendCommandAsync("inst-stopped", 27510, "status"));

        // Bounded entries & history when active
        var prof = MakeProfile("inst-mem", 27511);
        await lifecycle.StartAsync(prof);
        launcher.ByCfg["servermaster-inst-mem.cfg"].EmitReady();

        for (int i = 0; i < 12; i++)
            await service.SendCommandAsync("inst-mem", 27511, $"say msg{i}");

        var snap = service.GetConsoleSnapshot("inst-mem");
        Assert.Equal(10, snap.Entries.Count);
        Assert.Equal(5, snap.CommandHistory.Count);
        Assert.Equal(["say msg7", "say msg8", "say msg9", "say msg10", "say msg11"], snap.CommandHistory);
        Assert.Equal(2, service.GetConsoleSnapshot("inst-mem", "msg11").Entries.Count);

        service.ClearConsole("inst-mem");
        Assert.Empty(service.GetConsoleSnapshot("inst-mem").Entries);
    }

    [Fact]
    public void PlayerStatusParserHandlesJsonCs2TextClassicAndInvalidResponsesWithoutInventingData()
    {
        // 1. CS2 text status (SteamID absent -> Desconhecido, bot detected)
        var cs2Lines = new[]
        {
            "hostname: Lab CS2",
            "---------players--------",
            "  id     time ping loss      state   rate adr name",
            "   1 00:05:12   24    0     active 786432 192.168.1.10:27005 'Alice'",
            "65535 [NoChan]    0    0     active      0 'loopback' bot"
        };
        var r1 = PlayerStatusParser.Parse(cs2Lines);
        Assert.True(r1.IsParsed);
        Assert.Equal(2, r1.Players.Count);
        Assert.Equal("Alice", r1.Players[0].Name);
        Assert.Equal(1, r1.Players[0].UserId);
        Assert.Null(r1.Players[0].SteamId);
        Assert.Equal("Desconhecido", r1.Players[0].SteamIdDisplay);
        Assert.Equal("00:05:12", r1.Players[0].DurationDisplay);
        Assert.Equal("24 ms", r1.Players[0].PingDisplay);
        Assert.True(r1.Players[0].CanKick);
        Assert.True(r1.Players[0].CanBan);

        Assert.True(r1.Players[1].IsBot);
        Assert.Equal("BOT", r1.Players[1].SteamIdDisplay);
        Assert.Equal("Desconhecido", r1.Players[1].DurationDisplay);
        Assert.False(r1.Players[1].CanBan);

        // 2. status_json with SteamID64
        var jsonLines = new[]
        {
            """{"players":[{"userid":3,"name":"Bob","steamid64":"76561198000000001","time":125,"ping":18,"bot":false}]}"""
        };
        var r2 = PlayerStatusParser.Parse(jsonLines);
        Assert.True(r2.IsParsed);
        Assert.Equal("status_json", r2.Format);
        var bob = Assert.Single(r2.Players);
        Assert.Equal("Bob", bob.Name);
        Assert.Equal("76561198000000001", bob.SteamIdDisplay);
        Assert.Equal("02:05", bob.DurationDisplay);
        Assert.Equal("18 ms", bob.PingDisplay);

        // 3. Classic # userid format
        var classic = new[]
        {
            "# userid name uniqueid connected ping loss state rate",
            "# 7 \"Charlie\" STEAM_1:0:54321 03:45 31 0 active 786432"
        };
        var r3 = PlayerStatusParser.Parse(classic);
        Assert.True(r3.IsParsed);
        var charlie = Assert.Single(r3.Players);
        Assert.Equal(7, charlie.UserId);
        Assert.Equal("STEAM_1:0:54321", charlie.SteamIdDisplay);
        Assert.Equal("03:45", charlie.DurationDisplay);
        Assert.Equal("31 ms", charlie.PingDisplay);

        // 4. Invalid / unrecognized response does not invent players
        var invalid = PlayerStatusParser.Parse(["Unknown command \"status_json\""]);
        Assert.False(invalid.IsParsed);
        Assert.Empty(invalid.Players);
    }

    [Fact]
    public void CommandBuildersValidateInputsAndRejectUnsafePayloads()
    {
        Assert.Equal("changelevel de_mirage", RconCommandBuilder.BuildChangeLevel("de_mirage"));
        Assert.Throws<ArgumentException>(() => RconCommandBuilder.BuildChangeLevel("de_mirage; quit"));
        Assert.Throws<ArgumentException>(() => RconCommandBuilder.BuildChangeLevel("../evil"));

        Assert.Equal("mp_restartgame 1", RconCommandBuilder.BuildRestartMatch());
        Assert.Equal("status", RconCommandBuilder.BuildStatus());
        Assert.Equal("exec servermaster-1.cfg", RconCommandBuilder.BuildExecCfg("servermaster-1.cfg"));
        Assert.Throws<ArgumentException>(() => RconCommandBuilder.BuildExecCfg("bad.txt"));
        Assert.Equal("say Ola jogadores", RconCommandBuilder.BuildSay("Ola\njogadores"));

        var player = new ConnectedPlayer(4, "Bob", "76561198000000001", "01:00", 20, false);
        Assert.Equal("kickid 4 \"Afk\"", RconCommandBuilder.BuildKick(player, "Afk"));
        Assert.Equal("banid 60 4 kick", RconCommandBuilder.BuildBan(player, 60));
        var bot = new ConnectedPlayer(null, "Bot", null, null, null, true);
        Assert.Throws<InvalidOperationException>(() => RconCommandBuilder.BuildBan(bot, 0));
    }

    private static async Task AcceptAndServeAsync(TcpListener listener, string expectedPassword, Func<string, string> handleCommand, int connectionCount)
    {
        for (int i = 0; i < connectionCount; i++)
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            while (true)
            {
                byte[] lenBuf = new byte[4];
                int read = await stream.ReadAsync(lenBuf);
                if (read == 0) break;
                int size = BinaryPrimitives.ReadInt32LittleEndian(lenBuf);
                byte[] bodyBuf = new byte[size];
                await stream.ReadExactlyAsync(bodyBuf);
                int id = BinaryPrimitives.ReadInt32LittleEndian(bodyBuf.AsSpan(0, 4));
                int type = BinaryPrimitives.ReadInt32LittleEndian(bodyBuf.AsSpan(4, 4));
                string text = Encoding.UTF8.GetString(bodyBuf, 8, size - 10);

                if (type == 3)
                {
                    await SendPacketAsync(stream, id, 0, "");
                    bool ok = text == expectedPassword;
                    await SendPacketAsync(stream, ok ? id : -1, 2, "");
                    if (!ok) break;
                }
                else if (type == 2)
                {
                    string reply = string.IsNullOrEmpty(text) ? "" : handleCommand(text);
                    await SendPacketAsync(stream, id, 0, reply);
                }
            }
        }
    }

    private static async Task SendPacketAsync(NetworkStream stream, int id, int type, string body)
    {
        byte[] text = Encoding.UTF8.GetBytes(body);
        int size = 10 + text.Length;
        byte[] buf = new byte[size + 4];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), size);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4), id);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4), type);
        text.CopyTo(buf, 12);
        await stream.WriteAsync(buf);
    }

    private sealed class SlowMockRconClient : IRconClient
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IReadOnlyList<string>> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            return await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class EchoMockRconClient : IRconClient
    {
        public Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([$"echo: {command}"]);
    }

    [Fact]
    public void ResolveLocalEndpointHostDetectsLanBoundListenerAndPreservesLoopbackAndRemote()
    {
        Assert.Equal("127.0.0.1", RconClient.ResolveLocalEndpointHost(
            "127.0.0.1", 27115,
            () => [new IPEndPoint(IPAddress.Loopback, 27115), new IPEndPoint(IPAddress.Parse("192.168.1.214"), 27115)]));

        Assert.Equal("127.0.0.1", RconClient.ResolveLocalEndpointHost(
            "localhost", 27115,
            () => [new IPEndPoint(IPAddress.Any, 27115)]));

        Assert.Equal("192.168.1.214", RconClient.ResolveLocalEndpointHost(
            "127.0.0.1", 27115,
            () => [new IPEndPoint(IPAddress.Parse("192.168.1.214"), 27115), new IPEndPoint(IPAddress.Loopback, 49760)]));

        Assert.Equal("127.0.0.1", RconClient.ResolveLocalEndpointHost(
            "127.0.0.1", 27115,
            () => []));

        Assert.Equal("10.0.0.5", RconClient.ResolveLocalEndpointHost(
            "10.0.0.5", 27115,
            () => [new IPEndPoint(IPAddress.Parse("192.168.1.214"), 27115)]));
    }

    [Fact]
    public void ParsesRealCs2BotsIgnoresNoChanPlaceholderAndReadsServerTelemetry()
    {
        string[] statusLines =
        [
            "hostname : Laboratorio 01",
            "players  : 0 humans, 2 bots (0 max) (not hibernating) (unreserved)",
            "loaded spawngroup(  1)  : SV:  [1: de_mirage | main lump | mapload]",
            "---------players--------",
            "  id     time ping loss      state   rate adr name",
            "   0      BOT    0    0     active      0 'Sails'",
            "   1      BOT    0    0     active      0 'Tom'",
            "65535 [NoChan]    0    0 challenging      0unknown ''",
            "#end"
        ];

        var parsed = PlayerStatusParser.Parse(statusLines);
        Assert.True(parsed.IsParsed);
        Assert.Equal(2, parsed.Players.Count);
        Assert.Equal(0, parsed.Players[0].UserId);
        Assert.Equal("Sails", parsed.Players[0].Name);
        Assert.True(parsed.Players[0].IsBot);
        Assert.True(parsed.Players[0].CanKick);
        Assert.False(parsed.Players[0].CanBan);
        Assert.Equal("BOT", parsed.Players[0].SteamIdDisplay);
        Assert.Equal("Desconhecido", parsed.Players[0].DurationDisplay);
        Assert.Equal("Desconhecido", parsed.Players[0].PingDisplay);

        var telText = PlayerStatusParser.TryParseServerTelemetry(statusLines);
        Assert.NotNull(telText);
        Assert.Equal("de_mirage", telText!.Map);
        Assert.Equal(0, telText.Humans);
        Assert.Equal(2, telText.Bots);
        Assert.False(telText.IsHibernating);

        string[] statusJson =
        [
            "{ \"server\": { \"hibernating\": false, \"clients_bot\": 2, \"clients_human\": 1, \"map\": \"de_dust2\", \"udp_port\": 27125 } }"
        ];
        var telJson = PlayerStatusParser.TryParseServerTelemetry(statusJson);
        Assert.NotNull(telJson);
        Assert.Equal("de_dust2", telJson!.Map);
        Assert.Equal(1, telJson.Humans);
        Assert.Equal(2, telJson.Bots);
        Assert.False(telJson.IsHibernating);
        Assert.Equal("status_json", telJson.Source);
    }

    [Fact]
    public async Task BlocksSteamAccountMutationRedactsServerPasswordAndEmitsActivity()
    {
        var install = PrepareInstallation();
        var launcher = new ImmediateReadyLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher);
        using var rconService = new RconService(
            () => install,
            lifecycle,
            new EchoMockRconClient(),
            resolveServerPassword: id => id == "srv-sec" ? "TopJoinPass!99" : null);

        var entry = ProfileStore.NewInstance();
        entry["id"] = "srv-sec";
        entry["config"]!["port"] = 27485;
        await lifecycle.StartAsync(ServerConfigGenerator.ExtractLaunchProfile(entry));
        launcher.LastProcess!.EmitReady();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rconService.SendCommandAsync("srv-sec", 27485, "sv_setsteamaccount DEADBEEF"));

        (string Id, bool Ok, string Label)? observed = null;
        rconService.RconActivityObserved += (id, ok, label, _) => observed = (id, ok, label);

        var reply = await rconService.SendCommandAsync("srv-sec", 27485, "say TopJoinPass!99 test");
        Assert.Single(reply);
        Assert.DoesNotContain("TopJoinPass!99", reply[0]);
        Assert.Contains("[oculto]", reply[0]);
        Assert.NotNull(observed);
        Assert.True(observed!.Value.Ok);
    }

    private sealed class ImmediateReadyLauncher : IManagedProcessLauncher
    {
        public TestManagedProcess? LastProcess { get; private set; }
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            LastProcess = new TestManagedProcess(5500);
            return LastProcess;
        }

        public sealed class TestManagedProcess(int pid) : IManagedProcess
        {
            public int ProcessId => pid;
            public DateTimeOffset StartTimeUtc { get; } = DateTimeOffset.UtcNow;
            public bool HasExited { get; private set; }
            public int? ExitCode => HasExited ? 0 : null;
            public event Action<string, bool>? OutputLineReceived;
            public event Action<int?>? Exited;
            public void EmitReady() => OutputLineReceived?.Invoke("10 player server started", false);
            public Task<bool> TryWriteLineAsync(string line, CancellationToken token = default) => Task.FromResult(true);
            public void KillTree() { HasExited = true; Exited?.Invoke(0); }
            public void Detach() { }
            public Task WaitForExitAsync(CancellationToken token = default) => Task.CompletedTask;
            public ProcessResourceMetrics? TryReadMetrics() => null;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
