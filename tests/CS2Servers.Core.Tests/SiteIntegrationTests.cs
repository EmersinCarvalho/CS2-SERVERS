using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using CS2Servers.Contracts;
using CS2Servers.Core.Integrations;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Tests;

public sealed class SiteIntegrationTests : IDisposable
{
    private readonly string tempDir = Path.Combine(Path.GetTempPath(), "cs2-site-int-" + Guid.NewGuid().ToString("N"));

    public SiteIntegrationTests() => Directory.CreateDirectory(tempDir);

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

    private static HttpResponseMessage OkSyncJson(int applied = 1, int stale = 0, int rejected = 0, params int[] serverIds)
    {
        var results = serverIds.Select(id => new
        {
            site_server_id = id,
            accepted = true,
            status = "APPLIED",
            message = "Atualizado"
        }).ToArray();

        string json = JsonSerializer.Serialize(new
        {
            success = true,
            contract_version = 1,
            applied_count = applied,
            stale_count = stale,
            rejected_count = rejected,
            results
        });

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    [Theory]
    [InlineData("http://api.dotrak.test/api/integrations/cs2-servers/sync")]
    [InlineData("https://user:pass@api.dotrak.test/api/integrations/cs2-servers/sync")]
    [InlineData("ftp://api.dotrak.test/sync")]
    [InlineData("")]
    public void TryValidateApiUrl_RejectsInsecureOrInvalidUrls(string rawUrl)
    {
        bool ok = SiteIntegrationSyncService.TryValidateApiUrl(rawUrl, out _, out _, out string? error);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("https://api.dotrak.test/api/integrations/cs2-servers", "https://api.dotrak.test/api/integrations/cs2-servers/sync", "https://api.dotrak.test/api/integrations/cs2-servers/health")]
    [InlineData("https://api.dotrak.test/api/integrations/cs2-servers/sync", "https://api.dotrak.test/api/integrations/cs2-servers/sync", "https://api.dotrak.test/api/integrations/cs2-servers/health")]
    [InlineData("https://api.dotrak.test/api/integrations/cs2-servers/health/", "https://api.dotrak.test/api/integrations/cs2-servers/sync", "https://api.dotrak.test/api/integrations/cs2-servers/health")]
    public void TryValidateApiUrl_NormalizesHttpsEndpoints(string rawUrl, string expectedSync, string expectedHealth)
    {
        bool ok = SiteIntegrationSyncService.TryValidateApiUrl(rawUrl, out var syncUri, out var healthUri, out string? error);
        Assert.True(ok, error);
        Assert.Equal(expectedSync, syncUri!.ToString());
        Assert.Equal(expectedHealth, healthUri!.ToString());
    }

    [Theory]
    [InlineData("198.51.100.10", true)]
    [InlineData("203.0.113.42", true)]
    [InlineData("10.0.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("192.168.1.10", false)]
    [InlineData("172.16.5.4", false)]
    [InlineData("not-an-ip", false)]
    public void PublicIpDiscoveryService_ValidatesPublicIPv4(string candidate, bool expected)
    {
        Assert.Equal(expected, PublicIpDiscoveryService.IsPublicIPv4(candidate));
    }

    [Fact]
    public async Task PublicIpDiscoveryService_PreservesLastValidIpOnTransientFailureAndNeverInventsConfirmed()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 15, 0, 0, TimeSpan.Zero));
        string? nextIp = "198.51.100.10";
        var svc = new PublicIpDiscoveryService(
            publicIpLoader: _ => Task.FromResult<string?>(nextIp),
            timeProvider: clock);

        var first = await svc.ResolveAsync(forceRefresh: true);
        Assert.Equal("198.51.100.10", first.CurrentIp);
        Assert.Equal("198.51.100.10", first.LastValidIp);
        Assert.Equal(ExternalReachabilityState.Unverified, first.Reachability);
        Assert.False(first.IsUsingCachedFallback);

        nextIp = null;
        clock.Advance(TimeSpan.FromMinutes(10));
        var afterFailure = await svc.ResolveAsync(forceRefresh: true);
        Assert.Null(afterFailure.CurrentIp);
        Assert.Equal("198.51.100.10", afterFailure.LastValidIp);
        Assert.Equal(ExternalReachabilityState.Unavailable, afterFailure.Reachability);
        Assert.True(afterFailure.IsUsingCachedFallback);
    }

    [Fact]
    public void EvaluateInstanceHealth_DistinguishesProcessReadyIpAndReachability()
    {
        var stopped = SiteIntegrationSyncService.EvaluateInstanceHealth(
            InstanceLifecycleState.Stopped, "198.51.100.10", 27115, ExternalReachabilityState.Confirmed, SitePublishHealthRule.RequireCs2ReadyAndPublicIp);
        Assert.Equal(SitePublishedInstanceStatus.Offline, stopped.PublishedStatus);
        Assert.False(stopped.ProcessStarted);

        var starting = SiteIntegrationSyncService.EvaluateInstanceHealth(
            InstanceLifecycleState.ProcessCreated, "198.51.100.10", 27115, ExternalReachabilityState.Unverified, SitePublishHealthRule.RequireCs2ReadyAndPublicIp);
        Assert.Equal(SitePublishedInstanceStatus.Starting, starting.PublishedStatus);
        Assert.True(starting.ProcessStarted);
        Assert.False(starting.Cs2Ready);

        var readyStandard = SiteIntegrationSyncService.EvaluateInstanceHealth(
            InstanceLifecycleState.Ready, "198.51.100.10", 27115, ExternalReachabilityState.Unverified, SitePublishHealthRule.RequireCs2ReadyAndPublicIp);
        Assert.Equal(SitePublishedInstanceStatus.Online, readyStandard.PublishedStatus);

        var readyNoIp = SiteIntegrationSyncService.EvaluateInstanceHealth(
            InstanceLifecycleState.Ready, null, 27115, ExternalReachabilityState.Unavailable, SitePublishHealthRule.RequireCs2ReadyAndPublicIp);
        Assert.Equal(SitePublishedInstanceStatus.Unconfirmed, readyNoIp.PublishedStatus);

        var readyCgnat = SiteIntegrationSyncService.EvaluateInstanceHealth(
            InstanceLifecycleState.Ready, "198.51.100.10", 27115, ExternalReachabilityState.CgnatLikely, SitePublishHealthRule.RequireCs2ReadyAndPublicIp);
        Assert.Equal(SitePublishedInstanceStatus.Unconfirmed, readyCgnat.PublishedStatus);

        var readyStrictUnverified = SiteIntegrationSyncService.EvaluateInstanceHealth(
            InstanceLifecycleState.Ready, "198.51.100.10", 27115, ExternalReachabilityState.Unverified, SitePublishHealthRule.RequireExternalReachabilityConfirmed);
        Assert.Equal(SitePublishedInstanceStatus.Unconfirmed, readyStrictUnverified.PublishedStatus);

        var readyStrictConfirmed = SiteIntegrationSyncService.EvaluateInstanceHealth(
            InstanceLifecycleState.Ready, "198.51.100.10", 27115, ExternalReachabilityState.Confirmed, SitePublishHealthRule.RequireExternalReachabilityConfirmed);
        Assert.Equal(SitePublishedInstanceStatus.Online, readyStrictConfirmed.PublishedStatus);
    }

    [Fact]
    public async Task StoreAndSanitizer_NeverExposeCredentialInPlaintext()
    {
        const string secret = "dotrak-super-secret-token-987654";
        var handler = new StubHttpHandler((req, _) =>
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent($"rejected token={secret} Bearer {secret}", Encoding.UTF8, "text/plain")
            });
        });

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 15, 0, 0, TimeSpan.Zero));
        await using var svc = new SiteIntegrationSyncService(
            tempDir,
            () => [new SiteIntegrationInstanceInput("lab-01", "Lab 01", 27115, InstanceLifecycleState.Ready, 0, 12, "de_mirage")],
            ipDiscovery: new PublicIpDiscoveryService(_ => Task.FromResult<string?>("198.51.100.10"), timeProvider: clock),
            httpHandler: handler,
            timeProvider: clock,
            debounceDelay: TimeSpan.Zero);

        var save = await svc.SaveSiteAsync(new SaveSiteIntegrationRequest(
            Id: null,
            Name: "Dotrak",
            ApiUrl: "https://api.dotrak.test/api/integrations/cs2-servers",
            InstallationId: "lab-node",
            NewCredential: secret,
            Enabled: true,
            IsPaused: false,
            HealthRule: SitePublishHealthRule.RequireCs2ReadyAndPublicIp,
            HeartbeatIntervalSeconds: 60,
            Mappings: [new SiteInstanceMappingInput("lab-01", 4976, true)]));

        Assert.True(save.Succeeded);
        Assert.NotNull(save.Site);
        Assert.True(save.Site!.HasCredential);

        string secretsRaw = await File.ReadAllTextAsync(Path.Combine(tempDir, SiteIntegrationStore.SecretsFileName));
        string configRaw = await File.ReadAllTextAsync(Path.Combine(tempDir, SiteIntegrationStore.ConfigFileName));
        Assert.DoesNotContain(secret, secretsRaw, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, configRaw, StringComparison.Ordinal);

        string? raisedAlert = null;
        svc.AlertRaised += (_, msg, _) => raisedAlert = msg;

        var testRes = await svc.TestConnectionAsync(save.Site.Id);
        Assert.False(testRes.Succeeded);
        Assert.DoesNotContain(secret, testRes.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(testRes.Site), StringComparison.Ordinal);

        var syncRes = await svc.SyncNowAsync(save.Site.Id);
        Assert.False(syncRes.Succeeded);
        Assert.Equal(SiteConnectionState.AuthError, syncRes.Site!.ConnectionState);
        Assert.NotNull(raisedAlert);
        Assert.DoesNotContain(secret, raisedAlert!, StringComparison.Ordinal);

        string sanitized = SensitiveDataSanitizer.SanitizeText($"site_token={secret} x-cs2-installation-id=abc123");
        Assert.DoesNotContain(secret, sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SyncService_DeduplicatesIncreasesSequenceTestsDryRunAndUsesBoundedBackoff()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 15, 0, 0, TimeSpan.Zero));
        var state = InstanceLifecycleState.Ready;
        string ip = "198.51.100.10";
        var sentRequests = new List<(string Method, string Path, string Body)>();
        bool failNetwork = false;

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            if (failNetwork)
                throw new HttpRequestException("Simulated network outage");

            string body = req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct);
            sentRequests.Add((req.Method.Method, req.RequestUri!.AbsolutePath, body));

            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.EndsWith("/health", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"contract_version\":1}", Encoding.UTF8, "application/json")
                };
            }

            return OkSyncJson(applied: 1, stale: 0, rejected: 0, 4827);
        });

        await using var svc = new SiteIntegrationSyncService(
            tempDir,
            () => [new SiteIntegrationInstanceInput("lab-01", "Lab 01", 27115, state, 1, 12, "de_mirage")],
            ipDiscovery: new PublicIpDiscoveryService(_ => Task.FromResult<string?>(ip), timeProvider: clock),
            httpHandler: handler,
            timeProvider: clock,
            debounceDelay: TimeSpan.Zero);

        var save = await svc.SaveSiteAsync(new SaveSiteIntegrationRequest(
            null, "Dotrak", "https://api.dotrak.test/api/integrations/cs2-servers",
            "node-1", "tok-123456", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [new SiteInstanceMappingInput("lab-01", 4827, true)]));
        string siteId = save.Site!.Id;

        var testOk = await svc.TestConnectionAsync(siteId);
        Assert.True(testOk.Succeeded);
        Assert.Equal(2, sentRequests.Count);
        Assert.Contains("\"dry_run\":true", sentRequests[1].Body, StringComparison.Ordinal);

        // First real push (seq 1)
        var first = await svc.SyncNowAsync(siteId, forceIpRefresh: false);
        Assert.True(first.Succeeded);
        Assert.Equal(1, first.Site!.LastSequence);
        Assert.Contains("\"sequence\":1", sentRequests[^1].Body, StringComparison.Ordinal);

        // Event check with identical payload is deduplicated
        int beforeDedup = sentRequests.Count;
        await svc.RunDueSyncsAsync(forceChangeCheck: true);
        Assert.Equal(beforeDedup, sentRequests.Count);

        // IP change triggers push (seq 2)
        ip = "203.0.113.42";
        clock.Advance(TimeSpan.FromMinutes(6));
        await svc.RunDueSyncsAsync(forceChangeCheck: true, forceIpRefresh: true);
        Assert.Equal(beforeDedup + 1, sentRequests.Count);
        Assert.Contains("203.0.113.42", sentRequests[^1].Body, StringComparison.Ordinal);
        Assert.Contains("\"sequence\":2", sentRequests[^1].Body, StringComparison.Ordinal);

        // Paused integration suppresses automatic pushes
        await svc.SetPausedAsync(siteId, true);
        state = InstanceLifecycleState.Stopped;
        int beforePaused = sentRequests.Count;
        await svc.RunDueSyncsAsync(forceChangeCheck: true);
        Assert.Equal(beforePaused, sentRequests.Count);

        // Resume and verify bounded exponential backoff on network outage
        await svc.SetPausedAsync(siteId, false);
        failNetwork = true;
        int[] expectedDelays = [10, 20, 40, 80, 300];
        foreach (int delay in expectedDelays)
        {
            var res = await svc.SyncNowAsync(siteId, forceIpRefresh: false);
            Assert.False(res.Succeeded);
            Assert.Equal(clock.GetUtcNow().AddSeconds(delay), res.Site!.NextSyncAtUtc);
        }
    }

    [Fact]
    public async Task SyncService_KeepsMultipleSitesIsolated()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 15, 0, 0, TimeSpan.Zero));
        var callsByHost = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var handler = new StubHttpHandler((req, _) =>
        {
            string host = req.RequestUri!.Host;
            callsByHost[host] = callsByHost.GetValueOrDefault(host) + 1;
            if (host == "site-b.test")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            return Task.FromResult(OkSyncJson(applied: 1, stale: 0, rejected: 0, 4976));
        });

        await using var svc = new SiteIntegrationSyncService(
            tempDir,
            () => [new SiteIntegrationInstanceInput("lab-01", "Lab 01", 27115, InstanceLifecycleState.Ready, 0, 12, "de_mirage")],
            ipDiscovery: new PublicIpDiscoveryService(_ => Task.FromResult<string?>("198.51.100.10"), timeProvider: clock),
            httpHandler: handler,
            timeProvider: clock,
            debounceDelay: TimeSpan.Zero);

        var a = await svc.SaveSiteAsync(new SaveSiteIntegrationRequest(
            null, "Dotrak", "https://site-a.test/api/integrations/cs2-servers",
            "node-a", "tok-a", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [new SiteInstanceMappingInput("lab-01", 4976, true)]));
        var b = await svc.SaveSiteAsync(new SaveSiteIntegrationRequest(
            null, "Secundario", "https://site-b.test/api/integrations/cs2-servers",
            "node-b", "tok-b", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [new SiteInstanceMappingInput("lab-01", 4976, true)]));

        await svc.RunDueSyncsAsync(forceChangeCheck: true);
        var snap = await svc.GetSnapshotAsync();
        var siteA = snap.Sites.Single(s => s.Id == a.Site!.Id);
        var siteB = snap.Sites.Single(s => s.Id == b.Site!.Id);
        Assert.Equal(SiteConnectionState.Active, siteA.ConnectionState);
        Assert.Equal(SiteConnectionState.Offline, siteB.ConnectionState);
        Assert.Equal(1, callsByHost["site-a.test"]);
        Assert.Equal(1, callsByHost["site-b.test"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(999)]
    [InlineData(10000)]
    public async Task SaveSiteAsync_RejectsInvalidOrLegacySiteServerIds(int invalidId)
    {
        await using var svc = new SiteIntegrationSyncService(
            tempDir,
            () => [new SiteIntegrationInstanceInput("lab-01", "Lab 01", 27115, InstanceLifecycleState.Ready, 0, 10, "de_mirage")],
            debounceDelay: TimeSpan.Zero);

        var res = await svc.SaveSiteAsync(new SaveSiteIntegrationRequest(
            null, "Dotrak", "https://api.dotrak.test/api/integrations/cs2-servers",
            "node-1", "tok-1", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [new SiteInstanceMappingInput("lab-01", invalidId, true)]));

        Assert.False(res.Succeeded);
        Assert.DoesNotContain((await svc.GetSnapshotAsync()).Sites, s => !s.IsBuiltInMixCs2);
    }

    [Fact]
    public async Task SaveSiteAsync_RejectsDuplicateSiteServerIdsWithinSameIntegration()
    {
        await using var svc = new SiteIntegrationSyncService(
            tempDir,
            () =>
            [
                new SiteIntegrationInstanceInput("lab-01", "Meu Servidor CS2", 27019, InstanceLifecycleState.Ready, 0, 10, "de_mirage"),
                new SiteIntegrationInstanceInput("lab-02", "Meu Servidor CS2", 27015, InstanceLifecycleState.Ready, 0, 10, "de_mirage")
            ],
            debounceDelay: TimeSpan.Zero);

        var res = await svc.SaveSiteAsync(new SaveSiteIntegrationRequest(
            null, "Dotrak", "https://api.dotrak.test/api/integrations/cs2-servers",
            "node-1", "tok-1", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [
                new SiteInstanceMappingInput("lab-01", 7633, true),
                new SiteInstanceMappingInput("lab-02", 7633, true)
            ]));

        Assert.False(res.Succeeded);
        Assert.Contains("duplicado", res.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain((await svc.GetSnapshotAsync()).Sites, s => !s.IsBuiltInMixCs2);
    }

    [Fact]
    public async Task LegacyMappings_1And2_AreBlockedUntilExplicitlyTransitionedWithoutGuessingByName()
    {
        // Isolated simulation of real V2 profile shape (NEVER touches real %LOCALAPPDATA% profile).
        var store = new SiteIntegrationStore(tempDir);
        await store.SetCredentialAsync("site-dotrak-legacy", "legacy-secret-123");
        await store.SaveAsync(new SiteIntegrationStoreDocument
        {
            SchemaVersion = 1,
            Sites =
            [
                new PersistedSiteIntegrationRecord
                {
                    Id = "site-dotrak-legacy",
                    Name = "Dotrak",
                    ApiUrl = "https://api.dotrak.test/api/integrations/cs2-servers/sync",
                    InstallationId = "node-legacy",
                    Enabled = true,
                    IsPaused = false,
                    ConnectionState = SiteConnectionState.Active,
                    Mappings =
                    [
                        new PersistedSiteInstanceState { ManagerInstanceId = "server-2b67eb61538f", SiteServerId = 1, Enabled = true },
                        new PersistedSiteInstanceState { ManagerInstanceId = "server-71070503d9d8", SiteServerId = 2, Enabled = true }
                    ]
                }
            ]
        });

        int syncRequestsSent = 0;
        string? lastSentBody = null;
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 16, 0, 0, TimeSpan.Zero));
        var handler = new StubHttpHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/sync", StringComparison.Ordinal))
            {
                syncRequestsSent++;
                lastSentBody = await req.Content!.ReadAsStringAsync(ct);
            }
            return OkSyncJson(applied: 1, stale: 0, rejected: 0, 7633);
        });

        await using var svc = new SiteIntegrationSyncService(
            tempDir,
            () =>
            [
                new SiteIntegrationInstanceInput("server-2b67eb61538f", "Meu Servidor CS2", 27019, InstanceLifecycleState.Ready, 0, 10, "de_mirage"),
                new SiteIntegrationInstanceInput("server-71070503d9d8", "Meu Servidor CS2", 27015, InstanceLifecycleState.Ready, 0, 10, "de_mirage")
            ],
            ipDiscovery: new PublicIpDiscoveryService(_ => Task.FromResult<string?>("198.51.100.10"), timeProvider: clock),
            httpHandler: handler,
            timeProvider: clock,
            debounceDelay: TimeSpan.Zero);

        var snap = await svc.GetSnapshotAsync();
        var site = Assert.Single(snap.Sites);
        Assert.Equal(SiteConnectionState.Degraded, site.ConnectionState);
        Assert.Equal("Ligação degradada", site.ConnectionStatusLabel);
        Assert.All(site.Mappings, m => Assert.True(m.RequiresIdMigration));
        Assert.Equal(27019, site.Mappings.Single(m => m.ManagerInstanceId == "server-2b67eb61538f").ManagerInstancePort);
        Assert.Equal(27015, site.Mappings.Single(m => m.ManagerInstanceId == "server-71070503d9d8").ManagerInstancePort);

        // Sync MUST be completely blocked when only legacy #1/#2 mappings exist.
        var blocked = await svc.SyncNowAsync("site-dotrak-legacy");
        Assert.False(blocked.Succeeded);
        Assert.Equal(0, syncRequestsSent);

        // Duplicate target IDs during explicit transition MUST be rejected.
        var dupTransition = await svc.ApplyExplicitLegacyTransitionAsync("site-dotrak-legacy",
        [
            new SiteLegacyMappingTransitionItem("server-2b67eb61538f", 1, 7633),
            new SiteLegacyMappingTransitionItem("server-71070503d9d8", 2, 7633)
        ]);
        Assert.False(dupTransition.Succeeded);

        // Confirming ONLY one instance migrates that one while keeping the other legacy mapping blocked!
        var partialTransition = await svc.ApplyExplicitLegacyTransitionAsync("site-dotrak-legacy",
        [
            new SiteLegacyMappingTransitionItem("server-71070503d9d8", 2, 7633)
        ]);
        Assert.True(partialTransition.Succeeded);

        var partialSync = await svc.SyncNowAsync("site-dotrak-legacy");
        Assert.False(partialSync.Succeeded);
        Assert.Equal(1, syncRequestsSent);
        Assert.NotNull(lastSentBody);
        Assert.Contains("\"site_server_id\":7633", lastSentBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("server-2b67eb61538f", lastSentBody!, StringComparison.Ordinal);
        Assert.Equal(SiteConnectionState.Degraded, partialSync.Site!.ConnectionState);
    }

    [Fact]
    public async Task SyncNowAsync_HandlesStructured409DisassociatedWithoutMarkingSiteOfflineAndPreservesLastIp()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 19, 0, 0, TimeSpan.Zero));
        string? discoveredIp = "198.51.100.10";
        string? lastPayload = null;

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/sync", StringComparison.Ordinal))
            {
                lastPayload = await req.Content!.ReadAsStringAsync(ct);
                string body = JsonSerializer.Serialize(new
                {
                    success = false,
                    contract_version = 1,
                    applied_count = 0,
                    stale_count = 0,
                    rejected_count = 1,
                    results = new[]
                    {
                        new
                        {
                            site_server_id = 1290,
                            manager_instance_id = "server-legacy",
                            accepted = false,
                            status = "SERVER_DISASSOCIATED",
                            message = "O ID de integração 1290 foi desassociado/reservado."
                        }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }
            return OkSyncJson(applied: 1, stale: 0, rejected: 0, 4976);
        });

        await using var svc = new SiteIntegrationSyncService(
            tempDir,
            () => [new SiteIntegrationInstanceInput("server-legacy", "SERVER#2", 27016, InstanceLifecycleState.Ready, 0, 10, "de_mirage")],
            ipDiscovery: new PublicIpDiscoveryService(_ => Task.FromResult<string?>(discoveredIp), timeProvider: clock),
            httpHandler: handler,
            timeProvider: clock,
            debounceDelay: TimeSpan.Zero);

        var save = await svc.SaveSiteAsync(new SaveSiteIntegrationRequest(
            null, "Dotrak", "https://api.dotrak.test/api/integrations/cs2-servers",
            "node-1", "tok-1", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [new SiteInstanceMappingInput("server-legacy", 1290, true)]));
        Assert.True(save.Succeeded);

        var first = await svc.SyncNowAsync(save.Site!.Id, forceIpRefresh: true);
        Assert.False(first.Succeeded);
        Assert.Equal(SiteConnectionState.Degraded, first.Site!.ConnectionState);
        Assert.Equal("SERVER_DISASSOCIATED", first.Site.Mappings.Single().LastErrorCode);
        Assert.Contains("não está associado", first.Site.Mappings.Single().LastError!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("198.51.100.10", lastPayload!, StringComparison.Ordinal);

        // Temporary IP discovery failure must preserve the last valid public IP in payload
        discoveredIp = null;
        clock.Advance(TimeSpan.FromMinutes(10));
        await svc.SyncNowAsync(save.Site.Id, forceIpRefresh: true);
        Assert.Contains("198.51.100.10", lastPayload!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SyncNowAsync_Targets4976And7633IndependentlyWithoutCrossTalk()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 19, 0, 0, TimeSpan.Zero));
        string? capturedBody = null;
        var handler = new StubHttpHandler(async (req, ct) =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return OkSyncJson(applied: 2, stale: 0, rejected: 0, 4976, 7633);
        });

        await using var svc = new SiteIntegrationSyncService(
            tempDir,
            () =>
            [
                new SiteIntegrationInstanceInput("server-2b67eb61538f", "Instancia A", 27019, InstanceLifecycleState.Ready, 0, 10, "de_mirage"),
                new SiteIntegrationInstanceInput("server-71070503d9d8", "Instancia B", 27015, InstanceLifecycleState.Stopped, 0, 10, "de_mirage")
            ],
            ipDiscovery: new PublicIpDiscoveryService(_ => Task.FromResult<string?>("198.51.100.10"), timeProvider: clock),
            httpHandler: handler,
            timeProvider: clock,
            debounceDelay: TimeSpan.Zero);

        var save = await svc.SaveSiteAsync(new SaveSiteIntegrationRequest(
            null, "Dotrak", "https://api.dotrak.test/api/integrations/cs2-servers",
            "instalacao-principal", "tok-abc", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [
                new SiteInstanceMappingInput("server-2b67eb61538f", 4976, true),
                new SiteInstanceMappingInput("server-71070503d9d8", 7633, true)
            ]));
        Assert.True(save.Succeeded);

        var sync = await svc.SyncNowAsync(save.Site!.Id, forceIpRefresh: false);
        Assert.True(sync.Succeeded);
        Assert.NotNull(capturedBody);
        using var jdoc = JsonDocument.Parse(capturedBody!);
        var instances = jdoc.RootElement.GetProperty("instances").EnumerateArray().ToArray();
        Assert.Equal(2, instances.Length);
        var i4976 = instances.Single(e => e.GetProperty("site_server_id").GetInt32() == 4976);
        var i7633 = instances.Single(e => e.GetProperty("site_server_id").GetInt32() == 7633);
        Assert.Equal(27019, i4976.GetProperty("port").GetInt32());
        Assert.Equal("online", i4976.GetProperty("published_status").GetString());
        Assert.Equal(27015, i7633.GetProperty("port").GetInt32());
        Assert.Equal("offline", i7633.GetProperty("published_status").GetString());
    }

    [Fact]
    public void SiteSyncHistorySummarizer_Handles0_5_50_And250EventsWithoutHidingImportantEntries()
    {
        var tz = TimeZoneInfo.Utc;
        var baseTime = new DateTimeOffset(2026, 12, 27, 19, 24, 0, TimeSpan.Zero);

        // 0 events
        Assert.Empty(SiteSyncHistorySummarizer.Summarize([], maxItems: 5, tz));

        // 5 distinct events -> all 5 preserved
        var five = new[]
        {
            new SiteSyncHistoryEntryDto(baseTime, "Heartbeat", true, 200, "2 aplicada(s)", 2, 0, 0),
            new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-1), "Alteração", true, 200, "IP alterado", 2, 0, 0),
            new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-2), "Pausa", true, null, "Sincronização pausada", 0, 0, 0),
            new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-3), "Retoma", true, null, "Sincronização retomada", 0, 0, 0),
            new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-4), "Manual", true, 200, "2 aplicada(s)", 2, 0, 0)
        };
        var fiveOut = SiteSyncHistorySummarizer.Summarize(five, maxItems: 5, tz);
        Assert.Equal(5, fiveOut.Count);
        Assert.Equal("Sincronização normal · 1 envio bem-sucedido · última às 19:24", fiveOut[0].Summary);
        Assert.Equal("Alteração", fiveOut[1].Action);
        Assert.Equal("Pausa", fiveOut[2].Action);
        Assert.Equal("Retoma", fiveOut[3].Action);
        Assert.Equal("Manual", fiveOut[4].Action);

        // 50 events: 24 consecutive heartbeats + failure + 20 heartbeats + pause + resume + change + manual + SERVER_NOT_AUTOMATIC
        var fifty = new List<SiteSyncHistoryEntryDto>(50);
        for (int i = 0; i < 24; i++)
            fifty.Add(new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-i), "Heartbeat", true, 200, "2 aplicada(s)", 2, 0, 0));
        fifty.Add(new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-24), "Heartbeat", false, 503, "Falha ao sincronizar (HTTP 503).", 0, 0, 2));
        for (int i = 0; i < 20; i++)
            fifty.Add(new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-25 - i), "Heartbeat", true, 200, "2 aplicada(s)", 2, 0, 0));
        fifty.Add(new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-45), "Pausa", true, null, "Pausado", 0, 0, 0));
        fifty.Add(new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-46), "Retoma", true, null, "Retomado", 0, 0, 0));
        fifty.Add(new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-47), "Alteração", true, 200, "Porta alterada", 1, 0, 0));
        fifty.Add(new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-48), "Manual", true, 200, "1 aplicada(s)", 1, 0, 0));
        fifty.Add(new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-49), "Heartbeat", false, 409, "SERVER_NOT_AUTOMATIC", 0, 0, 1));
        Assert.Equal(50, fifty.Count);

        var fiftyFull = SiteSyncHistorySummarizer.Summarize(fifty, maxItems: null, tz);
        Assert.Equal(8, fiftyFull.Count);
        Assert.Equal("Sincronização normal · 24 envios bem-sucedidos · última às 19:24", fiftyFull[0].Summary);
        Assert.Equal(24, fiftyFull[0].GroupedCount);
        Assert.False(fiftyFull[1].Succeeded);
        Assert.Contains("503", fiftyFull[1].Summary, StringComparison.Ordinal);
        Assert.Equal(20, fiftyFull[2].GroupedCount);
        Assert.Equal("Pausa", fiftyFull[3].Action);
        Assert.Equal("Retoma", fiftyFull[4].Action);
        Assert.Equal("Alteração", fiftyFull[5].Action);
        Assert.Equal("Manual", fiftyFull[6].Action);
        Assert.False(fiftyFull[7].Succeeded);
        Assert.Contains("SERVER_NOT_AUTOMATIC", fiftyFull[7].Summary, StringComparison.Ordinal);

        var fiftyCompact = SiteSyncHistorySummarizer.Summarize(fifty, maxItems: 5, tz);
        Assert.Equal(5, fiftyCompact.Count);

        // 250 consecutive successful heartbeats -> 1 grouped item, raw list untouched
        var many = Enumerable.Range(0, 250)
            .Select(i => new SiteSyncHistoryEntryDto(baseTime.AddMinutes(-i), "Heartbeat", true, 200, "2 aplicada(s)", 2, 0, 0))
            .ToArray();
        var manySummarized = SiteSyncHistorySummarizer.Summarize(many, maxItems: 5, tz);
        Assert.Single(manySummarized);
        Assert.Equal(250, manySummarized[0].GroupedCount);
        Assert.Equal("Sincronização normal · 250 envios bem-sucedidos · última às 19:24", manySummarized[0].Summary);
        Assert.Equal(250, many.Length);
    }

    [Fact]
    public async Task HeartbeatTick_PromotesActionToAlteracaoWhenEndpointOrStateChanges()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 27, 19, 0, 0, TimeSpan.Zero));
        string currentIp = "198.51.100.10";
        var handler = new StubHttpHandler((_, _) => Task.FromResult(OkSyncJson(applied: 1, stale: 0, rejected: 0, 4976)));

        await using var svc = new SiteIntegrationSyncService(
            tempDir,
            () => [new SiteIntegrationInstanceInput("lab-01", "Lab 01", 27019, InstanceLifecycleState.Ready, 0, 10, "de_mirage")],
            ipDiscovery: new PublicIpDiscoveryService(_ => Task.FromResult<string?>(currentIp), timeProvider: clock),
            httpHandler: handler,
            timeProvider: clock,
            debounceDelay: TimeSpan.Zero);

        var save = await svc.SaveSiteAsync(new SaveSiteIntegrationRequest(
            null, "Dotrak", "https://api.dotrak.test/api/integrations/cs2-servers",
            "node-1", "tok-12345", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [new SiteInstanceMappingInput("lab-01", 4976, true)]));
        Assert.True(save.Succeeded);

        // Initial heartbeat (no prior signature)
        await svc.RunDueSyncsAsync(forceChangeCheck: false, forceIpRefresh: false);
        clock.Advance(TimeSpan.FromSeconds(65));
        // Unchanged heartbeat
        await svc.RunDueSyncsAsync(forceChangeCheck: false, forceIpRefresh: false);
        // IP change discovered on scheduled heartbeat tick
        currentIp = "203.0.113.42";
        clock.Advance(TimeSpan.FromMinutes(6));
        await svc.RunDueSyncsAsync(forceChangeCheck: false, forceIpRefresh: true);

        var snap = await svc.GetSnapshotAsync();
        var history = snap.Sites.Single().History;
        Assert.Equal("Alteração", history[0].Action);
        Assert.Equal("Heartbeat", history[1].Action);
        Assert.Equal("Heartbeat", history[2].Action);
    }

    [Fact]
    public async Task Store_RecoversFromCorruptPrimaryUsingBackup_AndPreservesMonotonicSequence()
    {
        var store = new SiteIntegrationStore(tempDir);
        var doc = new SiteIntegrationStoreDocument
        {
            Sites =
            [
                new PersistedSiteIntegrationRecord
                {
                    Id = "site-1",
                    Name = "Dotrak",
                    ApiUrl = "https://api.dotrak.test/api/integrations/cs2-servers/sync",
                    InstallationId = "inst-1",
                    LastSequence = 5539,
                    LastSentSequence = 5539,
                    LastAcceptedSequence = 5539
                }
            ]
        };

        await store.SaveAsync(doc);
        // Save a second time so .bak has the valid snapshot with LastSequence=5539.
        doc.Sites[0].LastSequence = 5540;
        await store.SaveAsync(doc);
        Assert.True(File.Exists(store.BackupConfigPath));

        // Attempting to persist a lower sequence must preserve the higher on-disk sequence.
        var regressed = new SiteIntegrationStoreDocument
        {
            Sites =
            [
                new PersistedSiteIntegrationRecord
                {
                    Id = "site-1",
                    Name = "Dotrak",
                    ApiUrl = "https://api.dotrak.test/api/integrations/cs2-servers/sync",
                    InstallationId = "inst-1",
                    LastSequence = 477
                }
            ]
        };
        await store.SaveAsync(regressed);
        var afterSave = await store.LoadAsync();
        Assert.Equal(5540, afterSave.Sites[0].LastSequence);

        // Simulate PC crash truncating primary file -> LoadAsync automatically restores the latest valid .bak (5540).
        await File.WriteAllBytesAsync(store.ConfigPath, Encoding.UTF8.GetBytes("{corrupt"));
        var recovered = await store.LoadAsync();
        Assert.Single(recovered.Sites);
        Assert.Equal(5540, recovered.Sites[0].LastSequence);
    }

    [Fact]
    public async Task Sync_ReconcilesOnStartup_AndAutoRecoversFromSequenceRegressionWithoutForgingClock()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2027, 1, 1, 4, 0, 0, TimeSpan.Zero));
        var sentSequences = new List<long>();
        long serverSeq = 5539;
        var serverObs = new DateTimeOffset(2026, 12, 31, 21, 30, 29, TimeSpan.Zero);
        bool forceFirstSyncStale = true;

        var handler = new StubHttpHandler(async (req, ct) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/health", StringComparison.OrdinalIgnoreCase))
            {
                string healthJson = JsonSerializer.Serialize(new
                {
                    success = true,
                    installation_id = "instalacao-principal",
                    server_time_utc = clock.GetUtcNow().ToString("O"),
                    max_accepted_sequence = forceFirstSyncStale ? 0 : serverSeq,
                    servers = new[]
                    {
                        new
                        {
                            site_server_id = 1177,
                            sync_sequence = forceFirstSyncStale ? 0 : serverSeq,
                            sync_installation_id = "instalacao-principal",
                            sync_observed_at_utc = serverObs.ToString("O"),
                            sync_status = "online"
                        }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(healthJson, Encoding.UTF8, "application/json")
                };
            }

            if (req.RequestUri!.AbsoluteUri.Contains("ipify", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"ip\":\"2.80.83.29\"}", Encoding.UTF8, "application/json")
                };
            }

            string body = await req.Content!.ReadAsStringAsync(ct);
            using var jdoc = JsonDocument.Parse(body);
            long seq = jdoc.RootElement.GetProperty("sequence").GetInt64();
            sentSequences.Add(seq);

            if (forceFirstSyncStale && seq < serverSeq)
            {
                forceFirstSyncStale = false;
                string staleJson = JsonSerializer.Serialize(new
                {
                    success = true,
                    contract_version = 1,
                    server_time_utc = clock.GetUtcNow().ToString("O"),
                    applied_count = 0,
                    stale_count = 1,
                    rejected_count = 0,
                    results = new[]
                    {
                        new
                        {
                            site_server_id = 1177,
                            manager_instance_id = "srv-5",
                            accepted = false,
                            status = "STALE_STATE",
                            stale_reason = "sequence",
                            server_sequence = serverSeq,
                            expected_min_sequence = serverSeq + 1,
                            server_observed_at_utc = serverObs.ToString("O"),
                            message = $"Sequência antiga ignorada: recebida {seq}, última aceite {serverSeq}."
                        }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(staleJson, Encoding.UTF8, "application/json")
                };
            }

            serverSeq = seq;
            return OkSyncJson(1, 0, 0, 1177);
        });

        await using var service = new SiteIntegrationSyncService(
            tempDir,
            () => [new SiteIntegrationInstanceInput("srv-5", "Servidor #5", 27016, InstanceLifecycleState.Ready, 0, 10, "de_mirage")],
            () => true,
            httpHandler: handler,
            timeProvider: clock,
            debounceDelay: TimeSpan.Zero);
        await service.InitializeAsync(startBackgroundLoop: false);

        var save = await service.SaveSiteAsync(new SaveSiteIntegrationRequest(
            null, "Dotrak", "https://api.dotrak.test/api/integrations/cs2-servers", "instalacao-principal",
            "secret-token-123", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [new SiteInstanceMappingInput("srv-5", 1177, true)]));
        Assert.True(save.Succeeded);

        // First sync sends seq 1, gets STALE_STATE (sequence=5539), auto-recovers and immediately retries with seq 5540 -> APPLIED!
        var res = await service.SyncNowAsync(save.Site!.Id, forceIpRefresh: true);
        Assert.True(res.Succeeded);
        Assert.Equal([1L, 5540L], sentSequences);
        Assert.Equal(5540L, res.Site!.LastSequence);
        Assert.Equal(5540L, res.Site.LastAcceptedSequence);
        Assert.Equal(SiteConnectionState.Active, res.Site.ConnectionState);
        Assert.Null(res.Site.LastStaleReason);
    }

    [Fact]
    public async Task Sync_DoesNotAutoBypassTimestampStale_WhenClockIsBehind()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 31, 20, 0, 0, TimeSpan.Zero));
        var futureObs = new DateTimeOffset(2027, 1, 1, 4, 0, 0, TimeSpan.Zero);
        int syncCalls = 0;

        var handler = new StubHttpHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/health", StringComparison.OrdinalIgnoreCase))
            {
                string healthJson = JsonSerializer.Serialize(new
                {
                    success = true,
                    server_time_utc = futureObs.ToString("O"),
                    max_accepted_sequence = 10,
                    servers = new[]
                    {
                        new { site_server_id = 1177, sync_sequence = 10, sync_installation_id = "inst-1", sync_observed_at_utc = futureObs.ToString("O") }
                    }
                });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(healthJson, Encoding.UTF8, "application/json")
                });
            }
            if (req.RequestUri!.AbsoluteUri.Contains("ipify", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ip\":\"2.80.83.29\"}", Encoding.UTF8, "application/json") });

            syncCalls++;
            string staleJson = JsonSerializer.Serialize(new
            {
                success = true,
                contract_version = 1,
                server_time_utc = futureObs.ToString("O"),
                applied_count = 0,
                stale_count = 1,
                rejected_count = 0,
                results = new[]
                {
                    new
                    {
                        site_server_id = 1177,
                        manager_instance_id = "srv-5",
                        accepted = false,
                        status = "STALE_STATE",
                        stale_reason = "observed_at",
                        server_sequence = 10,
                        expected_min_sequence = 11,
                        server_observed_at_utc = futureObs.ToString("O"),
                        message = "Timestamp observado antigo ignorado."
                    }
                }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(staleJson, Encoding.UTF8, "application/json")
            });
        });

        await using var service = new SiteIntegrationSyncService(
            tempDir,
            () => [new SiteIntegrationInstanceInput("srv-5", "Servidor #5", 27016, InstanceLifecycleState.Ready, 0, 10, "de_mirage")],
            () => true,
            httpHandler: handler,
            timeProvider: clock,
            debounceDelay: TimeSpan.Zero);
        await service.InitializeAsync(startBackgroundLoop: false);

        var save = await service.SaveSiteAsync(new SaveSiteIntegrationRequest(
            null, "Dotrak", "https://api.dotrak.test/api/integrations/cs2-servers", "inst-1",
            "secret-token-123", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [new SiteInstanceMappingInput("srv-5", 1177, true)]));

        var res = await service.SyncNowAsync(save.Site!.Id, forceIpRefresh: true);
        Assert.False(res.Succeeded);
        Assert.Equal(1, syncCalls); // Must NOT retry/forge timestamp!
        Assert.Equal("observed_at", res.Site!.LastStaleReason);
        Assert.Equal(SiteConnectionState.Degraded, res.Site.ConnectionState);
        Assert.False(string.IsNullOrWhiteSpace(res.Site.LastFailureDetail));

        // Explicit RecoverSyncAsync also detects clock behind and refuses to bypass.
        var rec = await service.RecoverSyncAsync(save.Site.Id);
        Assert.False(rec.Succeeded);
        Assert.Contains("Relógio local atrasado", rec.Message);
    }

    [Fact]
    public async Task Sync_RecoversAfterOutageAndBackend503_AndHandlesMultipleServersAndOwnershipLock()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2027, 1, 1, 4, 0, 0, TimeSpan.Zero));
        int phase = 0;

        var handler = new StubHttpHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/health", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        success = true,
                        server_time_utc = clock.GetUtcNow().ToString("O"),
                        max_accepted_sequence = 0,
                        servers = Array.Empty<object>()
                    }), Encoding.UTF8, "application/json")
                });
            }
            if (req.RequestUri!.AbsoluteUri.Contains("ipify", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ip\":\"2.80.83.29\"}", Encoding.UTF8, "application/json") });

            phase++;
            if (phase == 1)
                throw new HttpRequestException("Sem internet temporariamente");
            if (phase == 2)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            return Task.FromResult(OkSyncJson(2, 0, 0, 1177, 7633));
        });

        await using var service1 = new SiteIntegrationSyncService(
            tempDir,
            () =>
            [
                new SiteIntegrationInstanceInput("srv-5", "Servidor #5", 27016, InstanceLifecycleState.Ready, 0, 10, "de_mirage"),
                new SiteIntegrationInstanceInput("srv-3", "SERVER#3", 27015, InstanceLifecycleState.Stopped, 0, 10, null)
            ],
            () => true,
            httpHandler: handler,
            timeProvider: clock,
            debounceDelay: TimeSpan.Zero);
        await service1.InitializeAsync(startBackgroundLoop: true);

        // Second background Worker on the same profile must NOT acquire the sync owner lock concurrently.
        await using var service2 = new SiteIntegrationSyncService(
            tempDir,
            () => [],
            () => true,
            httpHandler: handler,
            timeProvider: clock,
            debounceDelay: TimeSpan.Zero);
        await service2.InitializeAsync(startBackgroundLoop: true);

        var save = await service1.SaveSiteAsync(new SaveSiteIntegrationRequest(
            null, "Dotrak", "https://api.dotrak.test/api/integrations/cs2-servers", "inst-1",
            "secret-token-123", true, false, SitePublishHealthRule.RequireCs2ReadyAndPublicIp, 60,
            [
                new SiteInstanceMappingInput("srv-5", 1177, true),
                new SiteInstanceMappingInput("srv-3", 7633, true)
            ]));

        // 1. Internet outage -> Offline, sequence NOT bumped
        var r1 = await service1.SyncNowAsync(save.Site!.Id);
        Assert.False(r1.Succeeded);
        Assert.Equal(SiteConnectionState.Offline, r1.Site!.ConnectionState);
        Assert.Equal(0, r1.Site.LastSequence);

        // 2. Backend restart 503 -> Offline, sequence still NOT bumped
        clock.Advance(TimeSpan.FromSeconds(15));
        var r2 = await service1.SyncNowAsync(save.Site.Id);
        Assert.False(r2.Succeeded);
        Assert.Equal(0, r2.Site!.LastSequence);

        // 3. Backend back online -> both servers applied simultaneously with sequence 1!
        clock.Advance(TimeSpan.FromSeconds(15));
        var r3 = await service1.SyncNowAsync(save.Site.Id);
        Assert.True(r3.Succeeded);
        Assert.Equal(SiteConnectionState.Active, r3.Site!.ConnectionState);
        Assert.Equal(1, r3.Site.LastSequence);
        Assert.Equal(1, r3.Site.LastAcceptedSequence);
        Assert.Equal(2, r3.Site.PublishedInstancesCount);
    }
}
