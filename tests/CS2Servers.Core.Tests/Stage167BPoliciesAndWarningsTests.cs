using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Governance;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Operations;
using CS2Servers.Core.SelfUpdate;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Tests;

public sealed class Stage167BPoliciesAndWarningsTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage167b-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private static TimeZoneInfo CreateDstTestTimeZone()
    {
        var spring = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 1, 0, 0), 3, 5, DayOfWeek.Sunday);
        var fall = TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 10, 5, DayOfWeek.Sunday);
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            spring,
            fall);
        return TimeZoneInfo.CreateCustomTimeZone("Lab-DST-TZ", TimeSpan.Zero, "Lab DST", "Lab Standard", "Lab Daylight", [rule]);
    }

    [Fact]
    public void MaintenanceWindowEvaluator_HandlesCrossMidnight_PreviousDayOwnership_AndDstTransitions()
    {
        var dstTz = CreateDstTestTimeZone();
        var policy = new MaintenancePolicy(
            AllowedDaysOfWeek: [DayOfWeek.Monday, DayOfWeek.Wednesday],
            WindowStartLocal: new TimeOnly(23, 0),
            WindowEndLocal: new TimeOnly(5, 0),
            TimeZoneId: dstTz.Id);

        // Fallback test on Monday UTC+0: 2026-12-14 is Monday
        var mon2330 = new DateTimeOffset(2026, 12, 14, 23, 30, 0, TimeSpan.Zero);
        Assert.True(MaintenanceWindowEvaluator.EvaluateWindow(mon2330, policy).IsWithinWindow);

        // Tuesday 02:15 belongs to Monday's cross-midnight window -> ALLOWED
        var tue0215 = new DateTimeOffset(2026, 12, 15, 2, 15, 0, TimeSpan.Zero);
        Assert.True(MaintenanceWindowEvaluator.EvaluateWindow(tue0215, policy).IsWithinWindow);

        // Tuesday 05:05 is past end -> REJECTED
        var tue0505 = new DateTimeOffset(2026, 12, 15, 5, 5, 0, TimeSpan.Zero);
        Assert.False(MaintenanceWindowEvaluator.EvaluateWindow(tue0505, policy).IsWithinWindow);

        // Wednesday 02:15 belongs to Tuesday's window (Tuesday NOT allowed) -> REJECTED
        var wed0215 = new DateTimeOffset(2026, 12, 16, 2, 15, 0, TimeSpan.Zero);
        Assert.False(MaintenanceWindowEvaluator.EvaluateWindow(wed0215, policy).IsWithinWindow);

        // DST Spring Forward: last Sunday of March 2026 (2026-03-29). 01:00 local jumps to 02:00 (+01:00).
        // With daily window starting 01:30 (invalid time skipped on DST forward), ComputeNextWindowStartUtc must shift cleanly without throwing.
        var dstWindowPolicy = new MaintenancePolicy(
            AllowedDaysOfWeek: [DayOfWeek.Sunday],
            WindowStartLocal: new TimeOnly(1, 30),
            WindowEndLocal: new TimeOnly(3, 0),
            TimeZoneId: dstTz.Id);
        var beforeSpring = new DateTimeOffset(2026, 3, 29, 0, 30, 0, TimeSpan.Zero);
        var nextDst = MaintenanceWindowEvaluator.ComputeNextWindowStartUtc(beforeSpring, dstWindowPolicy);
        Assert.NotNull(nextDst);

        // Fall Back: last Sunday of October 2026 (2026-10-25). 01:30 UTC is 01:30 standard time (post-ambiguous transition).
        var fallWindow = new MaintenancePolicy(
            AllowedDaysOfWeek: [DayOfWeek.Sunday],
            WindowStartLocal: new TimeOnly(1, 0),
            WindowEndLocal: new TimeOnly(4, 0),
            TimeZoneId: dstTz.Id);
        Assert.True(MaintenanceWindowEvaluator.EvaluateWindow(new DateTimeOffset(2026, 10, 25, 1, 30, 0, TimeSpan.Zero), fallWindow).IsWithinWindow);
    }

    [Fact]
    public async Task PlayerWarningCoordinator_SendsSanitizedMilestones_Deduplicates_Cancels_AndReschedulesOnDefer()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var install = new Installation(root, freeSpaceProvider: _ => 50L * 1024 * 1024 * 1024);
        install.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "cs2-fake");

        var sentCommands = new List<string>();
        var rconClient = new RecordingRconClient(sentCommands);
        var launcher = new FakeLauncher();
        var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FreePortProbe(), rconClient: rconClient);
        var prof = new InstanceLaunchProfile(
            new CatalogInstance("lab-01", "Lab 01", "Lab 01", "de_mirage", "casual", 27115, 10, 64, true, [], false),
            "pw", "");
        await lifecycle.StartAsync(prof);
        launcher.LastProcess!.EmitReady();
        var rconSvc = new RconService(() => install, lifecycle, rconClient, resolveServerPassword: _ => "pw", clock: () => clock.GetUtcNow());

        var coord = new MaintenancePlayerWarningCoordinator(rconSvc, clock);
        var stopAt = clock.GetUtcNow().AddSeconds(600);
        var policy = new MaintenancePolicy(
            WarningScheduleSeconds: [600, 300, 60, 30],
            WarningMessageTemplate: "Aviso ({motivo}) em {tempo} - {servidor}");

        // Inject RCON command injection characters into reason -> must be stripped cleanly in single say command
        var first = await coord.DispatchDueWarningsAsync("op-1", "Patch; quit\nstatus \"evil\"", [prof], stopAt, policy);
        Assert.Single(first);
        Assert.DoesNotContain(';', sentCommands[0]);
        Assert.DoesNotContain('\n', sentCommands[0]);
        Assert.DoesNotContain('"', sentCommands[0]);
        Assert.StartsWith("say ", sentCommands[0]);

        // Duplicate tick at 600s -> ZERO extra sends
        var dup = await coord.DispatchDueWarningsAsync("op-1", "Patch", [prof], stopAt, policy);
        Assert.Empty(dup);

        // Advance to 300s milestone -> sends once
        clock.Advance(TimeSpan.FromSeconds(300));
        var second = await coord.DispatchDueWarningsAsync("op-1", "Patch", [prof], stopAt, policy);
        Assert.Single(second);

        // Defer pushes target +10 minutes (now 900s remaining) -> milestones must recalculate cleanly without duplicating
        var deferredStop = clock.GetUtcNow().AddSeconds(900);
        coord.RescheduleOnDefer("op-1", deferredStop);
        clock.Advance(TimeSpan.FromSeconds(600)); // now 300s remaining on deferred timeline
        var postDefer = await coord.DispatchDueWarningsAsync("op-1", "Patch", [prof], deferredStop, policy);
        Assert.Single(postDefer);

        // Cancel operation -> late dispatch produces ZERO commands
        coord.CancelPendingWarnings("op-1");
        clock.Advance(TimeSpan.FromSeconds(270));
        var afterCancel = await coord.DispatchDueWarningsAsync("op-1", "Patch", [prof], deferredStop, policy);
        Assert.Empty(afterCancel);
    }

    [Fact]
    public async Task Orchestrator_NeverAssumesUnknownPlayersZero_AndRespectsBlockAlwaysPolicy()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 3, 0, 0, TimeSpan.Zero));
        var install = new Installation(root, freeSpaceProvider: _ => 50L * 1024 * 1024 * 1024);
        install.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(install.Executable)!);
        File.WriteAllText(install.Executable, "cs2-fake");

        // Rcon returns unparseable garbage so player count confidence is Unknown
        var garbageRcon = new GarbageStatusRconClient();
        var prof = new InstanceLaunchProfile(
            new CatalogInstance("lab-01", "Lab 01", "Lab 01", "de_mirage", "casual", 27115, 10, 64, true, [], false),
            "pw", "");
        var launcher = new FakeLauncher();
        var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FreePortProbe(), rconClient: garbageRcon);
        await lifecycle.StartAsync(prof);
        launcher.LastProcess!.EmitReady();
        using var autoRec = new AutoRecoveryCoordinator(lifecycle, _ => prof, () => true, timeProvider: clock);
        var rconSvc = new RconService(() => install, lifecycle, garbageRcon, resolveServerPassword: _ => "pw", clock: () => clock.GetUtcNow());

        await using var orch = new MaintenanceOrchestratorService(root, () => install, () => [prof], lifecycle, autoRec, rconSvc, timeProvider: clock);
        orch.RegisterHandler(MaintenanceOperationKind.Cs2BaseUpdate, (_, _, _) => Task.FromResult(new MaintenanceHandlerResult(true, "OK")));
        await orch.InitializeAndRecoverAsync();

        var op = await orch.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.Cs2BaseUpdate,
            MaintenanceOperationOrigin.Automatic,
            "Auto CS2 Patch",
            install.BaseDirectory,
            ["lab-01"]));

        await orch.ProcessPendingAsync();
        var snap = orch.GetSnapshot().Queue.First(q => q.Id == op.Id);
        Assert.Equal(MaintenanceOperationState.Deferred, snap.State);
        Assert.Contains("desconhecida", snap.DeferReason, StringComparison.OrdinalIgnoreCase);

        await lifecycle.StopAsync("lab-01");
    }

    [Fact]
    public async Task AutonomousProfileService_AndGovernanceManager_PreserveSafetyRulesAndEncryptWebhook()
    {
        Directory.CreateDirectory(root);
        var install = new Installation(root, freeSpaceProvider: _ => 50L * 1024 * 1024 * 1024);
        var autoStore = new AutonomousSettingsStore(root);
        await autoStore.SaveAsync(AutonomousSettingsStore.CreateDefaults() with { ContinueAfterUiClose = false });
        var prof = new InstanceLaunchProfile(
            new CatalogInstance("lab-01", "Lab 01", "Lab 01", "de_mirage", "casual", 27115, 10, 64, true, [], false),
            "pw", "");
        var lifecycle = new InstanceLifecycleManager(() => install);
        using var recovery = new AutoRecoveryCoordinator(lifecycle, _ => prof, () => true);
        recovery.LoadPolicies([new AutoRecoveryPolicy("lab-01", Enabled: true, 10, 3, 15, true, false)]);
        await using var orch = new MaintenanceOrchestratorService(root, () => install, () => [prof], lifecycle, recovery);
        await orch.InitializeAndRecoverAsync();

        using var http = new HttpClient(new DummyHandler());
        var fw = new FrameworkManagerService(http);
        var ws = new SteamWorkshopService(http);
        await using var updCoord = new CentralUpdateCoordinatorService(root, () => install, () => [prof], lifecycle, orch, fw, ws);
        await updCoord.InitializeAsync();

        await using var selfCoord = new SelfUpdateCoordinatorService(root, root, http); // ProductionDefault -> unauthenticated
        await selfCoord.InitializeAsync();

        var bkStore = new BackupMetadataStore(root);
        var notif = new NotificationCenterService(root);
        await notif.InitializeAsync();

        var gov = new GovernanceManagerService(root, autoStore, orch, updCoord, selfCoord, bkStore, notif, () => install.Root);
        await gov.InitializeAsync();

        // Preview ConservativeAutonomous -> must show security note blocking Manager Automatic update
        var preview = await gov.PreviewProfileAsync(AutonomousOperationProfile.ConservativeAutonomous);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Changes, c => c.SecurityNote?.Contains("bloqueada", StringComparison.OrdinalIgnoreCase) == true);

        // Unconfirmed apply MUST fail
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gov.ApplyProfileAsync(new ApplyAutonomousProfileRequest(AutonomousOperationProfile.ConservativeAutonomous, Confirmed: false)));

        // Confirmed apply updates Autonomous & Maintenance but keeps Manager SelfUpdatePolicy != Automatic
        await gov.ApplyProfileAsync(new ApplyAutonomousProfileRequest(AutonomousOperationProfile.ConservativeAutonomous, Confirmed: true));
        Assert.Equal(SelfUpdatePolicy.CheckAndNotify, selfCoord.GetStatusSnapshot().Policy);

        // Switch to Manual -> explicitly authorized AutoRecovery MUST stay enabled
        await gov.ApplyProfileAsync(new ApplyAutonomousProfileRequest(AutonomousOperationProfile.Manual, Confirmed: true));
        Assert.True(recovery.GetPolicy("lab-01").Enabled);

        // Save webhook URL encrypted via DPAPI -> raw secret never appears in DTO or on disk
        var saved = await gov.SaveSettingsAsync(
            gov.GetCurrentSettings() with
            {
                ExternalAlerts = new ExternalAlertSettingsDto(Enabled: true)
            },
            newPlaintextWebhookUrl: "https://discord.com/api/webhooks/123456789/SuperSecretWebhookTokenXYZ");

        Assert.Null(saved.ExternalAlerts.ProtectedWebhookUrl);
        Assert.DoesNotContain("SuperSecretWebhookTokenXYZ", saved.ExternalAlerts.MaskedWebhookDisplay ?? "");
        Assert.Equal("https://discord.com/api/webhooks/123456789/SuperSecretWebhookTokenXYZ", gov.TryUnprotectWebhookUrl());
        string diskRaw = await File.ReadAllTextAsync(Path.Combine(root, "governance-settings.json"));
        Assert.DoesNotContain("SuperSecretWebhookTokenXYZ", diskRaw);
    }

    private sealed class FakeClock(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset current = initialUtc;
        public void Advance(TimeSpan delta) => current = current.Add(delta);
        public override DateTimeOffset GetUtcNow() => current;
    }

    private sealed class RecordingRconClient(List<string> sink) : IRconClient
    {
        public Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            sink.Add(command);
            return Task.FromResult<IReadOnlyList<string>>(["ok"]);
        }
    }

    private sealed class GarbageStatusRconClient : IRconClient
    {
        public Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(["unparseable garbage line"]);
    }

    private sealed class FakeLauncher : IManagedProcessLauncher
    {
        public FakeProcess? LastProcess { get; private set; }
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            LastProcess = new FakeProcess(50101);
            return LastProcess;
        }
    }

    private sealed class FakeProcess(int pid) : IManagedProcess
    {
        public int ProcessId => pid;
        public DateTimeOffset StartTimeUtc { get; } = DateTimeOffset.UtcNow;
        public bool HasExited { get; private set; }
        public int? ExitCode => HasExited ? 0 : null;
        public event Action<string, bool>? OutputLineReceived;
        public event Action<int?>? Exited;
        public void EmitReady() => OutputLineReceived?.Invoke("10 player server started", false);
        public Task<bool> TryWriteLineAsync(string line, CancellationToken token = default) => Task.FromResult(false);
        public void KillTree() { HasExited = true; Exited?.Invoke(0); }
        public Task WaitForExitAsync(CancellationToken token = default) => Task.CompletedTask;
        public ProcessResourceMetrics? TryReadMetrics() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FreePortProbe : IPortProbe
    {
        public bool IsPortInUse(int port) => false;
    }

    private sealed class DummyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}
