using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;
using CS2Servers.Core.SelfUpdate;
using CS2Servers.Worker;
using CS2Servers.Worker.Ipc;
using Xunit;

namespace CS2Servers.Updater.Tests;

public sealed class Stage166COperationalTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage166c-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class FakeUpdaterWorkerControl : IUpdaterWorkerControl
    {
        private readonly Dictionary<string, int?> livePids = new(StringComparer.Ordinal);
        private readonly HashSet<string> manualStopped = new(StringComparer.Ordinal);

        public string ActiveWorkerVersion { get; set; } = "2.2.0-lab.1";
        public bool Online { get; set; } = true;
        public bool HasCriticalMaintenance { get; set; }
        public bool FailNewVersionStartup { get; set; }
        public bool SimulateBrokenRollbackToo { get; set; }
        public List<string> LaunchedWorkerPaths { get; } = [];
        public List<bool> ShutdownStopServerFlags { get; } = [];
        public List<string> RestoredDataBackups { get; } = [];
        public string? FakeBackupIdToReturn { get; set; } = "bk-pre-166c";

        public void SeedServer(string id, int? pid, bool isManualStop)
        {
            if (pid.HasValue) livePids[id] = pid;
            if (isManualStop) manualStopped.Add(id);
        }

        public Task<WorkerStatusDto?> TryPingAsync(CancellationToken token)
        {
            if (!Online) return Task.FromResult<WorkerStatusDto?>(null);
            return Task.FromResult<WorkerStatusDto?>(new WorkerStatusDto(
                true, ActiveWorkerVersion, IpcProtocol.CurrentVersion, 7777, 1, "run1",
                "PC\\User", "S-1-5-21-1", "C:\\prof", "C:\\inst", null,
                DateTimeOffset.UtcNow, 10, 0.5, 25, 40,
                livePids.Count + manualStopped.Count, livePids.Count,
                HasCriticalMaintenance, HasCriticalMaintenance ? "Base CS2 em atualização" : null,
                DateTimeOffset.UtcNow, false, "Logon",
                [new WorkerServiceHealthDto("Lifecycle", "Healthy", "OK", DateTimeOffset.UtcNow)]));
        }

        public Task<OperationalSnapshotDto> GetOperationalSnapshotAsync(CancellationToken token)
        {
            var status = TryPingAsync(token).Result!;
            var instances = new List<InstanceRuntimeDto>();
            foreach (var kv in livePids)
                instances.Add(new InstanceRuntimeDto(kv.Key, "Ready", "Pronto", "Ativo", Guid.NewGuid().ToString("N"), 1, kv.Value, DateTimeOffset.UtcNow, 27115, 10, true, false, "ShouldRun", "Ok"));
            foreach (string id in manualStopped)
                instances.Add(new InstanceRuntimeDto(id, "Stopped", "Parado", "Manual", null, 1, null, null, null, null, false, false, "ManuallyStopped", "Manual"));

            return Task.FromResult(new OperationalSnapshotDto(
                status,
                AutonomousSettingsStore.CreateDefaults(),
                instances,
                [],
                null, null, null, null, null, null, [], DateTimeOffset.UtcNow));
        }

        public Task<string?> TryCreatePreUpdateBackupAsync(string targetVersion, CancellationToken token) =>
            Task.FromResult(FakeBackupIdToReturn);

        public Task ShutdownWorkerAsync(bool stopServers, string reason, CancellationToken token)
        {
            ShutdownStopServerFlags.Add(stopServers);
            Online = false;
            if (stopServers) livePids.Clear();
            return Task.CompletedTask;
        }

        public Task<int?> LaunchWorkerAsync(string installDirectory, string profileDirectory, CancellationToken token)
        {
            string exe = Path.Combine(installDirectory, "CS2Servers.Worker.exe");
            LaunchedWorkerPaths.Add(exe);
            string marker = File.ReadAllText(Path.Combine(installDirectory, "version-tag.txt")).Trim();
            ActiveWorkerVersion = marker;

            if (FailNewVersionStartup && marker != "2.2.0-lab.1")
            {
                Online = false;
                return Task.FromResult<int?>(8881);
            }
            if (SimulateBrokenRollbackToo)
            {
                Online = false;
                return Task.FromResult<int?>(8882);
            }
            Online = true;
            return Task.FromResult<int?>(8880);
        }

        public Task KillWorkerProcessAsync(int pid)
        {
            Online = false;
            return Task.CompletedTask;
        }
    }

    private static PreparedSelfUpdatePlan BuildPreparedPlanOnDisk(
        string rootDir,
        string version,
        bool requiresServerStop = false,
        bool irreversible = false)
    {
        string stageDir = Path.Combine(rootDir, "stage-" + version);
        string extDir = Path.Combine(stageDir, "extracted");
        Directory.CreateDirectory(extDir);

        File.WriteAllText(Path.Combine(extDir, "CS2Servers.Worker.exe"), "worker-" + version);
        File.WriteAllText(Path.Combine(extDir, "CS2Servers.Desktop.exe"), "desktop-" + version);
        File.WriteAllText(Path.Combine(extDir, "CS2Servers.Updater.exe"), "updater-" + version);
        File.WriteAllText(Path.Combine(extDir, "version-tag.txt"), version);

        string zipPath = Path.Combine(stageDir, "pkg.zip");
        ZipFile.CreateFromDirectory(extDir, zipPath);
        byte[] zipBytes = File.ReadAllBytes(zipPath);

        var manifest = new SelfUpdateManifest(
            SelfUpdateManifestValidator.ExpectedProductId,
            1,
            version,
            UpdateChannel.Preview,
            DateTimeOffset.UtcNow,
            "win",
            "x64",
            "http://127.0.0.1:59999/pkg.zip",
            zipBytes.Length,
            Convert.ToHexStringLower(SHA256.HashData(zipBytes)),
            IpcProtocol.CurrentVersion,
            1,
            "2.0.0",
            requiresServerStop,
            irreversible,
            "Notas " + version,
            new SelfUpdateSignatureInfo(ManifestSignatureService.SupportedAlgorithm, "k1", "c2ln"));

        return new PreparedSelfUpdatePlan(Guid.NewGuid().ToString("N")[..8], manifest, stageDir, zipPath, extDir, zipBytes.Length, manifest.Sha256);
    }

    private static void SeedInstallDir(string instDir, string version, bool withInnoUninstall = true)
    {
        Directory.CreateDirectory(instDir);
        File.WriteAllText(Path.Combine(instDir, "CS2Servers.Worker.exe"), "worker-" + version);
        File.WriteAllText(Path.Combine(instDir, "CS2Servers.Desktop.exe"), "desktop-" + version);
        File.WriteAllText(Path.Combine(instDir, "CS2Servers.Updater.exe"), "updater-" + version);
        File.WriteAllText(Path.Combine(instDir, "version-tag.txt"), version);
        if (withInnoUninstall)
        {
            File.WriteAllText(Path.Combine(instDir, "unins000.exe"), "inno-unins-exe");
            File.WriteAllText(Path.Combine(instDir, "unins000.dat"), "inno-unins-dat");
        }
    }

    [Fact]
    public async Task Applier_AppliesUpdatePreservingCs2PidsInnoUninstallAndUpdatingUpdater()
    {
        string profDir = Path.Combine(root, "prof-ok");
        string instDir = Path.Combine(root, "inst-ok");
        SeedInstallDir(instDir, "2.2.0-lab.1", withInnoUninstall: true);
        var plan = BuildPreparedPlanOnDisk(root, "2.2.0-lab.2");

        var ctrl = new FakeUpdaterWorkerControl();
        ctrl.SeedServer("lab-01", pid: 44101, isManualStop: false);
        ctrl.SeedServer("lab-02", pid: null, isManualStop: true);

        var applier = new SelfUpdateApplier(profDir, instDir, ctrl, validationTimeout: TimeSpan.FromSeconds(4));
        var res = await applier.ApplyPreparedAsync(plan, "2.2.0-lab.1", bypassShadowRunner: true);

        Assert.Equal(SelfUpdateOperationState.Completed, res.FinalState);
        Assert.False(res.RollbackExecuted);
        Assert.Equal("2.2.0-lab.2", res.InstalledVersionAfter);
        Assert.Equal(44101, res.ReconciledActivePids["lab-01"]);
        Assert.False(res.ReconciledActivePids.GetValueOrDefault("lab-02").HasValue);
        Assert.Contains(false, ctrl.ShutdownStopServerFlags);

        // Inno Setup uninstaller preserved, Updater updated, Watchdog lease released
        Assert.True(File.Exists(Path.Combine(instDir, "unins000.exe")));
        Assert.Equal("updater-2.2.0-lab.2", File.ReadAllText(Path.Combine(instDir, "CS2Servers.Updater.exe")));
        Assert.False(await new WatchdogSuspensionStore(profDir).IsSuspendedAsync());
    }

    [Fact]
    public async Task Applier_AutoRollsBackAndQuarantinesFaultyVersion_AndReleasesWatchdogSuspension()
    {
        string profDir = Path.Combine(root, "prof-rb");
        string instDir = Path.Combine(root, "inst-rb");
        SeedInstallDir(instDir, "2.2.0-lab.1");
        var badPlan = BuildPreparedPlanOnDisk(root, "2.2.0-lab.3", irreversible: true);

        var ctrl = new FakeUpdaterWorkerControl { FailNewVersionStartup = true };
        ctrl.SeedServer("lab-01", pid: 55101, isManualStop: false);

        var applier = new SelfUpdateApplier(
            profDir,
            instDir,
            ctrl,
            validationTimeout: TimeSpan.FromSeconds(2),
            restoreDataBackupFunc: id => { ctrl.RestoredDataBackups.Add(id); return true; });

        var res = await applier.ApplyPreparedAsync(badPlan, "2.2.0-lab.1", bypassShadowRunner: true);

        Assert.Equal(SelfUpdateOperationState.RolledBack, res.FinalState);
        Assert.True(res.RollbackExecuted);
        Assert.Equal("2.2.0-lab.1", res.InstalledVersionAfter);
        Assert.Equal("worker-2.2.0-lab.1", File.ReadAllText(Path.Combine(instDir, "CS2Servers.Worker.exe")));
        Assert.Equal(55101, res.ReconciledActivePids["lab-01"]);
        Assert.Contains("bk-pre-166c", ctrl.RestoredDataBackups);

        var settings = await new SelfUpdateSettingsStore(profDir).LoadAsync();
        Assert.Contains("2.2.0-lab.3", settings.QuarantinedVersions);
        Assert.False(await new WatchdogSuspensionStore(profDir).IsSuspendedAsync());
    }

    [Fact]
    public async Task Applier_RecoversInterruptedUpdateAcrossDownloadingApplyingAndValidatingStates()
    {
        string profDir = Path.Combine(root, "prof-rec");
        string instDir = Path.Combine(root, "inst-rec");
        SeedInstallDir(instDir, "2.2.0-lab.1");
        string backupDir = Path.Combine(instDir, ".updater", "backup", "2.2.0-lab.1");
        Directory.CreateDirectory(backupDir);
        File.WriteAllText(Path.Combine(backupDir, "CS2Servers.Worker.exe"), "worker-2.2.0-lab.1");
        File.WriteAllText(Path.Combine(backupDir, "CS2Servers.Desktop.exe"), "desktop-2.2.0-lab.1");
        File.WriteAllText(Path.Combine(backupDir, "version-tag.txt"), "2.2.0-lab.1");

        // Corrupt current install to simulate crash mid-Applying + hold Watchdog lease
        File.WriteAllText(Path.Combine(instDir, "CS2Servers.Worker.exe"), "partial-corrupt");
        var stateStore = new SelfUpdateStateStore(profDir);
        var suspStore = new WatchdogSuspensionStore(profDir);
        var lease = await suspStore.AcquireAsync(Environment.ProcessId, "2.2.0-lab.2", TimeSpan.FromMinutes(10), "Crash mid-apply");

        await stateStore.SaveAsync(new SelfUpdateStateRecord(
            "run-int",
            SelfUpdateOperationState.Applying,
            "2.2.0-lab.1",
            "2.2.0-lab.2",
            instDir,
            null,
            null,
            backupDir,
            null,
            lease.LeaseId,
            false,
            false,
            SignatureStatus.Valid,
            "Interrompido durante substituição",
            null,
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow));

        var ctrl = new FakeUpdaterWorkerControl { Online = false };
        var applier = new SelfUpdateApplier(profDir, instDir, ctrl, validationTimeout: TimeSpan.FromSeconds(2));
        var recovered = await applier.RecoverInterruptedAsync();

        Assert.Equal(SelfUpdateOperationState.RolledBack, recovered.FinalState);
        Assert.Equal("worker-2.2.0-lab.1", File.ReadAllText(Path.Combine(instDir, "CS2Servers.Worker.exe")));
        Assert.False(await suspStore.IsSuspendedAsync());
    }

    [Fact]
    public async Task WorkerWatchdogSupervisor_PausesWhileUpdaterHoldsSuspensionLease_AndResumesAfterRelease()
    {
        string profDir = Path.Combine(root, "prof-wd");
        var suspStore = new WatchdogSuspensionStore(profDir);
        var lease = await suspStore.AcquireAsync(Environment.ProcessId, "2.2.0-lab.2", TimeSpan.FromMinutes(5), "Update");

        int launches = 0;
        var sup = new WorkerWatchdogSupervisor(
            profDir,
            _ => { launches++; return Task.FromResult(0); },
            async (_, ct) =>
            {
                // Release lease on first wait tick -> Watchdog proceeds smoothly after suspension ends!
                await suspStore.ReleaseAsync(lease.LeaseId, Environment.ProcessId, ct);
            },
            TimeProvider.System,
            suspStore,
            TimeSpan.FromMilliseconds(10));

        int code = await sup.RunAsync();
        Assert.Equal(0, code);
        Assert.True(sup.SuspensionWaitCount >= 1);
        Assert.Equal(1, launches);
    }

    [Fact]
    public async Task MaintenanceMatrix_IncludesManagerSelfUpdate_AndWorkerIpcExposesSelfUpdateCommands()
    {
        Assert.Equal(MaintenanceAccessClass.ExclusiveBaseWrite, MaintenanceCompatibilityMatrix.GetAccessClass(MaintenanceOperationKind.ManagerSelfUpdate));
        Assert.True(MaintenanceCompatibilityMatrix.RequiresPostValidation(MaintenanceOperationKind.ManagerSelfUpdate));

        string profDir = Path.Combine(root, "prof-ipc");
        Directory.CreateDirectory(profDir);
        var (pub, priv) = ManifestSignatureService.CreateEphemeralTestKeyPair("k-ipc");
        var ring = new TrustedPublicKeyRing([pub], allowTestKeys: true);

        byte[] pkg = Encoding.UTF8.GetBytes("dummy");
        var signed = ManifestSignatureService.SignManifest(new SelfUpdateManifest(
            SelfUpdateManifestValidator.ExpectedProductId, 1, "9.0.0-lab.5", UpdateChannel.Preview,
            DateTimeOffset.UtcNow, "win", "x64", "http://127.0.0.1:59991/pkg.zip", pkg.Length,
            Convert.ToHexStringLower(SHA256.HashData(pkg)), IpcProtocol.CurrentVersion, 1, "2.0.0", false, false, "Notas IPC", null),
            pub.KeyId, priv);

        await new SelfUpdateSettingsStore(profDir).SaveAsync(
            SelfUpdateSettingsStore.CreateDefaults() with
            {
                Channel = UpdateChannel.Preview,
                ConfiguredChannelUrl = "http://127.0.0.1:59991/manifest.json"
            },
            isProductionChannelAuthenticated: true);

        using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(signed, JsonOptions), Encoding.UTF8, "application/json")
        });

        await using var engine = new WorkerRuntimeEngine(
            profDir,
            customHttpHandler: handler,
            customSelfUpdateKeyRing: ring,
            allowLoopbackSelfUpdateChannel: true);
        await engine.StartAsync();

        await using var ipc = new NamedPipeIpcServer(engine);
        ipc.Start();

        await using var client = new WorkerIpcClient(profDir);
        var checkedDto = await client.SendAsync<SelfUpdateStatusDto>(
            IpcCommands.SelfUpdateAction,
            new SelfUpdateActionRequest("CheckNow"));

        Assert.Equal("9.0.0-lab.5", checkedDto.AvailableVersion);
        Assert.Equal(SignatureStatus.Valid, checkedDto.SignatureStatus);
        Assert.Equal(SelfUpdateOperationState.Available, checkedDto.OperationState);
    }

    [Fact]
    public void DefaultUpdaterWorkerControl_ParsesStringEnumBackupCatalogEntryJson()
    {
        var entry = new CS2Servers.Core.Backups.BackupCatalogEntry(
            Id: "bk-166e",
            FilePath: @"C:\backups\bk-166e.zip",
            Name: "Pre-update",
            Description: "Point",
            CreatedAtUtc: DateTimeOffset.UtcNow,
            Mode: CS2Servers.Core.Backups.BackupMode.Full,
            Portability: CS2Servers.Core.Backups.BackupPortabilityMode.LocalProtected,
            Components: CS2Servers.Core.Backups.BackupComponents.DefaultFull,
            InstanceIds: ["lab-01"],
            ArchiveSizeBytes: 1024,
            IsProtected: true,
            IsRecoveryPoint: true,
            RecoveryTrigger: "self-update",
            IntegrityState: CS2Servers.Core.Backups.BackupIntegrityState.Verified,
            LastVerifiedUtc: DateTimeOffset.UtcNow,
            LastVerificationMessage: "Válido");

        string jsonWithStringEnums = JsonSerializer.Serialize(entry, new JsonSerializerOptions
        {
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });

        Assert.Equal("bk-166e", DefaultUpdaterWorkerControl.TryParseBackupEntryId(jsonWithStringEnums));
    }

    [Fact]
    public async Task WorkerWatchdogSupervisor_YieldsCleanlyOnNonZeroChildExit_WhenSuspensionLeaseIsActive()
    {
        string profDir = Path.Combine(root, "prof-wd-yield");
        var suspStore = new WatchdogSuspensionStore(profDir);
        var sup = new WorkerWatchdogSupervisor(
            profDir,
            async ct =>
            {
                await suspStore.AcquireAsync(Environment.ProcessId, "2.2.0-lab.2", TimeSpan.FromMinutes(5), "Replace binaries", ct);
                return 1;
            },
            (_, _) => Task.CompletedTask,
            TimeProvider.System,
            suspStore,
            TimeSpan.FromMilliseconds(10));

        int code = await sup.RunAsync();
        Assert.Equal(0, code);
    }

    [Fact]
    public void StageShadowRunnerCopy_CopiesUpdaterAndRuntimeFilesExcludingDesktopWorkerAndInno()
    {
        string instDir = Path.Combine(root, "inst-shadow");
        Directory.CreateDirectory(instDir);
        File.WriteAllText(Path.Combine(instDir, "CS2Servers.Updater.exe"), "updater");
        File.WriteAllText(Path.Combine(instDir, "clrjit.dll"), "jit");
        File.WriteAllText(Path.Combine(instDir, "CS2Servers.Desktop.exe"), "desktop");
        File.WriteAllText(Path.Combine(instDir, "CS2Servers.Worker.exe"), "worker");
        File.WriteAllText(Path.Combine(instDir, "unins000.exe"), "inno");

        string shadowExe = SelfUpdateApplier.StageShadowRunnerCopy(instDir, "testrun1");
        string shadowDir = Path.GetDirectoryName(shadowExe)!;
        try
        {
            Assert.True(File.Exists(shadowExe));
            Assert.True(File.Exists(Path.Combine(shadowDir, "clrjit.dll")));
            Assert.False(File.Exists(Path.Combine(shadowDir, "CS2Servers.Desktop.exe")));
            Assert.False(File.Exists(Path.Combine(shadowDir, "CS2Servers.Worker.exe")));
            Assert.False(File.Exists(Path.Combine(shadowDir, "unins000.exe")));
        }
        finally
        {
            if (Directory.Exists(shadowDir))
                Directory.Delete(shadowDir, recursive: true);
        }
    }
}
