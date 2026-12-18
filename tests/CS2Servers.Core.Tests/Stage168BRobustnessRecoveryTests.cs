using System.Net;
using System.Net.Http;
using System.Text;
using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Operations;
using CS2Servers.Core.SelfUpdate;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Tests;

public sealed class Stage168BRobustnessRecoveryTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "cs2-168b-" + Guid.NewGuid().ToString("N")[..8]);

    public Stage168BRobustnessRecoveryTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class FailingOrRateLimitHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(responder(request));
        }
    }

    private sealed class NetworkDropHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("Ligação de rede temporariamente indisponível.");
    }

    [Fact]
    public async Task GitHubInspector_HandlesNetworkLoss_AndRateLimit_WithoutCrashing()
    {
        using var netHttp = new HttpClient(new NetworkDropHandler());
        var dropInspector = new GitHubPluginInspector(netHttp);
        var netEx = await Assert.ThrowsAsync<InvalidDataException>(() => dropInspector.InspectAsync("abnerfs/cs2-rockthevote"));
        Assert.Contains("Falha de ligação", netEx.Message);

        var handler = new FailingOrRateLimitHandler(_ =>
        {
            var r = new HttpResponseMessage((HttpStatusCode)429);
            r.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
            r.Headers.TryAddWithoutValidation("X-RateLimit-Reset", DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString());
            return r;
        });
        using var rlHttp = new HttpClient(handler);
        var rlInspector = new GitHubPluginInspector(rlHttp);

        await Assert.ThrowsAsync<InvalidDataException>(() => rlInspector.InspectAsync("abnerfs/cs2-rockthevote"));
        int callsAfterFirst = handler.Calls;

        // Second immediate call should be short-circuited by local rate-limit block without hammering GitHub
        await Assert.ThrowsAsync<InvalidDataException>(() => rlInspector.InspectAsync("abnerfs/cs2-rockthevote"));
        Assert.Equal(callsAfterFirst, handler.Calls);
    }

    [Fact]
    public async Task Installation_RejectsInsufficientDiskSpace_AndHandlesMissingSteamCmdCleanly()
    {
        string installDir = Path.Combine(root, "inst-low-space");
        var lowSpace = new Installation(installDir, freeSpaceProvider: _ => 1024L * 1024L * 100L); // 100 MiB
        var lowRes = await lowSpace.InstallAsync(progress: null, CancellationToken.None);
        Assert.NotEqual("Concluída", lowRes.Status);
        Assert.Contains("GiB", lowRes.Message);

        // Marked V2 install dir with SteamCMD returning non-zero failure -> InstallResult Falhou (or clear error), not "Em curso"
        string baseDir = Path.Combine(root, "inst-bad-steam");
        var runner = new FakeFailProcessRunner();
        var inst = new Installation(baseDir, runner, _ => 500L * 1024L * 1024L * 1024L);
        inst.PrepareRoot();
        Directory.CreateDirectory(inst.SteamDirectory);
        await File.WriteAllBytesAsync(Path.Combine(inst.SteamDirectory, "steamcmd.exe"), [1, 2, 3, 4]);

        var failRes = await inst.InstallAsync(progress: null, CancellationToken.None);
        Assert.NotEqual("Concluída", failRes.Status);
        var inspect = await inst.InspectAsync();
        Assert.False(inspect.IsBaseVerified);
        Assert.NotEqual("Em curso", inspect.OperationStatus);
    }

    private sealed class FakeFailProcessRunner : IProcessRunner
    {
        public Task<int> RunAsync(string executable, string workingDirectory, IReadOnlyList<string> arguments, Action<string> onOutput, CancellationToken token)
        {
            onOutput("ERROR! Failed to install app '730'");
            return Task.FromResult(8);
        }
    }

    [Fact]
    public async Task BackupService_RejectsInsufficientSpace_AndHandlesCancellationCleanly()
    {
        string prof = Path.Combine(root, "prof-bk");
        string dest = Path.Combine(root, "bk-dest");
        Directory.CreateDirectory(prof);
        Directory.CreateDirectory(dest);
        await File.WriteAllTextAsync(Path.Combine(prof, "automations.json"), "{}");

        // Insufficient disk space
        var storeLow = new BackupMetadataStore(prof);
        var svcLow = new BackupService(prof, () => null, new InstanceLifecycleManager(() => null), () => true, storeLow, freeSpaceProvider: _ => 1024L);
        await Assert.ThrowsAsync<IOException>(() => svcLow.CreateBackupAsync(
            new CreateBackupRequest("low-space", "desc", BackupMode.Custom, BackupComponents.Automations, BackupPortabilityMode.LocalProtected, DestinationDirectory: dest)));

        // Cancellation before completion must leave catalog clean and no verified leftover registered
        var storeCancel = new BackupMetadataStore(prof);
        var svcCancel = new BackupService(prof, () => null, new InstanceLifecycleManager(() => null), () => true, storeCancel, freeSpaceProvider: _ => 100L * 1024 * 1024 * 1024);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svcCancel.CreateBackupAsync(
            new CreateBackupRequest("cancelled", "desc", BackupMode.Custom, BackupComponents.Automations, BackupPortabilityMode.LocalProtected, DestinationDirectory: dest),
            token: cts.Token));
        Assert.Empty(await svcCancel.ListBackupsAsync());
    }

    [Fact]
    public async Task CorruptedPrimaryStateFiles_RecoverCleanlyFromBakFallbacks()
    {
        string prof = Path.Combine(root, "prof-corrupt");
        Directory.CreateDirectory(prof);

        // 1. AutonomousSettingsStore
        var autoSettings = new AutonomousSettingsStore(prof);
        var savedAuto = await autoSettings.SaveAsync(AutonomousSettingsStore.CreateDefaults() with { MaxWorkerRestartAttempts = 9 });
        await autoSettings.SaveAsync(savedAuto with { WorkerFailureWindowMinutes = 45 });
        await File.WriteAllTextAsync(autoSettings.SettingsPath, "{ corrupted");
        var recoveredAuto = await autoSettings.LoadAsync();
        Assert.Equal(9, recoveredAuto.MaxWorkerRestartAttempts);

        // 2. NotificationCenterService
        var notifs = new NotificationCenterService(prof);
        await notifs.InitializeAsync();
        await notifs.RecordOrUpdateAsync("Alerta 1", "Desc 1", NotificationSource.Worker, NotificationCategory.Info, "k1");
        await notifs.RecordOrUpdateAsync("Alerta 2", "Desc 2", NotificationSource.Worker, NotificationCategory.Info, "k2");
        await File.WriteAllTextAsync(notifs.StoreFilePath, "corrupt-json!!!");
        var notifsReloaded = new NotificationCenterService(prof);
        await notifsReloaded.InitializeAsync();
        Assert.True(notifsReloaded.Query(new NotificationQueryRequest()).TotalCount >= 1);

        // 3. OperationalIntentStore
        var intents = new OperationalIntentStore(prof);
        await intents.SetIntentAsync("lab-01", ServerOperationalIntent.ShouldRun, "Manual start");
        await intents.SetIntentAsync("lab-02", ServerOperationalIntent.ManuallyStopped, "Manual stop");
        await File.WriteAllTextAsync(intents.StorePath, "{{{broken");
        var recIntents = await intents.LoadAsync();
        Assert.Equal(ServerOperationalIntent.ShouldRun, recIntents.Intents["lab-01"].Intent);

        // 4. ComponentUpdateStore & SelfUpdateSettingsStore
        var compStore = new ComponentUpdateStore();
        await compStore.SaveAsync(prof, ComponentUpdateStore.CreateEmpty());
        await compStore.SaveAsync(prof, ComponentUpdateStore.CreateEmpty() with { Components = [ComponentUpdateRecord.CreateInitial(ManagedComponentKind.Cs2Base, "b1", @"C:\Lab")] });
        await File.WriteAllTextAsync(ComponentUpdateStore.GetStorePath(prof), "broken");
        var compRec = await compStore.LoadAsync(prof);
        Assert.Equal(1, compRec.SchemaVersion);

        var selfStore = new SelfUpdateSettingsStore(prof);
        await selfStore.SaveAsync(SelfUpdateSettingsStore.CreateDefaults() with { CheckIntervalHours = 12 }, isProductionChannelAuthenticated: false);
        await selfStore.SaveAsync(SelfUpdateSettingsStore.CreateDefaults() with { CheckIntervalHours = 24 }, isProductionChannelAuthenticated: false);
        await File.WriteAllTextAsync(selfStore.SettingsPath, "broken");
        var selfRec = await selfStore.LoadAsync();
        Assert.Equal(12, selfRec.CheckIntervalHours);
    }

    [Fact]
    public async Task AutomationScheduler_RecoversMissedTaskPolicies_RunOnceOnStartupVsIgnore()
    {
        string prof = Path.Combine(root, "prof-missed");
        Directory.CreateDirectory(prof);
        var autoStore = new AutomationStore(prof);
        var lifecycle = new InstanceLifecycleManager(() => null);
        var recovery = new AutoRecoveryCoordinator(lifecycle, _ => null, () => true);

        var now = DateTimeOffset.UtcNow;
        var runOnceTask = new AutomationTaskDefinition(
            "missed-runonce", "Run Once Log Clean", AutomationKind.CleanOldLogs, true,
            ScheduleMode.Interval, null, [], 30, AutomationTargetScope.SharedBase, [],
            MissedTaskPolicy.RunOnceOnStartup, false, 0, false,
            null, now.AddHours(-2), now.AddHours(-1), null, null);

        var ignoreTask = new AutomationTaskDefinition(
            "missed-ignore", "Ignore Log Clean", AutomationKind.CleanOldLogs, true,
            ScheduleMode.Interval, null, [], 30, AutomationTargetScope.SharedBase, [],
            MissedTaskPolicy.Ignore, false, 0, false,
            null, now.AddHours(-2), now.AddHours(-1), null, null);

        await autoStore.SaveAsync(new AutomationStoreDocument(1, [runOnceTask, ignoreTask], [], []));

        await using var scheduler = new AutomationSchedulerService(
            autoStore, recovery, lifecycle, () => null, () => [], () => true);
        await scheduler.InitializeAsync(startTimer: false);

        var tasks = scheduler.GetTasksSnapshot();
        var tRunOnce = tasks.First(t => t.Id == "missed-runonce");
        var tIgnore = tasks.First(t => t.Id == "missed-ignore");
        // RunOnceOnStartup must have executed or scheduled immediate run while Ignore stays cleanly skipped forward
        Assert.NotNull(tIgnore.NextRunUtc);
        Assert.True(tIgnore.NextRunUtc > now.AddMinutes(-1));
        Assert.True(tRunOnce.LastRunUtc is not null || scheduler.GetHistorySnapshot().Any(h => h.TaskId == "missed-runonce"));
    }
}
