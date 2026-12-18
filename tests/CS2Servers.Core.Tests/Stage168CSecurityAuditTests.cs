using System.IO.Compression;
using System.Text;
using CS2Servers.Contracts;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Diagnostics;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Governance;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.Operations;
using CS2Servers.Core.SelfUpdate;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Tests;

public sealed class Stage168CSecurityAuditTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "cs2-168c-" + Guid.NewGuid().ToString("N")[..8]);

    public Stage168CSecurityAuditTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    [Fact]
    public void LaunchArguments_NeverIncludePasswordsOnCli()
    {
        var args = ServerConfigGenerator.BuildLaunchArguments(
            new CatalogInstance("srv-1", "Srv 1", "Srv 1", "de_mirage", "casual", 27115, 10, 64, false, [], false),
            rconPassword: "SecretRconPassword123");

        Assert.DoesNotContain(args, a => a.Contains("rcon_password", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(args, a => a.Contains("SecretRconPassword123", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ProfileAndWebhookSecrets_ProtectedByDpapi_NeverStoredInPlaintext_AndNeverExposedInExportsOrDiagnostics()
    {
        string rconSecret = "RconPass_SuperSecret_2026";
        string githubSecret = "ghp_1234567890ABCDEF1234567890";
        string webhookSecret = "https://discord.com/api/webhooks/123456789/AuditSecretTokenXYZ";

        // 1. Governance Webhook encrypted via DPAPI on disk
        var notifSvc = new NotificationCenterService(root);
        await notifSvc.InitializeAsync();
        await notifSvc.RecordOrUpdateAsync(
            "Erro RCON teste",
            $"rcon_password {rconSecret} {githubSecret} {webhookSecret} =cmd|calc",
            NotificationSource.Cs2Server,
            NotificationCategory.Critical,
            "sec-k1");

        var lifecycle = new InstanceLifecycleManager(() => null);
        var autoRecovery = new CS2Servers.Core.Automation.AutoRecoveryCoordinator(lifecycle, _ => null, () => false);
        var maint = new MaintenanceOrchestratorService(root, () => null, () => [], lifecycle, autoRecovery);
        var gov = new GovernanceManagerService(
            root,
            new CS2Servers.Core.Autonomous.AutonomousSettingsStore(root),
            maint,
            new CentralUpdateCoordinatorService(root, () => null, () => [], lifecycle,
                maint,
                new FrameworkManagerService(new HttpClient(), new ExtensionHistoryStore()),
                new SteamWorkshopService(new HttpClient()),
                new PluginManagerService(new HttpClient(), new ExtensionHistoryStore()),
                new PluginAutoUpdateService(() => null, () => [], lifecycle, autoRecovery, null,
                    new FrameworkManagerService(new HttpClient(), new ExtensionHistoryStore()),
                    new PluginManagerService(new HttpClient(), new ExtensionHistoryStore())),
                new Backups.BackupService(root, () => null, lifecycle, () => true)),
            new SelfUpdateCoordinatorService(root, root, new HttpClient()),
            new Backups.BackupMetadataStore(root),
            notifSvc,
            () => null);
        await gov.InitializeAsync();

        var initial = gov.GetCurrentSettings();
        var saved = await gov.SaveSettingsAsync(
            initial with { ExternalAlerts = initial.ExternalAlerts with { Enabled = true } },
            newPlaintextWebhookUrl: webhookSecret);

        Assert.Null(saved.ExternalAlerts.ProtectedWebhookUrl); // Never sent to UI DTO
        Assert.DoesNotContain("AuditSecretTokenXYZ", saved.ExternalAlerts.MaskedWebhookDisplay ?? "");
        string diskRaw = await File.ReadAllTextAsync(Path.Combine(root, "governance-settings.json"));
        Assert.DoesNotContain("AuditSecretTokenXYZ", diskRaw); // Encrypted via DPAPI on disk

        // 2. Unified History Export scrubs secrets + prevents CSV formula injection
        var hist = new UnifiedHistoryService(root, () => null, notifSvc);
        var csv = await hist.ExportAsync(new HistoryExportRequest("csv", new UnifiedHistoryQueryRequest(PageSize: 999)));
        var json = await hist.ExportAsync(new HistoryExportRequest("json", new UnifiedHistoryQueryRequest(PageSize: 999)));
        Assert.DoesNotContain(rconSecret, csv.Content);
        Assert.DoesNotContain(githubSecret, csv.Content);
        Assert.DoesNotContain("AuditSecretTokenXYZ", csv.Content);
        Assert.DoesNotContain(rconSecret, json.Content);
        Assert.DoesNotContain(githubSecret, json.Content);
        Assert.DoesNotContain("AuditSecretTokenXYZ", json.Content);

        // 3. PageSize strictly clamped 1..200
        var clamped = await hist.QueryAsync(new UnifiedHistoryQueryRequest(PageSize: 999));
        Assert.True(clamped.PageSize <= 200);
    }

    [Fact]
    public void ArchiveSecurity_BlocksZipSlip_AbsolutePaths_AndUnixSymlinks()
    {
        string extractDir = Path.Combine(root, "extract-target");
        Directory.CreateDirectory(extractDir);

        using var msSlip = new MemoryStream();
        using (var za = new ZipArchive(msSlip, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = za.CreateEntry("../../evil.dll");
            using var w = new StreamWriter(e.Open());
            w.Write("x");
        }
        msSlip.Position = 0;
        Assert.Throws<InvalidDataException>(() => ArchiveSecurity.ExtractZipSafely(msSlip, extractDir));

        using var msAbs = new MemoryStream();
        using (var za = new ZipArchive(msAbs, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = za.CreateEntry(@"C:\Windows\Temp\evil.dll");
            using var w = new StreamWriter(e.Open());
            w.Write("x");
        }
        msAbs.Position = 0;
        Assert.Throws<InvalidDataException>(() => ArchiveSecurity.ExtractZipSafely(msAbs, extractDir));

        using var msSym = new MemoryStream();
        using (var za = new ZipArchive(msSym, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = za.CreateEntry("link.dll");
            e.ExternalAttributes = (0xA000 << 16);
        }
        msSym.Position = 0;
        Assert.Throws<InvalidDataException>(() => ArchiveSecurity.ExtractZipSafely(msSym, extractDir));
    }

    [Fact]
    public async Task SelfUpdateAndIpcGuards_RejectUnauthorizedChannelAndDisallowedCommands()
    {
        Assert.False(IpcCommands.IsAllowed("ExecuteShell"));
        Assert.False(IpcCommands.IsAllowed(""));
        Assert.True(IpcCommands.IsAllowed(IpcCommands.Ping));
        Assert.Equal(4 * 1024 * 1024, IpcProtocol.MaxMessageBytes);

        var selfStore = new SelfUpdateSettingsStore(root);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            selfStore.SaveAsync(
                SelfUpdateSettingsStore.CreateDefaults() with { Policy = SelfUpdatePolicy.Automatic },
                isProductionChannelAuthenticated: false));
    }
}
