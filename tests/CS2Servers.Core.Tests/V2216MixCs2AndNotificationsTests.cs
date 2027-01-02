using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Integrations;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Operations;
using Xunit;

namespace CS2Servers.Core.Tests;

public sealed class V2216MixCs2AndNotificationsTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "cs2-v2216-" + Guid.NewGuid().ToString("N"));

    public V2216MixCs2AndNotificationsTests() => Directory.CreateDirectory(tempDir);

    public void Dispose()
    {
        try { Directory.Delete(tempDir, true); }
        catch { }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset now = initialUtc;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now = now.Add(delta);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    // ==================== MIXCS2 NATIVE + MIGRATIONS ====================

    [Fact]
    public async Task Scenario_01_FreshInstall_AutoSeedsPredefinedMixCs2SiteWithoutToken()
    {
        string prof = Path.Combine(tempDir, "fresh");
        Directory.CreateDirectory(prof);

        await using var svc = new SiteIntegrationSyncService(prof, () => []);
        await svc.InitializeAsync(startBackgroundLoop: false);
        var snap = await svc.GetSnapshotAsync();

        var mix = Assert.Single(snap.Sites);
        Assert.Equal(MixCs2Defaults.Name, mix.Name);
        Assert.Equal(MixCs2Defaults.ApiUrl, mix.ApiUrl);
        Assert.Equal(MixCs2Defaults.InstallationId, mix.InstallationId);
        Assert.Equal(60, mix.HeartbeatIntervalSeconds);
        Assert.True(mix.IsBuiltInMixCs2);
        Assert.False(mix.Enabled);
        Assert.False(mix.HasCredential);
    }

    [Fact]
    public async Task Scenario_02_UpgradeFromV2214_MigratesDotrakNameAndPreservesTokenAndMappings()
    {
        string prof = Path.Combine(tempDir, "up2214");
        Directory.CreateDirectory(prof);
        var store = new SiteIntegrationStore(prof);
        await store.SaveAsync(new SiteIntegrationStoreDocument
        {
            Sites =
            [
                new PersistedSiteIntegrationRecord
                {
                    Id = "site-dotrak-custom",
                    Name = "Dotrak",
                    ApiUrl = "https://api.mixcs2.pt/api/integrations/cs2-servers/sync",
                    InstallationId = "node-existente",
                    Enabled = true,
                    LastSequence = 42,
                    Mappings = [new PersistedSiteInstanceState { ManagerInstanceId = "srv-5", SiteServerId = 1177, Enabled = true }]
                }
            ]
        });
        await store.SetCredentialAsync("site-dotrak-custom", "dpapi-preserved-secret");

        await using var svc = new SiteIntegrationSyncService(prof, () => []);
        await svc.InitializeAsync(startBackgroundLoop: false);
        var snap = await svc.GetSnapshotAsync();

        var mix = Assert.Single(snap.Sites);
        Assert.Equal("site-dotrak-custom", mix.Id);
        Assert.Equal("MixCS2.pt", mix.Name);
        Assert.True(mix.IsBuiltInMixCs2);
        Assert.True(mix.HasCredential);
        Assert.Equal("node-existente", mix.InstallationId);
        Assert.Equal(42, mix.LastSequence);
        Assert.Equal(1177, Assert.Single(mix.Mappings).SiteServerId);
        Assert.Equal("dpapi-preserved-secret", await store.GetCredentialAsync(mix.Id));
    }

    [Fact]
    public async Task Scenario_03_To_05_UpgradeFromV2215_BacksUpCleansRetake_NotifiesRunningInstance_Idempotent()
    {
        string prof = Path.Combine(tempDir, "up2215");
        Directory.CreateDirectory(prof);
        string legacyJson = """
        {
          "SchemaVersion": 1,
          "Configs": [{ "InstanceId": "srv-a", "Enabled": true }],
          "States": [{ "InstanceId": "srv-a", "CurrentProfile": "Retake" }]
        }
        """;
        await File.WriteAllTextAsync(Path.Combine(prof, LegacyRetakeCleanupService.LegacyFileName), legacyJson);
        await File.WriteAllTextAsync(Path.Combine(prof, "instances.json"), "{\"instances\":[{\"id\":\"srv-a\",\"game_mode\":\"casual\"}]}");

        var notif = new NotificationCenterService(prof);
        await notif.InitializeAsync();

        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "srv-a" };
        var r1 = await LegacyRetakeCleanupService.RunIfNeededAsync(prof, running, notif);
        Assert.True(r1.Migrated);
        Assert.NotNull(r1.BackupDirectory);
        Assert.True(File.Exists(Path.Combine(r1.BackupDirectory!, LegacyRetakeCleanupService.LegacyFileName)));
        Assert.False(File.Exists(Path.Combine(prof, LegacyRetakeCleanupService.LegacyFileName)));
        Assert.Contains("srv-a", r1.InstancesPendingRestoreOnNextRestart);
        Assert.Contains("casual", await File.ReadAllTextAsync(Path.Combine(prof, "instances.json")));

        var q = notif.Query(new NotificationQueryRequest());
        Assert.Contains(q.Items, n => n.DeduplicationKey == "legacy-retake-restore:srv-a" && n.ResolutionState == AlertResolutionState.Active);

        // Idempotent second run
        var r2 = await LegacyRetakeCleanupService.RunIfNeededAsync(prof, running, notif);
        Assert.False(r2.Migrated);
    }

    [Fact]
    public async Task Scenario_06_To_09_PrivateProvisioning_ImportsDpapiAndDeletesFile()
    {
        string prof = Path.Combine(tempDir, "prov");
        Directory.CreateDirectory(prof);
        string provFile = Path.Combine(tempDir, "mixcs2-provision.json");
        await File.WriteAllTextAsync(provFile, JsonSerializer.Serialize(new
        {
            token = "one-shot-secret-xyz",
            installation_id = "pc-gaming-01",
            delete_after_import = true
        }));

        var store = new SiteIntegrationStore(prof);
        var res = await SiteCredentialProvisioningService.TryProvisionAsync(store, MixCs2Defaults.SiteId, [provFile]);
        Assert.True(res.Provisioned);
        Assert.Equal("pc-gaming-01", res.InstallationId);
        Assert.Equal("one-shot-secret-xyz", await store.GetCredentialAsync(MixCs2Defaults.SiteId));
        Assert.False(File.Exists(provFile));
    }

    [Theory]
    [InlineData("SERVER_ARCHIVED", "arquivado no MixCS2.pt", true)]
    [InlineData("SERVER_DISASSOCIATED", "não está associado a um servidor ativo", false)]
    [InlineData("UNKNOWN_SERVER_ID", "não existe no MixCS2.pt", false)]
    [InlineData("INVALID_SERVER_ID", "quatro dígitos", false)]
    [InlineData("ENDPOINT_CONFLICT", "já estão associados a outro servidor", false)]
    [InlineData("SERVER_NOT_AUTOMATIC", "não está configurado para sincronização automática", false)]
    [InlineData("INVALID_TOKEN", "autenticar a integração", false)]
    [InlineData("INVALID_INSTALLATION_ID", "identificação desta instalação", false)]
    [InlineData("SERVER_NOT_AUTHORIZED", "não possui autorização", false)]
    [InlineData("STALE_STATE", "recuperar um estado anterior", false)]
    public void Scenario_14_ErrorCatalog_MapsSpecificFriendlyMessages(string code, string expectedFragment, bool expectsDevPanel)
    {
        var err = SiteIntegrationErrorCatalog.Resolve(code);
        Assert.Equal(code, err.Code);
        Assert.Contains(expectedFragment, err.UserMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(expectsDevPanel, err.ShowDevPanelAction);
    }

    [Fact]
    public async Task Scenario_10_To_17_NeverCallsReservations_HandlesArchived_UrlChangeGuard_AndTwoIndependentPcs()
    {
        string pc1 = Path.Combine(tempDir, "pc1");
        string pc2 = Path.Combine(tempDir, "pc2");
        Directory.CreateDirectory(pc1);
        Directory.CreateDirectory(pc2);

        var requestedPaths = new List<string>();
        bool returnArchived = true;
        bool rejectCandidateToken = true;

        var handler = new StubHttpHandler((req, _) =>
        {
            lock (requestedPaths) requestedPaths.Add(req.RequestUri!.AbsolutePath);

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/health"))
            {
                if (req.Headers.Authorization?.Parameter == "bad-token" && rejectCandidateToken)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true}", Encoding.UTF8, "application/json") });
            }

            if (returnArchived && req.RequestUri!.AbsolutePath.EndsWith("/sync"))
            {
                string body = JsonSerializer.Serialize(new
                {
                    success = false,
                    applied_count = 0,
                    stale_count = 0,
                    rejected_count = 1,
                    results = new[] { new { site_server_id = 1177, accepted = false, status = "SERVER_ARCHIVED", message = "Archived" } }
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }

            string okBody = JsonSerializer.Serialize(new
            {
                success = true,
                applied_count = 1,
                stale_count = 0,
                rejected_count = 0,
                results = new[] { new { site_server_id = 7633, accepted = true, status = "APPLIED", accepted_sequence = 1 } }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(okBody, Encoding.UTF8, "application/json") });
        });

        await using var s1 = new SiteIntegrationSyncService(pc1, () =>
            [new SiteIntegrationInstanceInput("srv-5", "Servidor #5", 27016, InstanceLifecycleState.Ready, 0, 12, "de_mirage")],
            httpHandler: handler,
            ipDiscovery: new PublicIpDiscoveryService(publicIpLoader: _ => Task.FromResult<string?>("198.51.100.50")));

        await using var s2 = new SiteIntegrationSyncService(pc2, () =>
            [new SiteIntegrationInstanceInput("srv-main", "Meu Servidor CS2", 27015, InstanceLifecycleState.Ready, 2, 12, "de_dust2")],
            httpHandler: handler,
            ipDiscovery: new PublicIpDiscoveryService(publicIpLoader: _ => Task.FromResult<string?>("198.51.100.50")));

        await s1.InitializeAsync(false);
        await s2.InitializeAsync(false);

        await s1.SaveSiteAsync(new SaveSiteIntegrationRequest(MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, "pc-1", "tok-pc1", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60, [new SiteInstanceMappingInput("srv-5", 1177, true)]));
        await s2.SaveSiteAsync(new SaveSiteIntegrationRequest(MixCs2Defaults.SiteId, MixCs2Defaults.Name, MixCs2Defaults.ApiUrl, "pc-2", "tok-pc2", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60, [new SiteInstanceMappingInput("srv-main", 7633, true)]));

        // PC1 receives SERVER_ARCHIVED with friendly message (NOT generic HTTP 409)
        var r1 = await s1.SyncNowAsync(MixCs2Defaults.SiteId);
        Assert.False(r1.Succeeded);
        Assert.Contains("arquivado no MixCS2.pt", r1.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HTTP 409", r1.Message, StringComparison.OrdinalIgnoreCase);

        // URL change without new credential is blocked for security
        var badUrlChange = await s1.SaveSiteAsync(new SaveSiteIntegrationRequest(MixCs2Defaults.SiteId, MixCs2Defaults.Name, "https://other.example.com/api/integrations/cs2-servers", "pc-1", null, true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60, [new SiteInstanceMappingInput("srv-5", 1177, true)]));
        Assert.False(badUrlChange.Succeeded);

        // Candidate token validation failure preserves previous DPAPI credential
        var badCred = await s1.ValidateAndUpdateCredentialAsync(new ValidateAndUpdateCredentialRequest(MixCs2Defaults.SiteId, MixCs2Defaults.ApiUrl, "pc-1", "bad-token"));
        Assert.False(badCred.Succeeded);
        Assert.Equal("tok-pc1", await new SiteIntegrationStore(pc1).GetCredentialAsync(MixCs2Defaults.SiteId));

        // PC2 shares the same public IP on a different port and succeeds independently
        returnArchived = false;
        var r2 = await s2.SyncNowAsync(MixCs2Defaults.SiteId);
        Assert.True(r2.Succeeded, r2.Message);

        // Verify ZERO /reservations calls ever occurred
        lock (requestedPaths)
            Assert.DoesNotContain(requestedPaths, p => p.Contains("reservation", StringComparison.OrdinalIgnoreCase));
    }

    // ==================== NOTIFICATIONS DEDUPLICATION & MIGRATION ====================

    [Fact]
    public async Task Scenario_21_To_26_Deduplicates203Occurrences_SeparatesInstances_PreservesRead_AutoResolves()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2027, 1, 2, 19, 0, 0, TimeSpan.Zero));
        string prof = Path.Combine(tempDir, "notif-dedup");
        Directory.CreateDirectory(prof);

        var svc = new NotificationCenterService(prof, clock);
        await svc.InitializeAsync();

        int externalPopups = 0;
        svc.SetExternalAlertHook(_ => { externalPopups++; return Task.CompletedTask; });

        // 21: 203 identical SERVER_ARCHIVED errors across > 3 hours => 1 notification, count 203, bell count 1, 1 popup!
        for (int i = 0; i < 203; i++)
        {
            await svc.RecordOrUpdateAsync(
                "Servidor arquivado no MixCS2.pt",
                "Este servidor está arquivado no MixCS2.pt. Desarquiva-o no Painel DEV para voltar a sincronizar.",
                NotificationSource.Integrations,
                NotificationCategory.Error,
                "site-sync:site-mixcs2:srv-main:SERVER_ARCHIVED",
                isResolvableAlert: true,
                instanceOrComponentId: "srv-main",
                targetModule: "Integrations",
                errorCode: "SERVER_ARCHIVED",
                displaySourceName: "Meu Servidor CS2",
                integrationId: "site-mixcs2");
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        var q = svc.Query(new NotificationQueryRequest());
        Assert.Single(q.Items);
        Assert.Equal(203, q.Items[0].OccurrenceCount);
        Assert.Equal(1, q.UnreadCount);
        Assert.Equal(1, q.ActiveProblemsCount);
        Assert.Equal(1, externalPopups);

        // 24: Mark read => bell count drops to 0, problem remains Active, repeat heartbeat keeps IsRead = true!
        Assert.True(await svc.MarkReadAsync(q.Items[0].Id));
        var qAfterRead = svc.Query(new NotificationQueryRequest());
        Assert.Equal(0, qAfterRead.UnreadCount);
        Assert.Equal(1, qAfterRead.ActiveProblemsCount);

        await svc.RecordOrUpdateAsync(
            "Servidor arquivado no MixCS2.pt",
            "Ainda arquivado",
            NotificationSource.Integrations,
            NotificationCategory.Error,
            "site-sync:site-mixcs2:srv-main:SERVER_ARCHIVED",
            isResolvableAlert: true,
            instanceOrComponentId: "srv-main",
            errorCode: "SERVER_ARCHIVED");
        var qAfterHeartbeat = svc.Query(new NotificationQueryRequest());
        Assert.Equal(0, qAfterHeartbeat.UnreadCount);
        Assert.Equal(204, qAfterHeartbeat.Items[0].OccurrenceCount);
        Assert.True(qAfterHeartbeat.Items[0].IsRead);

        // 22: Same error on a DIFFERENT instance creates a SEPARATE notification
        await svc.RecordOrUpdateAsync(
            "Servidor arquivado no MixCS2.pt",
            "Outro servidor arquivado",
            NotificationSource.Integrations,
            NotificationCategory.Error,
            "site-sync:site-mixcs2:srv-5:SERVER_ARCHIVED",
            isResolvableAlert: true,
            instanceOrComponentId: "srv-5",
            errorCode: "SERVER_ARCHIVED");
        var qTwo = svc.Query(new NotificationQueryRequest());
        Assert.Equal(2, qTwo.Items.Count);
        Assert.Equal(1, qTwo.UnreadCount); // only srv-5 is unread
        Assert.Equal(2, qTwo.ActiveProblemsCount);

        // 23: Auto-resolution marks Resolved and removes from Active problems
        string originalSrvMainId = q.Items[0].Id;
        Assert.True(await svc.ResolveByKeyAsync("site-sync:site-mixcs2:srv-main:SERVER_ARCHIVED", "Desarquivado"));
        var qResolved = svc.Query(new NotificationQueryRequest(StatusFilter: "Resolved"));
        Assert.Single(qResolved.Items);
        Assert.Equal(AlertResolutionState.Resolved, qResolved.Items[0].ResolutionState);
        Assert.Equal(1, qResolved.ActiveProblemsCount);

        // Recurrence after resolution MUST generate a brand-new Active, unread notification
        clock.Advance(TimeSpan.FromMinutes(5));
        var recurrence = await svc.RecordOrUpdateAsync(
            "Servidor arquivado no MixCS2.pt",
            "Servidor voltou a ficar arquivado após resolução.",
            NotificationSource.Integrations,
            NotificationCategory.Error,
            "site-sync:site-mixcs2:srv-main:SERVER_ARCHIVED",
            isResolvableAlert: true,
            instanceOrComponentId: "srv-main",
            targetModule: "Integrations",
            errorCode: "SERVER_ARCHIVED",
            displaySourceName: "Meu Servidor CS2",
            integrationId: "site-mixcs2");
        Assert.NotEqual(originalSrvMainId, recurrence.Id);
        Assert.Equal(1, recurrence.OccurrenceCount);
        Assert.False(recurrence.IsRead);
        Assert.Equal(AlertResolutionState.Active, recurrence.ResolutionState);
        Assert.Equal(3, externalPopups); // srv-main initial + srv-5 + srv-main recurrence

        var qAfterRecurrence = svc.Query(new NotificationQueryRequest());
        Assert.Equal(3, qAfterRecurrence.Items.Count);
        Assert.Equal(2, qAfterRecurrence.UnreadCount);
        Assert.Equal(2, qAfterRecurrence.ActiveProblemsCount);

        // ClearResolved removes only resolved items
        Assert.Equal(1, await svc.ClearResolvedAsync());
        Assert.Equal(2, svc.Query(new NotificationQueryRequest()).Items.Count);
    }

    [Fact]
    public async Task Scenario_25_LegacyNotificationConsolidation_IsIdempotentAndCreatesBackup()
    {
        string prof = Path.Combine(tempDir, "notif-legacy");
        Directory.CreateDirectory(prof);

        var t0 = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero);
        var legacyItems = Enumerable.Range(0, 15).Select(i => new NotificationItemDto(
            $"old-{i}",
            "Falha na sincronização",
            "SERVER_ARCHIVED",
            NotificationSource.Worker,
            NotificationCategory.Error,
            "site-sync-mixcs2",
            t0.AddMinutes(i),
            t0.AddMinutes(i),
            1,
            "srv-main",
            $"c-{i}",
            IsRead: false,
            IsArchived: false,
            AlertResolutionState.Active,
            null,
            "Integrations")).ToArray();

        string legacyDoc = JsonSerializer.Serialize(new NotificationStoreDocument(1, new NotificationRetentionSettingsDto(), legacyItems));
        await File.WriteAllTextAsync(Path.Combine(prof, "notifications.json"), legacyDoc);

        var svc = new NotificationCenterService(prof);
        await svc.InitializeAsync();
        Assert.True(File.Exists(Path.Combine(prof, NotificationCenterService.LegacyBackupFileName)));
        var consolidated = svc.Query(new NotificationQueryRequest());
        Assert.Single(consolidated.Items);
        Assert.Equal(15, consolidated.Items[0].OccurrenceCount);
        Assert.Equal(1, consolidated.UnreadCount);

        // Reload again => idempotent (count remains 15)
        var svc2 = new NotificationCenterService(prof);
        await svc2.InitializeAsync();
        var afterReload = svc2.Query(new NotificationQueryRequest());
        Assert.Single(afterReload.Items);
        Assert.Equal(15, afterReload.Items[0].OccurrenceCount);
    }
}
