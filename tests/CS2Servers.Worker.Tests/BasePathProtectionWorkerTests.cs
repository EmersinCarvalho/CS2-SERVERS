using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Catalog;
using CS2Servers.Core.Governance;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;

namespace CS2Servers.Worker.Tests;

public sealed class BasePathProtectionWorkerTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "cs2v2-base-prot-worker-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    private sealed class FakePortProbe : IPortProbe
    {
        public bool IsPortInUse(int port) => false;
    }

    private sealed class FakeProcessInspector : IProcessInspector
    {
        public ProcessIdentityInfo? TryGetProcess(int pid) => null;
        public IReadOnlyList<ProcessIdentityInfo> FindByExecutableName(string name) => [];
    }

    [Fact]
    public async Task AutomaticProfile_BlocksWriteOperations_WhenInstallationPathPointsToV1_AndPreservesData()
    {
        string profDir = Path.Combine(root, "prof-v1-legacy");
        Directory.CreateDirectory(profDir);
        await InstallationPathConfig.SaveSelectedRootAsync(@"C:\CS2Manager\servidor", profDir);

        var ps = new ProfileStore(profDir);
        var snap = await ps.ReadAsync();
        var i1 = ProfileStore.NewInstance();
        i1["id"] = "lab-01";
        i1["name"] = "Lab 01";
        i1["config"]!["port"] = 27115;
        ProfileStore.Entries(snap).Add(i1);
        await ps.SaveAsync(snap, snap.Document);

        await using var engine = new WorkerRuntimeEngine(
            profDir,
            customPortProbe: new FakePortProbe(),
            customProcessInspector: new FakeProcessInspector());
        await engine.StartAsync();

        // 1. Critical security notification emitted on startup
        var notifs = engine.Notifications.Query(new NotificationQueryRequest(PageSize: 20));
        Assert.Contains(notifs.Items, n => n.DeduplicationKey == "base-path-unsafe" && n.Category == NotificationCategory.Critical);

        // 2. Profile preserved data intact
        Assert.Equal("lab-01", engine.GetActiveLaunchProfiles()[0].Instance.Id);

        // 3. Switch to Automatic profile -> exclusive base write MUST be blocked/deferred without touching V1!
        await engine.Governance!.ApplyProfileAsync(new ApplyAutonomousProfileRequest(
            AutonomousOperationProfile.ConservativeAutonomous,
            Confirmed: true));

        int handlerInvoked = 0;
        engine.Maintenance!.RegisterHandler(MaintenanceOperationKind.Cs2BaseUpdate, (_, _, _) =>
        {
            handlerInvoked++;
            return Task.FromResult(new MaintenanceHandlerResult(true, "Não devia correr!"));
        });

        var op = await engine.Maintenance.EnqueueAsync(new MaintenanceOperationRequest(
            MaintenanceOperationKind.Cs2BaseUpdate,
            MaintenanceOperationOrigin.Automatic,
            "Auto CS2 Update",
            @"C:\CS2Manager\servidor\cs2-base",
            ["lab-01"]));

        await engine.Maintenance.ProcessPendingAsync();
        Assert.Equal(0, handlerInvoked);

        var record = engine.Maintenance.GetSnapshot().Queue.First(q => q.Id == op.Id);
        Assert.Equal(MaintenanceOperationState.Deferred, record.State);
        Assert.Contains("V1", record.DeferReason);

        // 4. Decision recorded in unified history
        var hist = await engine.UnifiedHistory.QueryAsync(new UnifiedHistoryQueryRequest(PageSize: 50));
        Assert.Contains(hist.Items, h => h.SourceStore == "operation-decisions.json" && h.Details.Contains("V1", StringComparison.OrdinalIgnoreCase));

        await engine.DisposeAsync(stopManagedServers: false);
    }
}
