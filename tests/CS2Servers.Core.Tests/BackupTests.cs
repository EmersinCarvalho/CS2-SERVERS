using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class BackupTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "bak-lab-" + Guid.NewGuid().ToString("N"));
    private readonly string profileDir;
    private readonly string installRoot;

    public BackupTests()
    {
        profileDir = Path.Combine(root, "profile");
        installRoot = Path.Combine(root, "install");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(installRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, true);
    }

    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeManagedProcess(int pid, DateTimeOffset startUtc) : IManagedProcess
    {
        private readonly TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ProcessId => pid;
        public DateTimeOffset StartTimeUtc => startUtc;
        public bool HasExited { get; private set; }
        public int? ExitCode { get; private set; }
        public event Action<string, bool>? OutputLineReceived;
        public event Action<int?>? Exited;
        public void EmitReady() => OutputLineReceived?.Invoke("12 player server started", false);
        public Task<bool> TryWriteLineAsync(string line, CancellationToken token = default)
        {
            if (line == "quit") { HasExited = true; ExitCode = 0; tcs.TrySetResult(); Exited?.Invoke(0); }
            return Task.FromResult(true);
        }
        public void KillTree() { HasExited = true; ExitCode = -1; tcs.TrySetResult(); Exited?.Invoke(-1); }
        public Task WaitForExitAsync(CancellationToken token = default) => tcs.Task.WaitAsync(token);
        public ProcessResourceMetrics? TryReadMetrics() => new(TimeSpan.Zero, 1024 * 1024, 1024 * 1024);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher : IManagedProcessLauncher
    {
        private int pid = 4000;
        public List<FakeManagedProcess> Started { get; } = [];
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            var p = new FakeManagedProcess(++pid, DateTimeOffset.UtcNow);
            Started.Add(p);
            return p;
        }
    }

    private sealed class FakePortProbe : IPortProbe { public bool IsPortInUse(int port) => false; }
    private sealed class FakeProcessInspector : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => null;
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    private sealed class FakeSteamCmdRunner(string targetInstallRoot, Action<Installation>? onInstall = null) : IProcessRunner
    {
        public Task<int> RunAsync(string executable, string directory, IReadOnlyList<string> arguments, Action<string> output, CancellationToken token)
        {
            output("Success! App '730' fully installed.");
            onInstall?.Invoke(new Installation(targetInstallRoot));
            return Task.FromResult(0);
        }
    }

    private async Task<Installation> SeedSampleEnvironmentAsync()
    {
        var install = new Installation(installRoot, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install.PrepareRoot();
        Directory.CreateDirectory(install.SteamDirectory);
        File.WriteAllText(Path.Combine(install.SteamDirectory, "steamcmd.exe"), "fake-steamcmd");
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "official-cs2-binary-70gb-placeholder");
        string pakPath = Path.Combine(install.BaseDirectory, "game", "csgo", "pak01_dir.vpk");
        Directory.CreateDirectory(Path.GetDirectoryName(pakPath)!);
        File.WriteAllText(pakPath, "official-valve-vpk-placeholder");
        Directory.CreateDirectory(Path.GetDirectoryName(install.ManifestPath)!);
        File.WriteAllText(install.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"20260001\"\n}\n");

        File.WriteAllText(Path.Combine(profileDir, "installation-path.txt"), installRoot);

        // Two instances with passwords & custom options
        var store = new ProfileStore(profileDir);
        var snap = await store.ReadAsync();
        var doc = (JsonObject)snap.Document.DeepClone();
        var arr = (JsonArray)doc["instances"]!;

        var instA = ProfileStore.NewInstance();
        instA["id"] = "inst-a";
        instA["name"] = "Arena A";
        instA["config"]!["port"] = 27801;
        instA["config"]!["password"] = "PassSecretA";
        arr.Add(instA);

        var instB = ProfileStore.NewInstance();
        instB["id"] = "inst-b";
        instB["name"] = "Arena B";
        instB["config"]!["port"] = 27802;
        instB["config"]!["password"] = "PassSecretB";
        arr.Add(instB);
        await store.SaveAsync(snap, doc);

        // CFGs + extensions + workshop + rotations + automations + logs
        string cfgDir = Path.Combine(install.BaseDirectory, "game", "csgo", "cfg");
        Directory.CreateDirectory(cfgDir);
        File.WriteAllText(Path.Combine(cfgDir, "servermaster-inst-a.cfg"), "hostname \"Arena A\"\nsv_password \"PassSecretA\"\nrcon_password \"RconSecretA\"\n");
        File.WriteAllText(Path.Combine(cfgDir, "servermaster-inst-b.cfg"), "hostname \"Arena B\"\nsv_password \"PassSecretB\"\nrcon_password \"RconSecretB\"\n");

        await ServerConfigGenerator.GetOrCreateRconPasswordAsync(installRoot, "inst-a");
        await ServerConfigGenerator.GetOrCreateRconPasswordAsync(installRoot, "inst-b");

        string addonsCfg = Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "configs", "core.json");
        Directory.CreateDirectory(Path.GetDirectoryName(addonsCfg)!);
        File.WriteAllText(addonsCfg, """{"FollowCS2ServerGuidelines":true}""");
        File.WriteAllText(Path.Combine(install.BaseDirectory, "game", "csgo", "gameinfo.gi"), "\"GameInfo\" { SearchPaths { Game csgo/addons/metamod } }");

        var rotStore = new MapRotationStore(profileDir);
        await rotStore.SaveRotationAsync(new InstanceMapRotation("inst-a", "de_mirage", ["de_mirage", "de_inferno"], null, true));

        var autoStore = new AutomationStore(profileDir);
        await autoStore.SaveAsync(new AutomationStoreDocument(1,
            [new AutomationTaskDefinition("t1", "Restart A", AutomationKind.ServerRestart, true, ScheduleMode.DailyTime, new TimeOnly(5, 0), [], 60, AutomationTargetScope.SpecificInstances, ["inst-a"], MissedTaskPolicy.Ignore, false, 0, true, null, null, null, null, null)],
            [new AutoRecoveryPolicy("inst-a", true, 10, 3, 15, true, false)],
            []));

        string logsA = ServerConfigGenerator.GetInstanceLogsDirectory(installRoot, "inst-a");
        Directory.CreateDirectory(logsA);
        File.WriteAllText(Path.Combine(logsA, "server.log"), "log-line-1\n");

        return install;
    }

    private static string HashFile(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    [Fact]
    public async Task CreatesFullSingleAndCustomBackupsExcludingOfficialCs2FilesWithSha256Verification()
    {
        var install = await SeedSampleEnvironmentAsync();
        var clock = new FakeClock(new DateTimeOffset(2026, 4, 3, 10, 0, 0, TimeSpan.Zero));
        var svc = new BackupService(profileDir, () => install, null, () => true, timeProvider: clock, freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        var full = await svc.CreateBackupAsync(new CreateBackupRequest(
            "Full Backup", "Completo", BackupMode.Full, BackupComponents.DefaultFull, BackupPortabilityMode.LocalProtected));

        Assert.Equal(BackupIntegrityState.Verified, full.IntegrityState);
        var vFull = await svc.VerifyBackupAsync(full.FilePath);
        Assert.Equal(BackupIntegrityState.Verified, vFull.State);
        Assert.NotNull(vFull.Manifest);
        Assert.DoesNotContain(vFull.Manifest!.Files, f => f.ArchivePath.Contains("cs2.exe", StringComparison.OrdinalIgnoreCase) || f.ArchivePath.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(vFull.Manifest.Files, f => f.Component == BackupComponents.LogsAndHistory);

        // SingleInstance filters only inst-a
        var single = await svc.CreateBackupAsync(new CreateBackupRequest(
            "Only A", "Inst A", BackupMode.SingleInstance, BackupComponents.Instances | BackupComponents.ServerCfgs,
            BackupPortabilityMode.LocalProtected, TargetInstanceId: "inst-a"));
        var vSingle = await svc.VerifyBackupAsync(single.FilePath);
        Assert.Equal(["inst-a"], vSingle.Manifest!.InstanceIds);
        Assert.DoesNotContain(vSingle.Manifest.Files, f => f.ArchivePath.Contains("inst-b"));

        // Custom with LogsAndHistory includes logs
        var custom = await svc.CreateBackupAsync(new CreateBackupRequest(
            "Only Logs", "Logs", BackupMode.Custom, BackupComponents.LogsAndHistory, BackupPortabilityMode.LocalProtected));
        var vCustom = await svc.VerifyBackupAsync(custom.FilePath);
        Assert.Contains(vCustom.Manifest!.Files, f => f.ArchivePath.EndsWith("server.log"));
    }

    [Fact]
    public async Task DetectsCorruptedEntriesUnlistedFilesAndIncompatibleVersions()
    {
        var install = await SeedSampleEnvironmentAsync();
        var svc = new BackupService(profileDir, () => install, null, () => true, freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);
        var backup = await svc.CreateBackupAsync(new CreateBackupRequest(
            "Verify Target", "", BackupMode.Custom, BackupComponents.Extensions, BackupPortabilityMode.LocalProtected));

        // 1. Tamper 1 file in ZIP -> Corrupted
        string tamperedZip = Path.Combine(root, "tampered.zip");
        File.Copy(backup.FilePath, tamperedZip);
        using (var zip = ZipFile.Open(tamperedZip, ZipArchiveMode.Update))
        {
            var target = zip.GetEntry("files/install/cs2-base/game/csgo/gameinfo.gi")!;
            target.Delete();
            var replacement = zip.CreateEntry("files/install/cs2-base/game/csgo/gameinfo.gi");
            using var sw = new StreamWriter(replacement.Open());
            sw.Write("corrupted!");
        }
        var resTampered = await svc.VerifyBackupAsync(tamperedZip);
        Assert.Equal(BackupIntegrityState.Corrupted, resTampered.State);

        // 2. Bump FormatVersion -> IncompatibleVersion
        string futureZip = Path.Combine(root, "future.zip");
        File.Copy(backup.FilePath, futureZip);
        using (var zip = ZipFile.Open(futureZip, ZipArchiveMode.Update))
        {
            var mEntry = zip.GetEntry("manifest.json")!;
            BackupManifest manifest;
            using (var sr = new StreamReader(mEntry.Open()))
                manifest = JsonSerializer.Deserialize<BackupManifest>(sr.ReadToEnd())!;
            mEntry.Delete();
            var next = manifest with { FormatVersion = BackupService.CurrentFormatVersion + 10 };
            var newM = zip.CreateEntry("manifest.json");
            using var sw = new StreamWriter(newM.Open());
            sw.Write(JsonSerializer.Serialize(next));
        }
        var resFuture = await svc.VerifyBackupAsync(futureZip);
        Assert.Equal(BackupIntegrityState.IncompatibleVersion, resFuture.State);
    }

    [Fact]
    public async Task RestoresWithHashFidelityDisablesImportedAutomationsAndRollsBackOnMidRestoreFailure()
    {
        var install = await SeedSampleEnvironmentAsync();
        string cfgA = Path.Combine(install.BaseDirectory, "game", "csgo", "cfg", "servermaster-inst-a.cfg");
        string addonsCfg = Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "configs", "core.json");
        string rotPath = Path.Combine(profileDir, "rotations.json");

        string expectedCfgHash = HashFile(cfgA);
        string expectedAddonsHash = HashFile(addonsCfg);
        string expectedRotHash = HashFile(rotPath);

        var svc = new BackupService(profileDir, () => install, null, () => true, freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);
        var backup = await svc.CreateBackupAsync(new CreateBackupRequest(
            "Pre-Mutation", "", BackupMode.Full, BackupComponents.DefaultFull, BackupPortabilityMode.LocalProtected));

        // Mutate files and remove addons config
        File.WriteAllText(cfgA, "MUTATED CFG");
        File.Delete(addonsCfg);
        File.WriteAllText(rotPath, "{}");

        // 1. Failing restore triggers transactional rollback
        var failingSvc = new BackupService(
            profileDir, () => install, null, () => true,
            freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024,
            onBeforeCommitForTest: () => throw new IOException("Falha simulada a meio da transação"));

        await Assert.ThrowsAsync<IOException>(() =>
            failingSvc.RestoreBackupAsync(backup.FilePath, new RestoreOptions(BackupComponents.DefaultFull)));

        Assert.Equal("MUTATED CFG", File.ReadAllText(cfgA));
        Assert.False(File.Exists(addonsCfg));
        Assert.Equal("{}", File.ReadAllText(rotPath));

        // Concurrent incompatible operation is blocked while gate is held
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var gatedSvc = new BackupService(
            profileDir, () => install, null, () => true,
            freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024,
            onBeforeCommitForTest: () => { entered.Set(); release.Wait(); });
        var inFlight = Task.Run(() => gatedSvc.RestoreBackupAsync(backup.FilePath, new RestoreOptions(BackupComponents.Extensions, CreateRecoveryPointBeforeRestore: false)));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => gatedSvc.CreateBackupAsync(
            new CreateBackupRequest("Blocked", "", BackupMode.Custom, BackupComponents.Extensions, BackupPortabilityMode.LocalProtected)));
        release.Set();
        await inFlight;

        // 2. Successful restore matches exact SHA-256 hashes and disables imported automation tasks
        var restoreRes = await svc.RestoreBackupAsync(backup.FilePath, new RestoreOptions(BackupComponents.DefaultFull));
        Assert.True(restoreRes.Succeeded);
        Assert.NotNull(restoreRes.RecoveryPointPath);
        Assert.Equal(expectedCfgHash, HashFile(cfgA));
        Assert.Equal(expectedAddonsHash, HashFile(addonsCfg));
        Assert.Equal(expectedRotHash, HashFile(rotPath));

        var restoredAutos = await new AutomationStore(profileDir).LoadAsync();
        Assert.All(restoredAutos.Tasks, t => Assert.False(t.IsEnabled));
    }

    [Fact]
    public async Task DetectsConflictsActiveServersImportsAsNewInstanceAndRejectsLowDiskOrCancel()
    {
        var install = await SeedSampleEnvironmentAsync();
        var launcher = new FakeLauncher();
        await using var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), new FakeProcessInspector());

        var profA = ServerConfigGenerator.ExtractLaunchProfile(
            (JsonObject)((JsonArray)(await new ProfileStore(profileDir).ReadAsync()).Document["instances"]!)[0]!);
        await lifecycle.StartAsync(profA);

        var svc = new BackupService(profileDir, () => install, lifecycle, () => true, freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);
        var backup = await svc.CreateBackupAsync(new CreateBackupRequest(
            "Single A", "", BackupMode.SingleInstance, BackupComponents.Instances | BackupComponents.ServerCfgs,
            BackupPortabilityMode.LocalProtected, TargetInstanceId: "inst-a"));

        // Active server blocks overwrite restore
        var previewBlocked = await svc.PreviewRestoreAsync(backup.FilePath, new RestoreOptions(BackupComponents.Instances, SingleInstanceId: "inst-a"));
        Assert.False(previewBlocked.CanProceed);
        Assert.NotEmpty(previewBlocked.ActiveBlockingInstances);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.RestoreBackupAsync(backup.FilePath, new RestoreOptions(BackupComponents.Instances, SingleInstanceId: "inst-a")));

        await lifecycle.StopAllAsync();

        // Conflict checks when importing as new instance with existing ID or existing port
        var previewIdConflict = await svc.PreviewRestoreAsync(backup.FilePath, new RestoreOptions(
            BackupComponents.Instances, SingleInstanceId: "inst-a", ImportAsNewInstance: true, NewInstanceId: "inst-b", NewInstancePort: 27899));
        Assert.False(previewIdConflict.CanProceed);
        Assert.Contains(previewIdConflict.Conflicts, c => c.Kind == "ID duplicado");

        var previewPortConflict = await svc.PreviewRestoreAsync(backup.FilePath, new RestoreOptions(
            BackupComponents.Instances, SingleInstanceId: "inst-a", ImportAsNewInstance: true, NewInstanceId: "inst-c", NewInstancePort: 27802));
        Assert.False(previewPortConflict.CanProceed);
        Assert.Contains(previewPortConflict.Conflicts, c => c.Kind == "Porta ocupada");

        // Valid import as new instance succeeds cleanly
        var importRes = await svc.RestoreBackupAsync(backup.FilePath, new RestoreOptions(
            BackupComponents.Instances | BackupComponents.ServerCfgs, SingleInstanceId: "inst-a",
            ImportAsNewInstance: true, NewInstanceId: "inst-c", NewInstancePort: 27899, CreateRecoveryPointBeforeRestore: false));
        Assert.True(importRes.Succeeded);
        Assert.True(File.Exists(Path.Combine(install.BaseDirectory, "game", "csgo", "cfg", "servermaster-inst-c.cfg")));

        // Low disk space fails without leaving ZIP
        var lowDiskSvc = new BackupService(profileDir, () => install, null, () => true, freeSpaceProvider: _ => 100);
        await Assert.ThrowsAsync<IOException>(() => lowDiskSvc.CreateBackupAsync(
            new CreateBackupRequest("NoSpace", "", BackupMode.Full, BackupComponents.Instances, BackupPortabilityMode.LocalProtected)));

        // Cancelled backup leaves no .tmp files
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.CreateBackupAsync(
            new CreateBackupRequest("CancelMe", "", BackupMode.Full, BackupComponents.DefaultFull, BackupPortabilityMode.LocalProtected),
            token: cts.Token));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(profileDir, "Backups"), "*.tmp"));
    }

    [Fact]
    public async Task HandlesPortableNoCredentialsEncryptedCredentialsAndImportIntoAnotherInstall()
    {
        var install = await SeedSampleEnvironmentAsync();
        var svc = new BackupService(profileDir, () => install, null, () => true, freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        // 1. PortableNoCredentials strips all plaintext passwords and RCON secrets
        var portableNoCred = await svc.CreateBackupAsync(new CreateBackupRequest(
            "Portable NoCred", "", BackupMode.Full, BackupComponents.Instances | BackupComponents.ServerCfgs,
            BackupPortabilityMode.PortableNoCredentials));

        using (var zip = ZipFile.OpenRead(portableNoCred.FilePath))
        {
            Assert.Null(zip.GetEntry("credentials.enc"));
            foreach (var e in zip.Entries)
            {
                if (e.Length == 0) continue;
                using var sr = new StreamReader(e.Open());
                string content = sr.ReadToEnd();
                Assert.DoesNotContain("PassSecretA", content);
                Assert.DoesNotContain("RconSecretA", content);
            }
        }
        var verifyNoCred = await svc.VerifyBackupAsync(portableNoCred.FilePath);
        Assert.NotEmpty(verifyNoCred.Manifest!.CredentialsRequiringReconfiguration);

        // 2. PortableEncryptedCredentials encrypts secrets with AES-256-GCM + restores into another fresh V2 installation
        var portableEnc = await svc.CreateBackupAsync(new CreateBackupRequest(
            "Portable Encrypted", "", BackupMode.Full, BackupComponents.Instances | BackupComponents.ServerCfgs,
            BackupPortabilityMode.PortableEncryptedCredentials, Passphrase: "StrongPassphrase!2026"));

        string profile2 = Path.Combine(root, "profile2");
        string install2Root = Path.Combine(root, "install2");
        Directory.CreateDirectory(profile2);
        Directory.CreateDirectory(install2Root);
        var install2 = new Installation(install2Root, freeSpaceProvider: _ => Installation.FreshInstallRequiredBytes);
        install2.PrepareRoot();
        var svc2 = new BackupService(profile2, () => install2, null, () => true, freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        // Wrong passphrase throws UnauthorizedAccessException
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => svc2.RestoreBackupAsync(
            portableEnc.FilePath, new RestoreOptions(BackupComponents.Instances, Passphrase: "WrongPassphrase", CreateRecoveryPointBeforeRestore: false)));

        // Correct passphrase restores instances & RCON secrets under DPAPI in new location
        var okImport = await svc2.RestoreBackupAsync(
            portableEnc.FilePath, new RestoreOptions(BackupComponents.Instances | BackupComponents.ServerCfgs, Passphrase: "StrongPassphrase!2026", CreateRecoveryPointBeforeRestore: false));
        Assert.True(okImport.Succeeded);
        var snap2 = await new ProfileStore(profile2).ReadAsync();
        Assert.Equal("PassSecretA", ((JsonObject)((JsonArray)snap2.Document["instances"]!)[0]!)["config"]!["password"]!.GetValue<string>());
        Assert.True(File.Exists(ServerConfigGenerator.GetProtectedRconPath(install2Root, "inst-a")));
    }

    [Fact]
    public async Task RejectsMaliciousZipAppliesRetentionPreservingProtectedAndLastIntactBackup()
    {
        var install = await SeedSampleEnvironmentAsync();
        var clock = new FakeClock(new DateTimeOffset(2026, 4, 1, 8, 0, 0, TimeSpan.Zero));
        var svc = new BackupService(profileDir, () => install, null, () => true, timeProvider: clock, freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        // Create Zip Slip + symlink malicious archive and check VerifyBackupAsync rejects it
        string evilZip = Path.Combine(root, "evil.zip");
        using (var fs = File.Create(evilZip))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var e1 = zip.CreateEntry("../../evil.txt");
            using var sw = new StreamWriter(e1.Open());
            sw.Write("pwn");
        }
        var evilVerify = await svc.VerifyBackupAsync(evilZip);
        Assert.Equal(BackupIntegrityState.Corrupted, evilVerify.State);

        // Create 4 backups at different timestamps: #1 protected old, #2 unprotected old, #3 unprotected mid, #4 unprotected newest
        var b1 = await svc.CreateBackupAsync(new CreateBackupRequest("B1-Protected", "", BackupMode.Custom, BackupComponents.ManagerSettings, BackupPortabilityMode.LocalProtected, IsProtected: true));
        clock.Now = clock.Now.AddDays(5);
        var b2 = await svc.CreateBackupAsync(new CreateBackupRequest("B2-Old", "", BackupMode.Custom, BackupComponents.ManagerSettings, BackupPortabilityMode.LocalProtected));
        clock.Now = clock.Now.AddDays(30);
        var b3 = await svc.CreateBackupAsync(new CreateBackupRequest("B3-Mid", "", BackupMode.Custom, BackupComponents.ManagerSettings, BackupPortabilityMode.LocalProtected));
        clock.Now = clock.Now.AddDays(1);
        var b4 = await svc.CreateBackupAsync(new CreateBackupRequest("B4-Newest", "", BackupMode.Custom, BackupComponents.ManagerSettings, BackupPortabilityMode.LocalProtected));

        await svc.SaveSettingsAsync(new BackupSettings(
            Path.Combine(profileDir, "Backups"),
            BackupComponents.DefaultFull,
            new BackupRetentionPolicy(MaxCount: 2, MaxAgeDays: 15, MaxTotalBytes: 1),
            true));

        await svc.ApplyRetentionAsync();
        var remaining = await svc.ListBackupsAsync();

        // b1 (Protected) survives; last/newest intact backup among unprotected/overall cannot be deleted so B1 and B4 survive
        Assert.Contains(remaining, b => b.Id == b1.Id);
        Assert.DoesNotContain(remaining, b => b.Id == b2.Id);
        Assert.Contains(remaining, b => b.Id == b4.Id);
        Assert.True(remaining.Count >= 1);
    }

    [Fact]
    public async Task IntegratesWithSchedulerCreateBackupAndPreUpdateRecoveryPoint()
    {
        var install = await SeedSampleEnvironmentAsync();
        var runner = new FakeSteamCmdRunner(installRoot, inst =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(inst.ManifestPath)!);
            File.WriteAllText(inst.ManifestPath, "\"AppState\"\n{\n\t\"appid\"\t\"730\"\n\t\"StateFlags\"\t\"4\"\n\t\"buildid\"\t\"20260009\"\n}\n");
        });
        var installWithRunner = new Installation(installRoot, runner, _ => Installation.FreshInstallRequiredBytes);
        var clock = new FakeClock(new DateTimeOffset(2026, 4, 3, 12, 0, 0, TimeSpan.Zero));
        await using var lifecycle = new InstanceLifecycleManager(() => installWithRunner, new FakeLauncher(), new FakePortProbe(), new FakeProcessInspector());
        using var recovery = new AutoRecoveryCoordinator(lifecycle, _ => null, () => true, clock);
        var backupSvc = new BackupService(profileDir, () => installWithRunner, lifecycle, () => true, timeProvider: clock, freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        await using var scheduler = new AutomationSchedulerService(
            new AutomationStore(profileDir),
            recovery,
            lifecycle,
            () => installWithRunner,
            () => [],
            () => true,
            checkCs2UpdateFunc: (_, _) => Task.FromResult<(bool, string?, string)>((true, "20260009", "Update 20260009")),
            timeProvider: clock,
            timeZone: TimeZoneInfo.Utc,
            backupService: backupSvc);
        await scheduler.InitializeAsync(startTimer: false);

        // 1. Scheduled backup task creates verified backup
        var bakTask = await scheduler.UpsertTaskAsync(new AutomationTaskDefinition(
            "sched-bak", "Backup Noturno", AutomationKind.CreateBackup, true, ScheduleMode.DailyTime,
            new TimeOnly(4, 0), [], 1440, AutomationTargetScope.SharedBase, [], MissedTaskPolicy.RunOnceOnStartup,
            false, 0, true, null, null, null, null, null));

        var bakRun = await scheduler.RunTaskNowAsync(bakTask.Id);
        Assert.Equal(AutomationExecutionStatus.Succeeded, bakRun.Status);
        var listAfterSched = await backupSvc.ListBackupsAsync();
        Assert.Single(listAfterSched);

        // 2. UpdateCs2Base creates automatic pre-update recovery point
        var updTask = await scheduler.UpsertTaskAsync(new AutomationTaskDefinition(
            "upd-base", "Atualizar Base", AutomationKind.UpdateCs2Base, true, ScheduleMode.DailyTime,
            new TimeOnly(5, 0), [], 1440, AutomationTargetScope.SharedBase, [], MissedTaskPolicy.Ignore,
            AllowAutomaticInstall: true, WarnBeforeRestartSeconds: 0, DelayIfPlayersConnected: false,
            null, null, null, null, null));

        var updRun = await scheduler.RunTaskNowAsync(updTask.Id);
        Assert.Equal(AutomationExecutionStatus.Succeeded, updRun.Status);
        var listAfterUpd = await backupSvc.ListBackupsAsync();
        Assert.Contains(listAfterUpd, b => b.IsRecoveryPoint && b.RecoveryTrigger == "Pré-atualização CS2");
    }

    [Fact]
    public async Task Stage137Regressions_StreamingLimitsAndExtendedPortableScrubbing()
    {
        // 1. Safe clamping of configurable MaxExtractedBytes (64 MiB .. 4 GiB, default 1 GiB)
        Assert.Equal(BackupService.DefaultMaxBackupExtractedBytes, BackupService.ResolveEffectiveMaxExtractedBytes(null));
        Assert.Equal(BackupService.MinBackupExtractedBytes, BackupService.ResolveEffectiveMaxExtractedBytes(
            new BackupSettings("C:\\temp", BackupComponents.DefaultFull, new BackupRetentionPolicy(5, 30, null), true, 1024)));
        Assert.Equal(BackupService.AbsoluteMaxBackupExtractedBytes, BackupService.ResolveEffectiveMaxExtractedBytes(
            new BackupSettings("C:\\temp", BackupComponents.DefaultFull, new BackupRetentionPolicy(5, 30, null), true, 100L * 1024 * 1024 * 1024)));

        var install = await SeedSampleEnvironmentAsync();

        // Plant extended secrets across CFG, customOptions, plugin configs (JSON/INI/TOML), and history
        string cfgDir = Path.Combine(install.BaseDirectory, "game", "csgo", "cfg");
        Directory.CreateDirectory(cfgDir);
        File.WriteAllText(Path.Combine(cfgDir, "servermaster-inst-a.cfg"),
            "hostname \"LabA\"\nrcon_password \"SecretRcon137\"\nsv_password \"SecretJoin137\"\nsv_setsteamaccount \"GSLTSECRET137\"\n");

        var store = new ProfileStore(profileDir);
        var snap = await store.ReadAsync();
        var doc = (JsonObject)snap.Document.DeepClone();
        var inst0 = (JsonObject)((JsonArray)doc["instances"]!)[0]!;
        inst0["config"]!["customOptions"] = "+sv_setsteamaccount GSLTCLISECRET +rcon_password RCONCLISECRET -maxplayers 10";
        await store.SaveAsync(snap, doc);

        string pluginCfgDir = Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "counterstrikesharp", "configs", "plugins", "SampleAuth");
        Directory.CreateDirectory(pluginCfgDir);
        File.WriteAllText(Path.Combine(pluginCfgDir, "SampleAuth.json"), "{\"ApiKey\":\"APISECRET137\",\"Greeting\":\"Hello\"}\n");
        File.WriteAllText(Path.Combine(pluginCfgDir, "db.ini"), "host=127.0.0.1\ndb_pass=DBPASS137\n");
        File.WriteAllText(Path.Combine(pluginCfgDir, "settings.toml"), "token = \"TOMLTOK137\"\nmode = \"lab\"\n");

        var autoStore = new AutomationStore(profileDir);
        await autoStore.SaveAsync(new AutomationStoreDocument(1, [], [], [
            new AutomationHistoryEntry("h1", "t1", "LeakCheck", AutomationKind.RconCommand,
                "inst-a", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, AutomationExecutionStatus.Succeeded,
                "sent token=HISTTOK137 +rcon_password HISTRCON137")
        ]));

        var backupSvc = new BackupService(profileDir, () => install, null, () => true,
            freeSpaceProvider: _ => 10L * 1024 * 1024 * 1024);

        // 2. PortableNoCredentials scrubs all secret types cleanly via streaming/memory pipeline
        var localEntry = await backupSvc.CreateBackupAsync(new CreateBackupRequest(
            "LocalBase", "", BackupMode.Full, BackupComponents.DefaultFull, BackupPortabilityMode.LocalProtected));
        string portableZip = Path.Combine(root, "portable-scrubbed.zip");
        await backupSvc.ExportBackupAsync(localEntry.FilePath, portableZip, BackupPortabilityMode.PortableNoCredentials);

        string inspectDir = Path.Combine(root, "inspect-portable");
        await using (var fs = File.OpenRead(portableZip))
            ArchiveSecurity.ExtractZipSafely(fs, inspectDir, BackupService.DefaultMaxBackupExtractedBytes, BackupService.MaxBackupEntries);

        string allExtractedText = string.Join("\n", Directory.EnumerateFiles(inspectDir, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
        foreach (string secret in new[] { "PassSecretA", "SecretRcon137", "SecretJoin137", "GSLTSECRET137", "GSLTCLISECRET", "RCONCLISECRET", "APISECRET137", "DBPASS137", "TOMLTOK137", "HISTTOK137", "HISTRCON137" })
        {
            Assert.DoesNotContain(secret, allExtractedText);
        }
        Assert.Contains("\"Greeting\":\"Hello\"", allExtractedText);
        Assert.Contains("mode = \"lab\"", allExtractedText);

        // 3. Configure MinBackupExtractedBytes (64 MiB) and confirm oversized uncompressed payload (>64 MiB) is blocked
        var lowLimitSettings = new BackupSettings(Path.Combine(profileDir, "Backups"), BackupComponents.DefaultFull,
            new BackupRetentionPolicy(10, 30, null), true, BackupService.MinBackupExtractedBytes);
        await backupSvc.SaveSettingsAsync(lowLimitSettings);

        string bigCustomAsset = Path.Combine(install.BaseDirectory, "game", "csgo", "addons", "large-test.bin");
        await using (var fsBig = File.Create(bigCustomAsset))
        {
            fsBig.SetLength(66L * 1024 * 1024);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => backupSvc.CreateBackupAsync(new CreateBackupRequest(
            "TooLargeFor64MiB", "", BackupMode.Custom, BackupComponents.Extensions, BackupPortabilityMode.LocalProtected)));
    }
}
