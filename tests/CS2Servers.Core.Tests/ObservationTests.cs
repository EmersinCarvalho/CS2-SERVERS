using System.Diagnostics;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class ObservationTests : IDisposable
{
    private readonly string dir = Path.Combine(AppContext.BaseDirectory, "obs-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, true);
    }

    [Fact]
    public void RotatingLogWriterRotatesFilesWithinLimit()
    {
        string logFile = Path.Combine(dir, "server.log");
        using (var writer = new RotatingLogWriter(logFile, maxFileBytes: 300, maxFiles: 3))
        {
            for (int i = 0; i < 40; i++)
                writer.WriteLine($"Linha de registo numero {i:000} - payload fixo de teste");
        }

        Assert.True(File.Exists(logFile));
        Assert.True(File.Exists(logFile + ".1"));
        Assert.True(File.Exists(logFile + ".2"));
        Assert.True(File.Exists(logFile + ".3"));
        Assert.False(File.Exists(logFile + ".4"));
    }

    [Fact]
    public async Task LogStoreHandlesBurstsPauseSearchClearAndPlayerConfidence()
    {
        string logFile = Path.Combine(dir, "burst", "server.log");
        await using var store = new InstanceLogStore(
            logFilePath: logFile,
            maxMemoryLines: 20,
            maxDiskQueue: 500,
            maxLineLength: 64,
            maxDiskFileBytes: 1024 * 1024,
            maxDiskFiles: 2);

        // Initial unknown player count
        var p0 = store.GetPlayerObservation(12, isRunning: true);
        Assert.Equal(ObservationConfidence.Unknown, p0.Confidence);

        // Estimated from log events
        store.Append("Alice connected", false);
        var p1 = store.GetPlayerObservation(12, isRunning: true);
        Assert.Equal(ObservationConfidence.Estimated, p1.Confidence);
        Assert.Equal(1, p1.Count);

        // Confirmed from status output
        store.Append("players : 4 humans, 0 bots (12 max)", false);
        var p2 = store.GetPlayerObservation(12, isRunning: true);
        Assert.Equal(ObservationConfidence.Confirmed, p2.Confidence);
        Assert.Equal(4, p2.Count);

        // Search and line truncation
        store.Append(new string('X', 120), false);
        var searchSnap = store.GetSnapshot("humans");
        Assert.Single(searchSnap.Entries);
        Assert.All(store.GetSnapshot().Entries, e => Assert.True(e.Text.Length <= 64));

        // Burst overflow reports dropped count
        for (int i = 0; i < 100; i++)
            store.Append($"Burst line {i}", false);
        var afterBurst = store.GetSnapshot();
        Assert.Equal(20, afterBurst.Entries.Count);
        Assert.True(afterBurst.DroppedCount > 0);

        // Pause tracks hidden lines while keeping buffer bounded
        store.IsPaused = true;
        store.Append("Hidden during pause", false);
        var pausedSnap = store.GetSnapshot();
        Assert.True(pausedSnap.IsPaused);
        Assert.Equal(1, pausedSnap.PausedHiddenCount);

        store.IsPaused = false;
        store.ClearDisplay();
        Assert.Empty(store.GetSnapshot().Entries);

        await store.DisposeAsync();
        string diskContent = await File.ReadAllTextAsync(logFile);
        Assert.Contains("Hidden during pause", diskContent);
    }

    [Fact]
    public async Task ConnectionDiagnosticsSeparatesLocalAndExternalConfidence()
    {
        var offlineDiag = new ConnectionDiagnosticsService(
            () => null,
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null));
        var localFallback = offlineDiag.GetLocalConnection(27015);
        Assert.Equal("connect 127.0.0.1:27015", localFallback.ConsoleCommand);
        Assert.True(localFallback.IsLoopbackFallback);

        var extOffline = await offlineDiag.DiagnoseExternalAsync(27015, true);
        Assert.Equal(ExternalDiagnosticStatus.InsufficientData, extOffline.Status);
        Assert.False(extOffline.HasSufficientData);

        var partialService = new ConnectionDiagnosticsService(
            () => "192.168.1.50",
            _ => Task.FromResult<string?>("203.0.113.10"),
            _ => Task.FromResult<string?>(null));
        Assert.Equal("connect 192.168.1.50:27016", partialService.GetLocalConnection(27016).ConsoleCommand);
        var extPartial = await partialService.DiagnoseExternalAsync(27016, true);
        Assert.Equal(ExternalDiagnosticStatus.InsufficientData, extPartial.Status);
        Assert.False(extPartial.HasSufficientData);

        var cgnatService = new ConnectionDiagnosticsService(
            () => "192.168.1.50",
            _ => Task.FromResult<string?>("203.0.113.10"),
            _ => Task.FromResult<string?>("100.64.12.5"));
        var extCgnat = await cgnatService.DiagnoseExternalAsync(27015, true);
        Assert.Equal(ExternalDiagnosticStatus.CgnatLikely, extCgnat.Status);
        Assert.True(extCgnat.HasSufficientData);

        var directService = new ConnectionDiagnosticsService(
            () => "192.168.1.50",
            _ => Task.FromResult<string?>("203.0.113.10"),
            _ => Task.FromResult<string?>("203.0.113.10"));
        var extDirect = await directService.DiagnoseExternalAsync(27015, true);
        Assert.Equal(ExternalDiagnosticStatus.DirectNatUnverified, extDirect.Status);
        Assert.Equal("connect 203.0.113.10:27015", extDirect.PublicConsoleCommand);
    }

    [Fact]
    public async Task ObservationServiceReadsRealChildBurstMeasuresMetricsAndUpdatesOnlyAffectedInstance()
    {
        var install = new Installation(dir, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "placeholder");

        var now = DateTimeOffset.UtcNow;
        await using var lifecycle = new InstanceLifecycleManager(
            () => install,
            new BurstPowershellLauncher(),
            new SystemPortProbe(),
            new SystemProcessInspector(),
            readinessTimeout: TimeSpan.FromSeconds(15),
            stopGracePeriod: TimeSpan.FromSeconds(3));
        await using var obs = new InstanceObservationService(lifecycle, () => install.Root, () => now);

        obs.RegisterInstanceCapacity("srv-a", 12);
        obs.RegisterInstanceCapacity("srv-b", 12);

        var updatedIds = new List<string>();
        obs.ObservationUpdated += snap => updatedIds.Add(snap.InstanceId);

        var entry = CS2Servers.Core.Catalog.ProfileStore.NewInstance();
        entry["id"] = "srv-a";
        entry["config"]!["port"] = 27461;
        var profile = ServerConfigGenerator.ExtractLaunchProfile(entry);

        await lifecycle.StartAsync(profile);
        for (int i = 0; i < 60; i++)
        {
            if (lifecycle.GetSnapshot("srv-a").State == InstanceLifecycleState.Ready) break;
            await Task.Delay(100);
        }
        Assert.Equal(InstanceLifecycleState.Ready, lifecycle.GetSnapshot("srv-a").State);

        // Two samples separated in clock to compute confirmed CPU% and RAM
        obs.SampleActiveInstancesAndManager(["srv-a"]);
        now = now.AddSeconds(2);
        await Task.Delay(50);
        obs.SampleActiveInstancesAndManager(["srv-a"]);

        var srvA = obs.GetObservation("srv-a");
        Assert.Equal(ObservationConfidence.Confirmed, srvA.UptimeConfidence);
        Assert.Equal(ObservationConfidence.Confirmed, srvA.MemoryConfidence);
        Assert.True(srvA.MemoryMb > 0);
        Assert.Equal(ObservationConfidence.Confirmed, srvA.CpuConfidence);
        Assert.Equal(ObservationConfidence.Confirmed, srvA.Players.Confidence);
        Assert.Equal(2, srvA.Players.Count);

        // Only srv-a was updated (srv-b never sampled or changed)
        Assert.DoesNotContain("srv-b", updatedIds);
        Assert.True(obs.GetLastManagerMetrics().PrivateMemoryMb > 0);

        // Verify UTF-8 and burst lines reached disk log
        await lifecycle.StopAsync("srv-a");
        await obs.DisposeAsync();
        string diskLog = await File.ReadAllTextAsync(Path.Combine(ServerConfigGenerator.GetInstanceLogsDirectory(install.Root, "srv-a"), "server.log"));
        Assert.Contains("Ação UTF-8 confirmada", diskLog);
    }

    [Fact]
    public async Task IgnoresCs2StatusClientDisconnectedLinesAndTracksMapAndBots()
    {
        await using var store = new InstanceLogStore(logFilePath: null);
        store.Append("Loading map \"de_inferno\"", false);
        store.Append("Client:  Disconnected", false);
        store.Append("GC Connection established for server version 2000952, instance idx 1", false);
        store.Append("players : 0 humans, 2 bots (10 max) (not hibernating)", false);

        var (map, mapConf) = store.GetMapObservation(isRunning: true);
        Assert.Equal("de_inferno", map);
        Assert.Equal(ObservationConfidence.Confirmed, mapConf);

        var players = store.GetPlayerObservation(10, isRunning: true);
        Assert.Equal(ObservationConfidence.Confirmed, players.Confidence);
        Assert.Equal(0, players.Count);
        Assert.Contains("0 / 10", players.DisplayText);
        Assert.Contains("2 bots", players.DisplayText);

        // Human disconnect event after real connect still adjusts estimate properly
        store.Append("Client \"Alice\" connected (192.168.1.10:27005)", false);
        Assert.Equal(ObservationConfidence.Estimated, store.GetPlayerObservation(10, true).Confidence);
        Assert.Equal(1, store.GetPlayerObservation(10, true).Count);
        store.Append("Client \"Alice\" disconnected (reason \"Disconnect\")", false);
        Assert.Equal(0, store.GetPlayerObservation(10, true).Count);
    }

    [Fact]
    public async Task FlushLogNotifications_OnlyEmitsSelectedInstanceWhenSpecified()
    {
        var install = new Installation(Path.Combine(dir, "install"));
        install.PrepareRoot();
        await using var lifecycle = new InstanceLifecycleManager(() => install);
        await using var obs = new InstanceObservationService(lifecycle, () => install.Root);

        var emitted = new List<string>();
        obs.LogBatchReady += (id, _) => emitted.Add(id);

        obs.GetOrCreateLogStore("srv-a").Append("linha A1", false);
        obs.GetOrCreateLogStore("srv-b").Append("linha B1", false);

        // Selected srv-a: must emit only srv-a and avoid building snapshot for srv-b
        obs.FlushLogNotifications(null, "srv-a");
        Assert.Equal(["srv-a"], emitted);

        // Selecting srv-b later still consumes pending change flag on srv-b
        obs.FlushLogNotifications(null, "srv-b");
        Assert.Equal(["srv-a", "srv-b"], emitted);

        // Null selected instance preserves broadcast behavior for any pending stores
        obs.GetOrCreateLogStore("srv-a").Append("linha A2", false);
        obs.GetOrCreateLogStore("srv-b").Append("linha B2", false);
        emitted.Clear();
        obs.FlushLogNotifications(null, null);
        Assert.Contains("srv-a", emitted);
        Assert.Contains("srv-b", emitted);
    }

    private sealed class BurstPowershellLauncher : IManagedProcessLauncher
    {
        private readonly SystemManagedProcessLauncher inner = new();
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            string script =
                "[Console]::OutputEncoding=[Text.UTF8Encoding]::UTF8; " +
                "Write-Output '12 player server started'; " +
                "Write-Output 'players : 2 humans, 0 bots (12 max)'; " +
                "Write-Output 'Ação UTF-8 confirmada'; " +
                "1..220 | ForEach-Object { Write-Output ('burst-line-' + $_) }; " +
                "while(($l=[Console]::In.ReadLine()) -ne $null){ if($l -eq 'quit'){ break } }";
            return inner.Start("powershell.exe", workingDirectory, ["-NoProfile", "-Command", script]);
        }
    }
}
