using CS2Servers.Contracts;
using CS2Servers.Core.SelfUpdate;
using Xunit;

namespace CS2Servers.Updater.Tests;

public sealed class InstallParityAndRepairTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "cs2v2-parity-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class FakeWorkerControl : IUpdaterWorkerControl
    {
        public string RunningVersion { get; set; } = "2.2.1";
        public Task<WorkerStatusDto?> TryPingAsync(CancellationToken token) => Task.FromResult<WorkerStatusDto?>(
            new WorkerStatusDto(true, RunningVersion, IpcProtocol.CurrentVersion, 100, 1, "s1", "Test", "S-1", "p", "i", null,
                DateTimeOffset.UtcNow, 1, 0, 10, 10, 0, 0, false, null, null, false, "HKCU", []));
        public Task<OperationalSnapshotDto> GetOperationalSnapshotAsync(CancellationToken token) => Task.FromResult(
            new OperationalSnapshotDto(
                TryPingAsync(token).Result!,
                CS2Servers.Core.Autonomous.AutonomousSettingsStore.CreateDefaults(),
                [], [], null, null, null, null, null, null, [], DateTimeOffset.UtcNow));
        public Task<string?> TryCreatePreUpdateBackupAsync(string targetVersion, CancellationToken token) => Task.FromResult<string?>(null);
        public Task ShutdownWorkerAsync(bool stopServers, string reason, CancellationToken token) => Task.CompletedTask;
        public Task<int?> LaunchWorkerAsync(string installDirectory, string profileDirectory, CancellationToken token) => Task.FromResult<int?>(101);
        public Task KillWorkerProcessAsync(int pid) => Task.CompletedTask;
    }

    [Fact]
    public async Task ApplyPreparedAsync_RollsBackWhenStagingLacksRequiredExecutableParity()
    {
        string profDir = Path.Combine(root, "prof");
        string installDir = Path.Combine(root, "install");
        string stagingDir = Path.Combine(root, "staging");
        string extractedDir = Path.Combine(stagingDir, "pkg");
        Directory.CreateDirectory(profDir);
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(extractedDir);

        // Seed existing installation with all 3 executables
        byte[] oldDesktop = [10, 11, 12];
        byte[] oldWorker = [20, 21, 22];
        byte[] oldUpdater = [30, 31, 32];
        await File.WriteAllBytesAsync(Path.Combine(installDir, "CS2Servers.Desktop.exe"), oldDesktop);
        await File.WriteAllBytesAsync(Path.Combine(installDir, "CS2Servers.Worker.exe"), oldWorker);
        await File.WriteAllBytesAsync(Path.Combine(installDir, "CS2Servers.Updater.exe"), oldUpdater);

        // Staging only has Desktop (missing Worker and Updater) -> parity check MUST fail and rollback!
        await File.WriteAllBytesAsync(Path.Combine(extractedDir, "CS2Servers.Desktop.exe"), [99, 98, 97]);

        var manifest = new SelfUpdateManifest(
            ProductId: "CS2ServersV2",
            ManifestSchemaVersion: 1,
            Version: "2.2.2",
            Channel: UpdateChannel.Stable,
            PublishedAtUtc: DateTimeOffset.UtcNow,
            Platform: "windows",
            Architecture: "x64",
            PackageUrl: "https://example.invalid/pkg.zip",
            PackageSizeBytes: 100,
            Sha256: "deadbeef",
            IpcProtocolVersion: IpcProtocol.CurrentVersion,
            DataSchemaVersion: 1,
            MinCompatibleVersion: "2.0.0",
            RequiresServerStop: false,
            IrreversibleDataMigration: false,
            ReleaseNotes: "Teste paridade",
            Signature: null);
        var plan = new PreparedSelfUpdatePlan("run-parity", manifest, stagingDir, Path.Combine(stagingDir, "pkg.zip"), extractedDir, 100, "deadbeef");

        var applier = new SelfUpdateApplier(profDir, installDir, new FakeWorkerControl(), validationTimeout: TimeSpan.FromSeconds(3), verifyExactWorkerVersion: false);
        var result = await applier.ApplyPreparedAsync(plan, "2.2.1", bypassShadowRunner: true);

        Assert.True(result.RollbackExecuted);
        Assert.Equal("2.2.1", result.InstalledVersionAfter);
        Assert.Equal(oldDesktop, await File.ReadAllBytesAsync(Path.Combine(installDir, "CS2Servers.Desktop.exe")));
        Assert.Equal(oldWorker, await File.ReadAllBytesAsync(Path.Combine(installDir, "CS2Servers.Worker.exe")));
        Assert.Equal(oldUpdater, await File.ReadAllBytesAsync(Path.Combine(installDir, "CS2Servers.Updater.exe")));
    }

    [Fact]
    public async Task RecoverInterruptedAsync_RestoresSnapshotWhenStoppedMidApply()
    {
        string profDir = Path.Combine(root, "prof-rec");
        string installDir = Path.Combine(root, "install-rec");
        string backupDir = Path.Combine(installDir, ".updater", "backup", "2.2.1");
        Directory.CreateDirectory(profDir);
        Directory.CreateDirectory(installDir);
        Directory.CreateDirectory(backupDir);

        byte[] origWorker = [1, 2, 3, 4];
        await File.WriteAllBytesAsync(Path.Combine(backupDir, "CS2Servers.Worker.exe"), origWorker);
        await File.WriteAllBytesAsync(Path.Combine(installDir, "CS2Servers.Worker.exe"), [9, 9]);

        var stateStore = new SelfUpdateStateStore(profDir);
        await stateStore.SaveAsync(new SelfUpdateStateRecord(
            "run-int",
            SelfUpdateOperationState.Applying,
            "2.2.1",
            "2.2.2",
            installDir,
            null,
            null,
            backupDir,
            null,
            null,
            false,
            false,
            SignatureStatus.Valid,
            "Interrompida",
            null,
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow));

        var applier = new SelfUpdateApplier(profDir, installDir, new FakeWorkerControl(), validationTimeout: TimeSpan.FromSeconds(3), verifyExactWorkerVersion: false);
        var res = await applier.RecoverInterruptedAsync();

        Assert.True(res.RollbackExecuted);
        Assert.Equal(SelfUpdateOperationState.RolledBack, res.FinalState);
        Assert.Equal(origWorker, await File.ReadAllBytesAsync(Path.Combine(installDir, "CS2Servers.Worker.exe")));
    }
}
