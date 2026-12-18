using System.Net;
using System.Net.Http;
using System.Text;
using CS2Servers.Contracts;
using CS2Servers.Core.Diagnostics;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Updates;
using Xunit;

namespace CS2Servers.Core.Tests;

public sealed class Stage167DDiagnosticsAndExternalAlertsTests
{
    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset utcNow = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan delta) => utcNow = utcNow.Add(delta);
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, Task<HttpResponseMessage>>> responses = new();
        public List<string> CapturedBodies { get; } = [];

        public void Enqueue(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) => responses.Enqueue(handler);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
                CapturedBodies.Add(await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (responses.Count > 0)
                return await responses.Dequeue()(request).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    private static NotificationItemDto CreateCriticalNotif(string title, string desc) => new(
        Id: "n-crit-1",
        Title: title,
        Description: desc,
        Source: NotificationSource.Cs2Server,
        Category: NotificationCategory.Critical,
        DeduplicationKey: "k-crit-1",
        FirstOccurrenceUtc: DateTimeOffset.UtcNow,
        LastOccurrenceUtc: DateTimeOffset.UtcNow,
        OccurrenceCount: 1,
        InstanceOrComponentId: "lab-01",
        CorrelationId: "corr-77",
        IsRead: false,
        IsArchived: false,
        ResolutionState: AlertResolutionState.Active,
        ResolvedAtUtc: null,
        TargetModule: "Servers");

    [Theory]
    [InlineData("http://discord.com/api/webhooks/123/abc")]
    [InlineData("https://example.com/api/webhooks/123/abc")]
    [InlineData("https://127.0.0.1/api/webhooks/123/abc")]
    [InlineData("https://user:pass@discord.com/api/webhooks/123/abc")]
    [InlineData("https://discord.com/other/path")]
    public void DiscordWebhook_RejectsUnsafeOrNonOfficialUrls(string candidate)
    {
        bool ok = DiscordWebhookAlertChannel.TryValidateWebhookUrl(candidate, out _, out string? err);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(err));
    }

    [Fact]
    public async Task DiscordWebhook_SanitizesSecrets_RateLimits_Retries_And_IsolatesFailures()
    {
        var tp = new MutableTimeProvider();
        using var handler = new StubHttpHandler();
        using var channel = new DiscordWebhookAlertChannel(handler, tp, TimeSpan.FromMilliseconds(10));

        string validWebhook = "https://discord.com/api/webhooks/999000111/SuperSecretWebhookTokenXYZ";
        var settings = new ExternalAlertSettingsDto(
            Enabled: true,
            ChannelType: "DiscordWebhook",
            NotifyCriticalAlerts: true,
            NotifyServerFailures: true,
            MinIntervalSeconds: 30);

        // 1. Transient 503 then 204 success + secret scrubbing
        handler.Enqueue(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        handler.Enqueue(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));

        var secretNotif = CreateCriticalNotif(
            "Falha crítica",
            $"rcon_password MySecret123 Token ghp_1234567890abcdef1234567890 CS2V2-DPAPI-1.AABBCCDD Webhook {validWebhook}");

        var first = await channel.SendAsync(secretNotif, settings, validWebhook);
        Assert.True(first.Succeeded);
        Assert.Equal(2, handler.CapturedBodies.Count);

        string sentPayload = handler.CapturedBodies[^1];
        Assert.DoesNotContain("MySecret123", sentPayload);
        Assert.DoesNotContain("ghp_1234567890abcdef1234567890", sentPayload);
        Assert.DoesNotContain("CS2V2-DPAPI-1.AABBCCDD", sentPayload);
        Assert.DoesNotContain("SuperSecretWebhookTokenXYZ", sentPayload);

        // 2. Immediate second call must be rate-limited (within 30s)
        var limited = await channel.SendAsync(secretNotif, settings, validWebhook);
        Assert.False(limited.Succeeded);
        Assert.True(limited.RateLimited);
        Assert.Equal(2, handler.CapturedBodies.Count);

        // 3. Disabled toggle filters cleanly without HTTP send
        var mutedSettings = settings with { NotifyCriticalAlerts = false, NotifyServerFailures = false };
        tp.Advance(TimeSpan.FromSeconds(40));
        var filtered = await channel.SendAsync(secretNotif, mutedSettings, validWebhook);
        Assert.True(filtered.FilteredOut);
        Assert.Equal(2, handler.CapturedBodies.Count);

        // 4. Persistent network failure is isolated (no exception thrown)
        handler.Enqueue(_ => throw new HttpRequestException("Falha de ligação simulada rcon_password LeakHere"));
        handler.Enqueue(_ => throw new HttpRequestException("Falha de ligação simulada rcon_password LeakHere"));
        var failed = await channel.SendAsync(secretNotif, settings, validWebhook);
        Assert.False(failed.Succeeded);
        Assert.DoesNotContain("LeakHere", failed.Summary);
    }

    [Fact]
    public void CentralDiagnosticsService_ProducesSanitizedReport_WithoutLeakingSecrets()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cs2diag-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var workerStatus = new WorkerStatusDto(
                IsOnline: true,
                Version: "2.1.0",
                ProtocolVersion: 1,
                ProcessId: 4242,
                WindowsSessionId: 1,
                SessionRunId: "run-diag",
                WindowsAccount: "Tester",
                UserSid: "S-1-5-21",
                ProfileDirectory: tempDir,
                InstallationRoot: "",
                BasePathCanonical: null,
                StartedAtUtc: DateTimeOffset.UtcNow.AddMinutes(-10),
                UptimeSeconds: 600,
                CpuPercent: 1.5,
                PrivateMemoryMb: 48.2,
                WorkingSetMb: 72.0,
                ManagedServersTotal: 2,
                ManagedServersActive: 1,
                HasActiveNonInterruptibleMaintenance: false,
                ActiveMaintenanceTitle: null,
                LastActivityUtc: DateTimeOffset.UtcNow,
                AutostartEnabled: false,
                AutostartScope: "HKCU Run (CurrentUser)",
                Services: [new WorkerServiceHealthDto("WorkerRuntimeEngine", "Healthy", "OK", DateTimeOffset.UtcNow)]);

            var notifs = new NotificationQueryResponse(
                [CreateCriticalNotif("Erro RCON", "rcon_password TopSecretPass99 https://discord.com/api/webhooks/111/SecretTokenHere")],
                1, 1, 1, 0, 0, 1, 50, 1);

            var gov = new GovernanceSettingsDto(
                AutonomousOperationProfile.Assisted,
                new MaintenancePolicyConfigDto(true, true, true, [DayOfWeek.Monday], "03:00", "06:00", TimeZoneInfo.Utc.Id, 120,
                    ConnectedPlayersMaintenancePolicy.DeferUntilEmpty, false, 3, 15, 120, [600, 300, 60, 30], "Manutencao em {time}."),
                new NotificationRetentionSettingsDto(),
                new ExternalAlertSettingsDto(true, "DiscordWebhook", null, "https://discord.com/api/webhooks/111/****", MinIntervalSeconds: 30));

            var report = CentralDiagnosticsService.BuildReport(
                profileDirectory: tempDir,
                installRoot: null,
                workerStatus: workerStatus,
                selfUpdateStatus: null,
                componentDoc: null,
                maintDoc: null,
                notifications: notifs,
                governance: gov,
                recentFailureLogs: ["Bearer ghp_SecretTokenAbcDef123456 CS2V2-DPAPI-1.XYZBLOB"],
                watchdogStatus: "Ativo");

            Assert.True(report.WorkerOnline);
            Assert.Contains("4242", report.SanitizedReportText);
            Assert.DoesNotContain("TopSecretPass99", report.SanitizedReportText);
            Assert.DoesNotContain("SecretTokenHere", report.SanitizedReportText);
            Assert.DoesNotContain("ghp_SecretTokenAbcDef123456", report.SanitizedReportText);
            Assert.DoesNotContain("CS2V2-DPAPI-1.XYZBLOB", report.SanitizedReportText);
            Assert.All(report.RecentFailures, line =>
            {
                Assert.DoesNotContain("TopSecretPass99", line);
                Assert.DoesNotContain("SecretTokenHere", line);
                Assert.DoesNotContain("CS2V2-DPAPI-1.XYZBLOB", line);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
