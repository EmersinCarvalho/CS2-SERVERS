using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class Stage165AFoundationTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage165a-lab-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    [Fact]
    public async Task IpcProtocol_FramesMessagesAndRejectsOversizedFrames()
    {
        using var ms = new MemoryStream();
        await IpcProtocol.WriteFrameAsync(ms, """{"ok":true}""", CancellationToken.None);
        ms.Position = 0;
        string? decoded = await IpcProtocol.ReadFrameAsync(ms, CancellationToken.None);
        Assert.Equal("""{"ok":true}""", decoded);

        // Oversized payload guard (> 4 MiB)
        string huge = new('a', IpcProtocol.MaxMessageBytes + 1024);
        using var outMs = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => IpcProtocol.WriteFrameAsync(outMs, huge, CancellationToken.None));

        // Corrupted oversized header check before reading body
        using var fakeHeader = new MemoryStream();
        byte[] lenBytes = BitConverter.GetBytes(IpcProtocol.MaxMessageBytes + 100);
        await fakeHeader.WriteAsync(lenBytes);
        fakeHeader.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => IpcProtocol.ReadFrameAsync(fakeHeader, CancellationToken.None));
    }

    [Fact]
    public void IpcProtocol_IsolatesPipesAndMutexesByDataDirectoryAndSid()
    {
        string dirA = Path.Combine(root, "prod-profile");
        string dirB = Path.Combine(root, "lab-profile");
        string sid = "S-1-5-21-123456";

        Assert.NotEqual(IpcProtocol.BuildCommandPipeName(dirA, sid), IpcProtocol.BuildCommandPipeName(dirB, sid));
        Assert.NotEqual(IpcProtocol.BuildEventPipeName(dirA, sid), IpcProtocol.BuildEventPipeName(dirB, sid));
        Assert.NotEqual(IpcProtocol.BuildProfileMutexName(dirA, sid), IpcProtocol.BuildProfileMutexName(dirB, sid));
        Assert.True(IpcCommands.IsAllowed(IpcCommands.GetOperationalSnapshot));
        Assert.False(IpcCommands.IsAllowed("cmd.exe"));
    }

    [Fact]
    public async Task OperationalIntentStore_PersistsAllSixIntentsAndRecoversBackup()
    {
        string profDir = Path.Combine(root, "intents");
        var store = new OperationalIntentStore(profDir);

        foreach (var intent in Enum.GetValues<ServerOperationalIntent>())
        {
            var rec = await store.SetIntentAsync("lab-01", intent, $"Estado {intent} rcon_password \"Secret99\"", pid: 1234);
            Assert.Equal(intent, rec.Intent);
            Assert.DoesNotContain("Secret99", rec.Reason);
        }

        // Write final ShouldRun & duplicate save so .bak exists, then corrupt primary
        await store.SetIntentAsync("lab-02", ServerOperationalIntent.ShouldRun, "Autorizado pelo utilizador", pid: 4321);
        await store.SetIntentAsync("lab-01", ServerOperationalIntent.ManuallyStopped, "Paragem manual");
        await File.WriteAllTextAsync(store.StorePath, "{ corrupt");

        var recovered = await store.LoadAsync();
        Assert.Equal(ServerOperationalIntent.ShouldRun, recovered.Intents["lab-02"].Intent);
        Assert.True(recovered.Intents["lab-02"].AuthorizedForRestore);
    }

    [Fact]
    public async Task AutonomousSettingsStore_SavesDefaultsAndSanitizesWorkerLogs()
    {
        string profDir = Path.Combine(root, "settings");
        var store = new AutonomousSettingsStore(profDir);

        var defaults = await store.LoadAsync();
        Assert.False(defaults.StartWithWindows);
        Assert.True(defaults.ContinueAfterUiClose);
        Assert.True(defaults.RecoverWorkerAfterFailure);
        Assert.True(defaults.RestorePreviouslyActiveServers);

        var saved = await store.SaveAsync(defaults with { StartWithWindows = true, MaxWorkerRestartAttempts = 999 });
        Assert.True(saved.StartWithWindows);
        Assert.Equal(20, saved.MaxWorkerRestartAttempts);

        var logger = new WorkerFileLogger(profDir, maxFileBytes: 16 * 1024);
        logger.LogWorker("INFO", "Engine", "Ligação RCON +rcon_password TopSecretPass123 -port 27115");
        var tail = logger.ReadWorkerTail();
        string line = Assert.Single(tail);
        Assert.DoesNotContain("TopSecretPass123", line);
    }

    [Fact]
    public void WorkerSingleInstanceGuard_BlocksDuplicateProfileAndSharedBaseButAllowsIsolatedProfiles()
    {
        string prof1 = Path.Combine(root, "prof1");
        string prof2 = Path.Combine(root, "prof2");
        string sharedBase = Path.Combine(root, "baseA");
        string secondBase = Path.Combine(root, "baseB");
        Directory.CreateDirectory(prof1);
        Directory.CreateDirectory(prof2);
        Directory.CreateDirectory(sharedBase);
        Directory.CreateDirectory(secondBase);

        using var guard1 = WorkerSingleInstanceGuard.Acquire(prof1, sharedBase, "2.1.0", out _);
        var meta = WorkerSingleInstanceGuard.TryReadActiveLockMetadata(prof1);
        Assert.NotNull(meta);
        Assert.Equal(Environment.ProcessId, meta!.Pid);

        // Same profile blocked
        Assert.Throws<IOException>(() => WorkerSingleInstanceGuard.Acquire(prof1, secondBase, "2.1.0", out _));

        // Different profile sharing SAME physical CS2 base blocked!
        Assert.Throws<IOException>(() => WorkerSingleInstanceGuard.Acquire(prof2, sharedBase, "2.1.0", out _));

        // Different profile with DIFFERENT physical CS2 base allowed cleanly!
        using var guard2 = WorkerSingleInstanceGuard.Acquire(prof2, secondBase, "2.1.0", out _);
        Assert.NotNull(WorkerSingleInstanceGuard.TryReadActiveLockMetadata(prof2));
    }

    [Fact]
    public void ServerConfigGenerator_BuildLaunchArguments_NeverExposesRconPasswordOnCommandLine()
    {
        var instObj = ProfileStore.NewInstance();
        instObj["id"] = "lab-01";
        instObj["config"]!["port"] = 27115;
        var launch = ServerConfigGenerator.ExtractLaunchProfile(instObj);

        var args = ServerConfigGenerator.BuildLaunchArguments(launch.Instance, "VerySensitiveRconPwd!");
        Assert.DoesNotContain("+rcon_password", args);
        Assert.DoesNotContain("VerySensitiveRconPwd!", args);
        Assert.Contains("servermaster-lab-01.cfg", args);
    }
}
