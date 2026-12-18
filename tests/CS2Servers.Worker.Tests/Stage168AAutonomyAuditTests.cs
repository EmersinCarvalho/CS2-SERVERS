using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Updates;
using CS2Servers.Worker;
using CS2Servers.Worker.Ipc;

namespace CS2Servers.Worker.Tests;

public sealed class Stage168AAutonomyAuditTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string root = Path.Combine(AppContext.BaseDirectory, "stage168a-wrk-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            try { Directory.Delete(root, true); }
            catch { }
        }
    }

    [Fact]
    public async Task Worker_OwnsAutomationRecoveryAndMaintenanceIpc_AndContinuesAfterUiDisconnect()
    {
        Directory.CreateDirectory(root);

        await using var engine = new WorkerRuntimeEngine(root);
        await engine.StartAsync();

        await using var ipc = new NamedPipeIpcServer(engine);
        ipc.Start();

        await using (var uiClient = new WorkerIpcClient(root))
        {
            var taskDef = new AutomationTaskDefinition(
                "audit-task-1",
                "Log cleanup audit",
                AutomationKind.CleanOldLogs,
                true,
                ScheduleMode.Interval,
                null,
                [],
                60,
                AutomationTargetScope.SharedBase,
                [],
                MissedTaskPolicy.RunOnceOnStartup,
                false,
                30,
                false,
                null, null, null, null, null);

            var upserted = await uiClient.SendAsync<GenericActionResponse>(
                IpcCommands.AutomationAction,
                new GenericActionRequest("Upsert", taskDef.Id, JsonSerializer.Serialize(taskDef, JsonOptions)));
            Assert.True(upserted.Succeeded);

            var disabled = await uiClient.SendAsync<GenericActionResponse>(
                IpcCommands.AutomationAction,
                new GenericActionRequest("Disable", taskDef.Id, null));
            Assert.True(disabled.Succeeded);

            var enabled = await uiClient.SendAsync<GenericActionResponse>(
                IpcCommands.AutomationAction,
                new GenericActionRequest("Enable", taskDef.Id, null));
            Assert.True(enabled.Succeeded);

            var runNow = await uiClient.SendAsync<GenericActionResponse>(
                IpcCommands.AutomationAction,
                new GenericActionRequest("RunNow", taskDef.Id, null));
            Assert.True(runNow.Succeeded);

            var recSaved = await uiClient.SendAsync<GenericActionResponse>(
                IpcCommands.SaveRecoveryPolicy,
                new AutoRecoveryPolicy("lab-01", true, 5, 3, 15, true, false));
            Assert.True(recSaved.Succeeded);

            var maintProc = await uiClient.SendAsync<GenericActionResponse>(
                IpcCommands.MaintenanceAction,
                new GenericActionRequest("ProcessPending", null, null));
            Assert.True(maintProc.Succeeded);

            var deleted = await uiClient.SendAsync<GenericActionResponse>(
                IpcCommands.AutomationAction,
                new GenericActionRequest("Delete", taskDef.Id, null));
            Assert.True(deleted.Succeeded);
        }

        // UI client disconnected; Worker remains alive and healthy
        Assert.True(engine.GetWorkerStatus().IsOnline);
    }

    [Fact]
    public void UpdatePolicies_DisallowPinningOnCs2BaseAndSteamCmd_AndEnforcePlayerSafety()
    {
        Assert.False(ComponentUpdateLabels.SupportsPinning(ManagedComponentKind.Cs2Base));
        Assert.False(ComponentUpdateLabels.SupportsPinning(ManagedComponentKind.SteamCmd));
        Assert.False(ComponentUpdateLabels.SupportsOptionalPolicy(ManagedComponentKind.Cs2Base, ComponentUpdatePolicy.Pinned));
        Assert.True(ComponentUpdateLabels.SupportsPinning(ManagedComponentKind.MetamodSource));
        Assert.True(ComponentUpdateLabels.SupportsPinning(ManagedComponentKind.CounterStrikeSharp));
        Assert.True(ComponentUpdateLabels.SupportsPinning(ManagedComponentKind.Plugins));

        var policy = new MaintenancePolicy();
        Assert.True(policy.NeverAssumeUnknownPlayersZero);
        Assert.True(policy.OnlyWhenNoHumanPlayers);
        Assert.True(policy.RequireExplicitAuthorizationForDestructive);
    }
}
