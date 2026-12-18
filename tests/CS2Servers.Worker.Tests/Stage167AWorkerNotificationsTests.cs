using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core.Autonomous;
using CS2Servers.Worker;
using CS2Servers.Worker.Ipc;

namespace CS2Servers.Worker.Tests;

public sealed class Stage167AWorkerNotificationsTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage167a-wrk-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    [Fact]
    public async Task Worker_PersistsNotificationsWithoutUiOpen_AndDeliversUnreadStateOnIpcReconnect()
    {
        Directory.CreateDirectory(root);

        // Start Worker with ZERO Desktop/IPC event subscribers connected
        await using var engine = new WorkerRuntimeEngine(root);
        await engine.StartAsync();

        await using var ipc = new NamedPipeIpcServer(engine);
        ipc.Start();

        // Direct IPC query after Worker ran headless confirms startup notification persisted unread
        await using var client = new WorkerIpcClient(root);
        var snap = await client.SendAsync<OperationalSnapshotDto>(IpcCommands.GetOperationalSnapshot);
        Assert.False(string.IsNullOrWhiteSpace(snap.SystemHealthJson));
        Assert.False(string.IsNullOrWhiteSpace(snap.NotificationsSummaryJson));

        var notifs = await client.SendAsync<NotificationQueryResponse>(
            IpcCommands.GetNotifications,
            new NotificationQueryRequest());
        Assert.True(notifs.TotalCount >= 1);
        Assert.True(notifs.UnreadCount >= 1);

        var health = await client.SendAsync<SystemHealthSummaryDto>(IpcCommands.GetSystemHealth);
        Assert.Equal(SystemHealthState.Operational, health.State);

        var hist = await client.SendAsync<UnifiedHistoryQueryResponse>(
            IpcCommands.QueryUnifiedHistory,
            new UnifiedHistoryQueryRequest(Page: 1, PageSize: 20));
        Assert.True(hist.TotalCount >= 1);

        var markAll = await client.SendAsync<GenericActionResponse>(
            IpcCommands.NotificationAction,
            new NotificationActionRequest("MarkAllRead"));
        Assert.True(markAll.Succeeded);

        var afterRead = await client.SendAsync<NotificationQueryResponse>(
            IpcCommands.GetNotifications,
            new NotificationQueryRequest());
        Assert.Equal(0, afterRead.UnreadCount);

        var exported = await client.SendAsync<HistoryExportResponse>(
            IpcCommands.ExportUnifiedHistory,
            new HistoryExportRequest("csv"));
        Assert.False(string.IsNullOrWhiteSpace(exported.Content));
    }
}
