using System.Net;
using System.Text.Json;
using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Governance;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Operations;
using CS2Servers.Core.SelfUpdate;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Tests;

public sealed class OperationProfilesCoreTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "op-profiles-core-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class FakeClock(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset current = initialUtc;
        public void Advance(TimeSpan delta) => current = current.Add(delta);
        public override DateTimeOffset GetUtcNow() => current;
    }

    private sealed class FakePortProbe : IPortProbe
    {
        public bool IsPortInUse(int port) => false;
    }

    private sealed class FakeLauncher : IManagedProcessLauncher
    {
        private int nextPid = 71000;
        public FakeProcess? LastProcess { get; private set; }
        public IManagedProcess Start(string executablePath, string workingDirectory, IReadOnlyList<string> arguments)
        {
            LastProcess = new FakeProcess(Interlocked.Increment(ref nextPid));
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

    private sealed class ScriptedRconClient(Func<string, string[]> responder) : IRconClient
    {
        public List<string> Commands { get; } = [];
        public Task<IReadOnlyList<string>> ExecuteAsync(string host, int port, string password, string command, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Commands.Add(command);
            return Task.FromResult<IReadOnlyList<string>>(responder(command));
        }
    }

    private sealed class DummyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private (Installation Install, InstanceLaunchProfile Profile) PrepareLab(string name)
    {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        var inst = new Installation(dir, freeSpaceProvider: _ => 50L * 1024 * 1024 * 1024);
        inst.PrepareRoot();
        Directory.CreateDirectory(Path.GetDirectoryName(inst.Executable)!);
        File.WriteAllText(inst.Executable, "cs2-fake");
        var prof = new InstanceLaunchProfile(
            new CatalogInstance("lab-01", "Lab 01", "Lab 01", "de_mirage", "casual", 27115, 10, 64, true, [], false),
            "pw", "");
        return (inst, prof);
    }

    [Fact]
    public async Task Migration_WithoutExplicitChoice_DefaultsToManual_AndPreservesExistingPreferences()
    {
        var (install, prof) = PrepareLab("migration");
        // Seed legacy v1 governance-settings.json with implicit Custom profile and an existing webhook display
        string legacyJson = """
        {
          "SchemaVersion": 1,
          "SelectedProfile": "Custom",
          "ExternalAlerts": {
            "Enabled": true,
            "ChannelType": "DiscordWebhook",
            "MaskedWebhookDisplay": "https://discord.com/api/webhooks/111/****",
            "MinIntervalSeconds": 45
          }
        }
        """;
        await File.WriteAllTextAsync(Path.Combine(install.Root, "governance-settings.json"), legacyJson);

        var autoStore = new AutonomousSettingsStore(install.Root);
        var lifecycle = new InstanceLifecycleManager(() => install);
        using var rec = new AutoRecoveryCoordinator(lifecycle, _ => prof, () => true);
        await using var orch = new MaintenanceOrchestratorService(install.Root, () => install, () => [prof], lifecycle, rec);
        await orch.InitializeAndRecoverAsync();

        using var http = new HttpClient(new DummyHandler());
        var fw = new CS2Servers.Core.Extensions.FrameworkManagerService(http);
        var ws = new SteamWorkshopService(http);
        await using var upd = new CentralUpdateCoordinatorService(install.Root, () => install, () => [prof], lifecycle, orch, fw, ws);
        await upd.InitializeAsync();
        await using var self = new SelfUpdateCoordinatorService(install.Root, install.Root, http);
        await self.InitializeAsync();
        var notif = new NotificationCenterService(install.Root);
        await notif.InitializeAsync();

        var gov = new GovernanceManagerService(install.Root, autoStore, orch, upd, self, new BackupMetadataStore(install.Root), notif, () => install.Root);
        await gov.InitializeAsync();

        var settings = gov.GetCurrentSettings();
        Assert.Equal(AutonomousOperationProfile.Manual, settings.SelectedProfile);
        Assert.False(settings.HasExplicitProfileChoice);
        Assert.True(settings.ExternalAlerts.Enabled);
        Assert.Equal("https://discord.com/api/webhooks/111/****", settings.ExternalAlerts.MaskedWebhookDisplay);
        Assert.Equal(45, settings.ExternalAlerts.MinIntervalSeconds);
        // Never enable automatic updates by inference on migration
        Assert.DoesNotContain(upd.GetSnapshot().BaseSettings.Values, b => b.AutomaticUpdatesEnabled);
    }

    [Fact]
    public async Task ProfilePreview_ReturnsClearAutoAndManualSummaries_ForAllThreeProfiles()
    {
        var (install, prof) = PrepareLab("preview-summaries");
        var autoStore = new AutonomousSettingsStore(install.Root);
        var lifecycle = new InstanceLifecycleManager(() => install);
        using var rec = new AutoRecoveryCoordinator(lifecycle, _ => prof, () => true);
        await using var orch = new MaintenanceOrchestratorService(install.Root, () => install, () => [prof], lifecycle, rec);
        await orch.InitializeAndRecoverAsync();
        using var http = new HttpClient(new DummyHandler());
        var fw = new CS2Servers.Core.Extensions.FrameworkManagerService(http);
        var ws = new SteamWorkshopService(http);
        await using var upd = new CentralUpdateCoordinatorService(install.Root, () => install, () => [prof], lifecycle, orch, fw, ws);
        await upd.InitializeAsync();
        await using var self = new SelfUpdateCoordinatorService(install.Root, install.Root, http);
        await self.InitializeAsync();
        var notif = new NotificationCenterService(install.Root);
        await notif.InitializeAsync();

        var gov = new GovernanceManagerService(install.Root, autoStore, orch, upd, self, new BackupMetadataStore(install.Root), notif, () => install.Root);
        await gov.InitializeAsync();

        foreach (var target in new[] { AutonomousOperationProfile.Manual, AutonomousOperationProfile.Assisted, AutonomousOperationProfile.ConservativeAutonomous })
        {
            var prev = await gov.PreviewProfileAsync(target);
            Assert.NotNull(prev.AutomaticActionsSummary);
            Assert.NotEmpty(prev.AutomaticActionsSummary!);
            Assert.NotNull(prev.ManualActionsSummary);
            Assert.NotEmpty(prev.ManualActionsSummary!);
        }

        // Apply Automatic (ConservativeAutonomous) -> Manager SelfUpdate remains blocked in CheckAndNotify without authenticated channel
        await gov.ApplyProfileAsync(new ApplyAutonomousProfileRequest(AutonomousOperationProfile.ConservativeAutonomous, Confirmed: true));
        Assert.Equal(SelfUpdatePolicy.CheckAndNotify, self.GetStatusSnapshot().Policy);
        Assert.True(gov.GetCurrentSettings().HasExplicitProfileChoice);
    }

    [Fact]
    public async Task ConnectedPlayersPolicies_WarnAndDefer_ExecuteOnSchedule_AndPerInstanceOverride()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 20, 3, 30, 0, TimeSpan.Zero));
        var (install, prof) = PrepareLab("players-policies");

        var rcon = new ScriptedRconClient(cmd =>
        {
            if (cmd.StartsWith("status", StringComparison.OrdinalIgnoreCase))
            {
                return
                [
                    "hostname: Lab 01",
                    "version : 1.40",
                    "udp/ip  : 127.0.0.1:27115",
                    "map     : de_mirage",
                    "# userid name uniqueid connected ping loss state rate adr",
                    "# 2 1 \"Alice\" [U:1:123456] 05:10 24 0 active 786432 127.0.0.1:27005",
                    "end"
                ];
            }
            return ["ok"];
        });

        var launcher = new FakeLauncher();
        var lifecycle = new InstanceLifecycleManager(() => install, launcher, new FakePortProbe(), rconClient: rcon);
        await lifecycle.StartAsync(prof);
        launcher.LastProcess!.EmitReady();

        using var rec = new AutoRecoveryCoordinator(lifecycle, _ => prof, () => true, timeProvider: clock);
        var rconSvc = new RconService(() => install, lifecycle, rcon, resolveServerPassword: _ => "pw", clock: () => clock.GetUtcNow());
        var decisionStore = new OperationDecisionStore(install.Root);

        // 1. WarnAndDefer: warns connected players via RCON and defers operation
        await using var orchWarn = new MaintenanceOrchestratorService(
            install.Root, () => install, () => [prof], lifecycle, rec, rconSvc,
            timeProvider: clock,
            getOperationProfile: () => AutonomousOperationProfile.ConservativeAutonomous,
            recordDecisionAsync: (r, ct) => decisionStore.RecordAsync(r, ct));
        await orchWarn.InitializeAndRecoverAsync();
        await orchWarn.UpdatePolicyAsync(new MaintenancePolicy(
            OnlyWhenNoHumanPlayers: true,
            WindowStartLocal: new TimeOnly(3, 0),
            WindowEndLocal: new TimeOnly(5, 0),
            TimeZoneId: TimeZoneInfo.Utc.Id,
            ConnectedPlayersPolicy: ConnectedPlayersMaintenancePolicy.WarnAndDefer));

        int executedCount = 0;
        orchWarn.RegisterHandler(MaintenanceOperationKind.Cs2BaseUpdate, (_, _, _) =>
        {
            executedCount++;
            return Task.FromResult(new MaintenanceHandlerResult(true, "CS2 atualizado"));
        });

        var op1 = await orchWarn.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.Cs2BaseUpdate, MaintenanceOperationOrigin.Automatic, "CS2 Patch", install.BaseDirectory, ["lab-01"]));
        await orchWarn.ProcessPendingAsync();

        var afterWarn = orchWarn.GetSnapshot().Queue.First(q => q.Id == op1.Id);
        Assert.Equal(MaintenanceOperationState.Deferred, afterWarn.State);
        Assert.Contains("avisados", afterWarn.DeferReason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(rcon.Commands, c => c.StartsWith("say ", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, executedCount);

        // 2. ExecuteOnSchedule: inside window -> warns players and proceeds!
        await orchWarn.UpdatePolicyAsync(new MaintenancePolicy(
            OnlyWhenNoHumanPlayers: true,
            WindowStartLocal: new TimeOnly(3, 0),
            WindowEndLocal: new TimeOnly(5, 0),
            TimeZoneId: TimeZoneInfo.Utc.Id,
            ConnectedPlayersPolicy: ConnectedPlayersMaintenancePolicy.ExecuteOnSchedule,
            WarningScheduleSeconds: [60, 30]));
        await orchWarn.RetryOperationAsync(op1.Id);
        await orchWarn.ProcessPendingAsync();
        Assert.Equal(1, executedCount);

        // 3. Per-instance override: global is ExecuteOnSchedule, lab-01 overrides to BlockAlways -> blocked!
        await using var orchOv = new MaintenanceOrchestratorService(
            Path.Combine(install.Root, "ov"), () => install, () => [prof], lifecycle, rec, rconSvc,
            timeProvider: clock,
            getOperationProfile: () => AutonomousOperationProfile.ConservativeAutonomous,
            getInstancePolicy: id => id == "lab-01" ? new InstanceOperationPolicyDto("lab-01", ConnectedPlayersPolicyOverride: ConnectedPlayersMaintenancePolicy.BlockAlways) : null);
        await orchOv.InitializeAndRecoverAsync();
        await orchOv.UpdatePolicyAsync(new MaintenancePolicy(
            WindowStartLocal: new TimeOnly(3, 0), WindowEndLocal: new TimeOnly(5, 0), TimeZoneId: TimeZoneInfo.Utc.Id,
            ConnectedPlayersPolicy: ConnectedPlayersMaintenancePolicy.ExecuteOnSchedule));
        int ovExec = 0;
        orchOv.RegisterHandler(MaintenanceOperationKind.PluginUpdate, (_, _, _) => { ovExec++; return Task.FromResult(new MaintenanceHandlerResult(true, "OK")); });
        var op2 = await orchOv.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Automatic, "Plugin Patch", install.BaseDirectory, ["lab-01"]));
        await orchOv.ProcessPendingAsync();
        Assert.Equal(0, ovExec);
        Assert.Equal(MaintenanceOperationState.Deferred, orchOv.GetSnapshot().Queue.First(q => q.Id == op2.Id).State);

        // 4. Unified history contains decision records with action, instance, reason, start/end & outcome
        var hist = new UnifiedHistoryService(install.Root, () => install.Root);
        var histRes = await hist.QueryAsync(new UnifiedHistoryQueryRequest(PageSize: 50));
        Assert.Contains(histRes.Items, i => i.SourceStore == "operation-decisions.json" && i.InstanceId == "lab-01" && i.StartedAtUtc.HasValue && i.CompletedAtUtc.HasValue);

        await lifecycle.StopAsync("lab-01");
    }

    [Fact]
    public async Task PauseAndResume_DefersAutomatic_AllowsManual_AndBoundsRetryBackoff()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.Zero));
        var (install, prof) = PrepareLab("pause-backoff");
        var lifecycle = new InstanceLifecycleManager(() => install);
        using var rec = new AutoRecoveryCoordinator(lifecycle, _ => prof, () => true, timeProvider: clock);
        var decisionStore = new OperationDecisionStore(install.Root);

        bool paused = true;
        await using var orch = new MaintenanceOrchestratorService(
            install.Root, () => install, () => [prof], lifecycle, rec,
            timeProvider: clock,
            isAutomationPaused: () => paused,
            getOperationProfile: () => AutonomousOperationProfile.ConservativeAutonomous,
            recordDecisionAsync: (r, ct) => decisionStore.RecordAsync(r, ct));
        await orch.InitializeAndRecoverAsync();
        await orch.UpdatePolicyAsync(new MaintenancePolicy(MaxAttempts: 3, BaseBackoffMinutes: 5, MaxBackoffMinutes: 60));

        int autoCalls = 0, manualCalls = 0;
        orch.RegisterHandler(MaintenanceOperationKind.Cs2BaseUpdate, (_, _, _) =>
        {
            autoCalls++;
            return Task.FromResult(new MaintenanceHandlerResult(false, "Download SteamCMD falhou"));
        });
        orch.RegisterHandler(MaintenanceOperationKind.Cs2IntegrityCheck, (_, _, _) =>
        {
            manualCalls++;
            return Task.FromResult(new MaintenanceHandlerResult(true, "Integridade OK"));
        });

        var autoOp = await orch.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.Cs2BaseUpdate, MaintenanceOperationOrigin.Automatic, "Auto Download", install.BaseDirectory, ["lab-01"]));
        var manualOp = await orch.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.Cs2IntegrityCheck, MaintenanceOperationOrigin.Manual, "Check Manual", install.BaseDirectory, ["lab-01"]));

        // While paused: automatic deferred, manual runs through same queue!
        await orch.ProcessPendingAsync();
        Assert.Equal(0, autoCalls);
        Assert.Equal(1, manualCalls);
        Assert.Contains("pausadas", orch.GetSnapshot().Queue.First(q => q.Id == autoOp.Id).DeferReason, StringComparison.OrdinalIgnoreCase);

        // Resume: automatic attempts run with bounded increasing backoff (5m -> 10m -> stopped at 3 attempts)
        paused = false;
        await orch.ProcessPendingAsync();
        var f1 = orch.GetSnapshot().Queue.First(q => q.Id == autoOp.Id);
        Assert.Equal(1, f1.AttemptCount);
        Assert.Equal(TimeSpan.FromMinutes(5), f1.NextAttemptUtc!.Value - clock.GetUtcNow());

        clock.Advance(TimeSpan.FromMinutes(6));
        await orch.ProcessPendingAsync();
        var f2 = orch.GetSnapshot().Queue.First(q => q.Id == autoOp.Id);
        Assert.Equal(2, f2.AttemptCount);
        Assert.Equal(TimeSpan.FromMinutes(10), f2.NextAttemptUtc!.Value - clock.GetUtcNow());

        clock.Advance(TimeSpan.FromMinutes(11));
        await orch.ProcessPendingAsync();
        var f3 = orch.GetSnapshot().Queue.First(q => q.Id == autoOp.Id);
        Assert.Equal(3, f3.AttemptCount);
        Assert.Null(f3.NextAttemptUtc); // bounded! no further auto retry

        // No more automatic retries even after advancing time
        clock.Advance(TimeSpan.FromHours(5));
        await orch.ProcessPendingAsync();
        Assert.Equal(3, autoCalls);

        // Manual intervention cancels cleanly
        await orch.CancelOperationAsync(autoOp.Id);
        Assert.DoesNotContain(orch.GetSnapshot().Queue, q => q.Id == autoOp.Id);
    }

    [Fact]
    public async Task InterruptedOperationRecovery_PreparingResets_ApplyingBlocksUntilManualResolution()
    {
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var (install, prof) = PrepareLab("interrupted-recovery");
        var lifecycle = new InstanceLifecycleManager(() => install);
        using var rec = new AutoRecoveryCoordinator(lifecycle, _ => prof, () => true, timeProvider: clock);
        var qStore = new MaintenanceQueueStore();

        var normBase = BasePathNormalizer.TryNormalize(install.BaseDirectory, out var nb, out _) ? nb! : throw new InvalidOperationException();
        var doc = new MaintenanceStoreDocument(
            MaintenanceQueueStore.CurrentSchemaVersion,
            new MaintenancePolicy(),
            [
                new MaintenanceOperationRecord("op-prep", "k1", MaintenanceOperationKind.PluginUpdate, MaintenanceOperationOrigin.Automatic,
                    "Plugin prep", normBase.CanonicalKey, normBase.PhysicalPath, ["lab-01"], MaintenancePriority.ScheduledUpdate,
                    MaintenanceOperationState.Preparing, [], clock.GetUtcNow(), clock.GetUtcNow(), null, 0, 3, null,
                    new MaintenanceProgressInfo("A preparar", 10, null), null, null, null, null, null, null, null, null, true),
                new MaintenanceOperationRecord("op-apply", "k2", MaintenanceOperationKind.Cs2BaseUpdate, MaintenanceOperationOrigin.Automatic,
                    "CS2 apply", normBase.CanonicalKey, normBase.PhysicalPath, ["lab-01"], MaintenancePriority.ScheduledUpdate,
                    MaintenanceOperationState.Applying, [], clock.GetUtcNow(), clock.GetUtcNow(), null, 0, 3, null,
                    new MaintenanceProgressInfo("A aplicar", 55, null), null, null, null, null, null, null, null, null, true)
            ],
            [],
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        await qStore.SaveAsync(install.Root, doc);

        await using var orch = new MaintenanceOrchestratorService(install.Root, () => install, () => [prof], lifecycle, rec, store: qStore, timeProvider: clock);
        await orch.InitializeAndRecoverAsync();

        var snap = orch.GetSnapshot();
        Assert.Equal(MaintenanceOperationState.Pending, snap.Queue.First(q => q.Id == "op-prep").State);
        Assert.Equal(MaintenanceOperationState.RecoveryRequired, snap.Queue.First(q => q.Id == "op-apply").State);
        Assert.True(orch.IsBaseLockedForIncompatible(install.BaseDirectory, MaintenanceOperationKind.InstanceStart));

        await orch.ResolveRecoveryRequiredAsync("op-apply", "Verificado manualmente");
        Assert.False(orch.IsBaseLockedForIncompatible(install.BaseDirectory, MaintenanceOperationKind.InstanceStart));
    }
}
