using System.Text.Json;
using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Operations;
using CS2Servers.Core.SelfUpdate;

namespace CS2Servers.Core.Tests;

public sealed class Stage167ANotificationsAndHistoryTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage167a-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    [Fact]
    public async Task NotificationCenter_DeduplicatesActiveAlerts_SeparatesReadFromResolved_AndProtectsCriticalsUnderRetention()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));
        var svc = new NotificationCenterService(root, clock);
        await svc.InitializeAsync();

        // Repeated identical active failure must deduplicate & increment OccurrenceCount instead of flooding
        var a1 = await svc.RecordOrUpdateAsync(
            "Falha no servidor Lab 01",
            "Porta ocupada +rcon_password \"SecretPass!\" Bearer abc.def.ghi",
            NotificationSource.Cs2Server,
            NotificationCategory.Critical,
            "server-fail:lab-01",
            isResolvableAlert: true,
            instanceOrComponentId: "lab-01",
            correlationId: "corr-1");
        clock.Advance(TimeSpan.FromMinutes(2));
        var a2 = await svc.RecordOrUpdateAsync(
            "Falha no servidor Lab 01",
            "Porta ocupada ainda ativa",
            NotificationSource.Cs2Server,
            NotificationCategory.Critical,
            "server-fail:lab-01",
            isResolvableAlert: true,
            instanceOrComponentId: "lab-01",
            correlationId: "corr-2");

        Assert.Equal(a1.Id, a2.Id);
        Assert.Equal(2, a2.OccurrenceCount);
        Assert.True(a2.LastOccurrenceUtc > a2.FirstOccurrenceUtc);
        Assert.DoesNotContain("SecretPass!", a1.Description);
        Assert.DoesNotContain("abc.def.ghi", a1.Description);

        // Marking read MUST NOT resolve an active alert
        Assert.True(await svc.MarkReadAsync(a1.Id));
        var afterRead = svc.Query(new NotificationQueryRequest());
        Assert.Equal(0, afterRead.UnreadCount);
        Assert.Equal(1, afterRead.ActiveCriticalCount);
        Assert.Equal(AlertResolutionState.Active, afterRead.Items[0].ResolutionState);
        Assert.True(afterRead.Items[0].IsRead);

        // Retention limit = 50: insert 65 resolved/info items, verify active critical survives intact
        await svc.SaveRetentionSettingsAsync(new NotificationRetentionSettingsDto(MaxRetainedNotifications: 50, RetentionDays: 30));
        for (int i = 0; i < 65; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(10));
            await svc.RecordOrUpdateAsync(
                $"Evento informativo #{i}",
                $"Detalhe {i}",
                NotificationSource.Worker,
                NotificationCategory.Info,
                $"info-unique-{i}");
        }

        var reloaded = new NotificationCenterService(root, clock);
        await reloaded.InitializeAsync();
        var q = reloaded.Query(new NotificationQueryRequest(IncludeArchived: true, PageSize: 200));
        Assert.True(q.TotalCount <= 50);
        Assert.Contains(q.Items, x => x.Id == a1.Id && x.ResolutionState == AlertResolutionState.Active);

        // Explicit resolution updates state to Resolved independently of IsRead
        Assert.True(await reloaded.ResolveByKeyAsync("server-fail:lab-01", "Servidor reiniciado"));
        var postResolve = reloaded.Query(new NotificationQueryRequest());
        Assert.Equal(0, postResolve.ActiveCriticalCount);
        var resolvedAlert = postResolve.Items.First(x => x.Id == a1.Id);
        Assert.Equal(AlertResolutionState.Resolved, resolvedAlert.ResolutionState);
        Assert.NotNull(resolvedAlert.ResolvedAtUtc);
    }

    [Fact]
    public async Task UnifiedHistoryService_ProjectsMultipleStores_Paginates_AndScrubsSensitiveExports()
    {
        Directory.CreateDirectory(root);
        string installRoot = Path.Combine(root, "base");
        Directory.CreateDirectory(installRoot);

        // 1. Automation store
        var autoStore = new AutomationStore(root);
        await autoStore.SaveAsync(new AutomationStoreDocument(
            1,
            [],
            [],
            [
                new AutomationHistoryEntry("a1", "task-1", "Reinício Noturno", AutomationKind.ServerRestart, "lab-01",
                    DateTimeOffset.UtcNow.AddHours(-3), DateTimeOffset.UtcNow.AddHours(-3).AddSeconds(4),
                    AutomationExecutionStatus.Succeeded, "Reiniciado rcon_password=TopSecretRcon123")
            ]));

        // 2. Maintenance store
        var maintStore = new MaintenanceQueueStore();
        await maintStore.SaveAsync(root, new MaintenanceStoreDocument(
            1,
            new MaintenancePolicy(),
            [],
            [
                new MaintenanceOperationRecord(
                    "m1", "k-m1", MaintenanceOperationKind.Cs2BaseUpdate, MaintenanceOperationOrigin.Automatic,
                    "Atualização Base CS2", "c:/lab", "C:\\Lab", ["lab-01"],
                    MaintenancePriority.ScheduledUpdate, MaintenanceOperationState.Completed,
                    [], DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow.AddHours(-2).AddMinutes(1),
                    1, 5, null, new MaintenanceProgressInfo("Concluída", 100, null),
                    "CS2 atualizado com token ghp_1234567890abcdefghij", null, null, null, null, null, null, null, false)
            ],
            new Dictionary<string, string>()));

        // 3. Extension history store
        var extStore = new ExtensionHistoryStore();
        await extStore.AppendAsync(installRoot, new ExtensionHistoryEntry(
            DateTimeOffset.UtcNow.AddHours(-1), "PluginUpdate", "LabPlugin", "Concluído", "Atualizado v1.1"));

        // 4. Backup history store
        var bkStore = new BackupMetadataStore(root);
        await bkStore.AppendHistoryAsync(new BackupHistoryEntry(
            "bk1", DateTimeOffset.UtcNow.AddMinutes(-45), DateTimeOffset.UtcNow.AddMinutes(-44),
            "Create", "Backup Noturno", "Concluído", 102400, "CS2V2-DPAPI-1.SecretBlobPayloadXYZ"));

        // 5. Self-update settings history
        var suStore = new SelfUpdateSettingsStore(root);
        await suStore.AppendHistoryAsync(new SelfUpdateHistoryEntryDto(
            "2.2.0", "2.1.0", SelfUpdateOperationState.Completed, SignatureStatus.Valid,
            "Webhook https://discord.com/api/webhooks/123456/secretTokenHere atualizado", DateTimeOffset.UtcNow.AddMinutes(-30)));

        // 6. Notification events (Server start + security)
        var notif = new NotificationCenterService(root);
        await notif.InitializeAsync();
        await notif.RecordOrUpdateAsync(
            "Servidor iniciado",
            "lab-02 operacional com -----BEGIN PRIVATE KEY-----abc123-----END PRIVATE KEY-----",
            NotificationSource.Cs2Server,
            NotificationCategory.Success,
            "srv-start-lab-02",
            instanceOrComponentId: "lab-02");

        var historySvc = new UnifiedHistoryService(root, () => installRoot, notif);
        var page1 = await historySvc.QueryAsync(new UnifiedHistoryQueryRequest(Page: 1, PageSize: 3));
        Assert.Equal(6, page1.TotalCount);
        Assert.Equal(2, page1.TotalPages);
        Assert.Equal(3, page1.Items.Count);

        var filtered = await historySvc.QueryAsync(new UnifiedHistoryQueryRequest(Version: "2.2.0"));
        Assert.Single(filtered.Items);
        Assert.Equal("2.1.0", filtered.Items[0].PreviousVersion);
        Assert.Equal("2.2.0", filtered.Items[0].NewVersion);

        var csv = await historySvc.ExportAsync(new HistoryExportRequest("csv"));
        Assert.Equal(6, csv.ExportedCount);
        Assert.DoesNotContain("TopSecretRcon123", csv.Content);
        Assert.DoesNotContain("ghp_1234567890abcdefghij", csv.Content);
        Assert.DoesNotContain("SecretBlobPayloadXYZ", csv.Content);
        Assert.DoesNotContain("secretTokenHere", csv.Content);
        Assert.DoesNotContain("abc123", csv.Content);

        var jsonExport = await historySvc.ExportAsync(new HistoryExportRequest("json"));
        using var doc = JsonDocument.Parse(jsonExport.Content);
        Assert.Equal(6, doc.RootElement.GetArrayLength());
        Assert.DoesNotContain("TopSecretRcon123", jsonExport.Content);
    }

    [Fact]
    public void SystemHealthEvaluator_NeverReportsOperationalWithUnresolvedCriticalAlertsOrCircuitBreaker()
    {
        var now = DateTimeOffset.UtcNow;

        // 1. Worker offline wins
        var offline = SystemHealthEvaluator.Evaluate(true, false, [], [], null, null, 0, now);
        Assert.Equal(SystemHealthState.WorkerUnavailable, offline.State);

        // 2. Unresolved critical alert prevents Operational
        var notifsCrit = new NotificationQueryResponse([], 1, 1, 1, 0, 0, 1, 50, 1);
        var crit = SystemHealthEvaluator.Evaluate(true, true, [], [], null, notifsCrit, 0, now);
        Assert.Equal(SystemHealthState.CriticalFailure, crit.State);

        // 3. Circuit breaker also forces CriticalFailure
        var cb = SystemHealthEvaluator.Evaluate(
            true, true, [],
            [new AutoRecoveryRuntimeState("lab-01", 3, now, null, true, "Bloqueado", now)],
            null, null, 0, now);
        Assert.Equal(SystemHealthState.CriticalFailure, cb.State);

        // 4. Operational only when clean
        var ok = SystemHealthEvaluator.Evaluate(
            true, true,
            [new InstanceRuntimeSnapshot("lab-01", InstanceLifecycleState.Ready, "Online", "OK", Guid.NewGuid(), 1, 1000, now, 27115, 10, true, false, null)],
            [], null, new NotificationQueryResponse([], 0, 0, 0, 0, 0, 1, 50, 1), 0, now);
        Assert.Equal(SystemHealthState.Operational, ok.State);
    }

    private sealed class FakeClock(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset current = initialUtc;
        public void Advance(TimeSpan delta) => current = current.Add(delta);
        public override DateTimeOffset GetUtcNow() => current;
    }
}
