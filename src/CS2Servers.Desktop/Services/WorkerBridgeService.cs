using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Observation;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;

namespace CS2Servers.Desktop.Services;

public sealed class WorkerBridgeService : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string profileDirectory;
    private readonly string workerExecutablePath;
    private readonly WorkerIpcClient client;
    private int disposed;

    public WorkerBridgeService(
        string? profileDirectoryOverride = null,
        string? workerExecutablePathOverride = null)
    {
        profileDirectory = Path.GetFullPath(profileDirectoryOverride ?? AppMetadata.GetProfileDirectory());
        workerExecutablePath = Path.GetFullPath(workerExecutablePathOverride ?? GetWorkerExecutablePath());
        client = new WorkerIpcClient(profileDirectory);
        client.ConnectionStateChanged += (connected, msg) => ConnectionStateChanged?.Invoke(connected, msg);
        client.EventReceived += OnIpcEventReceived;
        client.Reconnected += () => Reconnected?.Invoke();
    }

    public bool IsConnected => client.IsEventConnected;
    public double? LastRoundTripMs => client.LastRoundTripMs;
    public string WorkerExecutablePath => workerExecutablePath;
    public string ProfileDirectory => profileDirectory;

    public event Action<bool, string>? ConnectionStateChanged;
    public event Action<IpcEventEnvelope>? EventReceived;
    public event Action? Reconnected;

    public static string GetWorkerExecutablePath() =>
        Path.Combine(AppContext.BaseDirectory, "CS2Servers.Worker.exe");

    public static bool ShouldUseWorkerMode(string? profileDirectoryOverride = null)
    {
        if (string.Equals(Environment.GetEnvironmentVariable("CS2SERVERS_V2_DISABLE_WORKER"), "1", StringComparison.Ordinal))
            return false;

        string profDir = profileDirectoryOverride ?? AppMetadata.GetProfileDirectory();
        return File.Exists(GetWorkerExecutablePath())
            || WorkerSingleInstanceGuard.TryReadActiveLockMetadata(profDir) is not null;
    }

    public async Task<OperationalSnapshotDto?> ConnectAndSyncAsync(bool startWorkerIfStopped = true, CancellationToken token = default)
    {
        var localSettings = await new AutonomousSettingsStore(profileDirectory).LoadAsync(token).ConfigureAwait(false);
        bool available = await client.TryPingAsync(900, token).ConfigureAwait(false) is not null;
        if (!available && startWorkerIfStopped && File.Exists(workerExecutablePath))
            available = await client.EnsureWorkerRunningAsync(workerExecutablePath, useWatchdog: localSettings.RecoverWorkerAfterFailure, token).ConfigureAwait(false);

        if (!available)
        {
            client.StartEventSubscription(autoReconnect: localSettings.AutoReconnectUi);
            ConnectionStateChanged?.Invoke(false, "Worker autónomo desligado");
            return null;
        }

        var snap = await client.SendAsync<OperationalSnapshotDto>(IpcCommands.GetOperationalSnapshot, null, IpcProtocol.DefaultRequestTimeoutMs, token).ConfigureAwait(false);
        client.StartEventSubscription(autoReconnect: snap.Settings.AutoReconnectUi);
        ConnectionStateChanged?.Invoke(true, $"Ligado (PID {snap.Worker.ProcessId})");
        return snap;
    }

    public Task<OperationalSnapshotDto> GetOperationalSnapshotAsync(CancellationToken token = default) =>
        client.SendAsync<OperationalSnapshotDto>(IpcCommands.GetOperationalSnapshot, null, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<OperationalSnapshotDto> ReloadProfilesAsync(CancellationToken token = default) =>
        client.SendAsync<OperationalSnapshotDto>(IpcCommands.ReloadProfiles, null, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<WorkerStatusDto> GetWorkerStatusAsync(CancellationToken token = default) =>
        client.SendAsync<WorkerStatusDto>(IpcCommands.GetWorkerStatus, null, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<WorkerDiagnosticsDto> GetDiagnosticsAsync(CancellationToken token = default) =>
        client.SendAsync<WorkerDiagnosticsDto>(IpcCommands.GetDiagnostics, null, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<InstanceRuntimeDto> StartInstanceAsync(string instanceId, string? reason = null, CancellationToken token = default) =>
        client.SendAsync<InstanceRuntimeDto>(IpcCommands.StartInstance, new InstanceCommandRequest(instanceId, reason), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<InstanceRuntimeDto> StopInstanceAsync(string instanceId, string? reason = null, CancellationToken token = default) =>
        client.SendAsync<InstanceRuntimeDto>(IpcCommands.StopInstance, new InstanceCommandRequest(instanceId, reason), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<InstanceRuntimeDto> RestartInstanceAsync(string instanceId, string? reason = null, CancellationToken token = default) =>
        client.SendAsync<InstanceRuntimeDto>(IpcCommands.RestartInstance, new InstanceCommandRequest(instanceId, reason), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<InstanceLogsResponse> GetInstanceLogsAsync(string instanceId, string? query = null, CancellationToken token = default) =>
        client.SendAsync<InstanceLogsResponse>(IpcCommands.GetInstanceLogs, new InstanceCommandRequest(instanceId, query), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<RconCommandResponse> SendRconAsync(string instanceId, string command, CancellationToken token = default) =>
        client.SendAsync<RconCommandResponse>(IpcCommands.SendRcon, new RconCommandRequest(instanceId, command), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<ConsoleHistoryResponse> GetConsoleHistoryAsync(string instanceId, string? query = null, CancellationToken token = default) =>
        client.SendAsync<ConsoleHistoryResponse>(IpcCommands.GetConsoleHistory, new InstanceCommandRequest(instanceId, query), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<PlayersSnapshotDto> QueryPlayersAsync(string instanceId, CancellationToken token = default) =>
        client.SendAsync<PlayersSnapshotDto>(IpcCommands.QueryPlayers, new InstanceCommandRequest(instanceId), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<PlayersSnapshotDto> KickPlayerAsync(string instanceId, string target, string? reason = null, CancellationToken token = default) =>
        client.SendAsync<PlayersSnapshotDto>(IpcCommands.KickPlayer, new KickPlayerRequest(instanceId, target, reason), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<PlayersSnapshotDto> BanPlayerAsync(string instanceId, string target, int durationMinutes, string? reason = null, CancellationToken token = default) =>
        client.SendAsync<PlayersSnapshotDto>(IpcCommands.BanPlayer, new BanPlayerRequest(instanceId, target, durationMinutes, reason), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> ChangeMapAsync(string instanceId, string mapOrWorkshopId, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.ChangeMap, new ChangeMapRequest(instanceId, mapOrWorkshopId), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> CheckAllUpdatesAsync(CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.ComponentUpdateAction, new GenericActionRequest("CheckAll", null, null), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GenericActionResponse> SyncUpdatesFromDiskAsync(CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.ComponentUpdateAction, new GenericActionRequest("SyncFromDisk", null, null), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> CheckComponentUpdateAsync(ManagedComponentKind kind, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.ComponentUpdateAction, new GenericActionRequest("CheckComponent", kind.ToString(), null), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GenericActionResponse> EnqueueComponentUpdateAsync(ManagedComponentKind kind, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.ComponentUpdateAction, new GenericActionRequest("EnqueueComponent", kind.ToString(), null), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GenericActionResponse> EnqueueGroupedUpdatesAsync(CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.ComponentUpdateAction, new GenericActionRequest("EnqueueGrouped", null, null), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GenericActionResponse> ProcessMaintenancePendingAsync(CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.MaintenanceAction, new GenericActionRequest("ProcessPending", null, null), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GenericActionResponse> CreateBackupNowAsync(CreateBackupRequest request, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.BackupAction, new GenericActionRequest("Create", null, JsonSerializer.Serialize(request, JsonOptions)), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GenericActionResponse> RunAutomationNowAsync(string taskId, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.AutomationAction, new GenericActionRequest("RunNow", taskId, null), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> UpsertAutomationTaskAsync(CS2Servers.Core.Automation.AutomationTaskDefinition task, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.AutomationAction, new GenericActionRequest("Upsert", task.Id, JsonSerializer.Serialize(task, JsonOptions)), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> SetAutomationTaskEnabledAsync(string taskId, bool enabled, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.AutomationAction, new GenericActionRequest(enabled ? "Enable" : "Disable", taskId, null), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> DeleteAutomationTaskAsync(string taskId, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.AutomationAction, new GenericActionRequest("Delete", taskId, null), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> SaveRecoveryPolicyAsync(CS2Servers.Core.Automation.AutoRecoveryPolicy policy, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.SaveRecoveryPolicy, policy, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> RetryMaintenanceAsync(string operationId, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.MaintenanceAction, new GenericActionRequest("Retry", operationId, null), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GenericActionResponse> CancelMaintenanceAsync(string operationId, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.MaintenanceAction, new GenericActionRequest("Cancel", operationId, null), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GenericActionResponse> VerifyBackupAsync(string filePath, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.BackupAction, new GenericActionRequest("Verify", filePath, null), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GenericActionResponse> DeleteBackupAsync(string filePath, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.BackupAction, new GenericActionRequest("Delete", filePath, null), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GenericActionResponse> ResetCircuitBreakerAsync(string instanceId, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.ResetCircuitBreaker, new InstanceCommandRequest(instanceId), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<AutonomousSettingsDto> SaveAutonomousSettingsAsync(AutonomousSettingsDto settings, CancellationToken token = default) =>
        client.SendAsync<AutonomousSettingsDto>(IpcCommands.SaveAutonomousSettings, settings, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> SetAutostartAsync(bool enable, string? customTaskName = null, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.SetAutostart, new GenericActionRequest(enable ? "Enable" : "Disable", customTaskName, workerExecutablePath), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> ShutdownWorkerAsync(bool stopServers, string? reason = null, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.ShutdownWorker, new ShutdownWorkerRequest(stopServers, reason), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<SelfUpdateStatusDto> GetSelfUpdateStatusAsync(CancellationToken token = default) =>
        client.SendAsync<SelfUpdateStatusDto>(IpcCommands.GetSelfUpdateStatus, null, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<SelfUpdateStatusDto> SelfUpdateStatusCommandAsync(SelfUpdateActionRequest req, CancellationToken token = default) =>
        client.SendAsync<SelfUpdateStatusDto>(IpcCommands.SelfUpdateAction, req, IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GenericActionResponse> SelfUpdateOperationCommandAsync(SelfUpdateActionRequest req, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.SelfUpdateAction, req, IpcProtocol.LongOperationTimeoutMs, token);

    public Task<SystemHealthSummaryDto> GetSystemHealthAsync(CancellationToken token = default) =>
        client.SendAsync<SystemHealthSummaryDto>(IpcCommands.GetSystemHealth, null, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<NotificationQueryResponse> GetNotificationsAsync(NotificationQueryRequest? query = null, CancellationToken token = default) =>
        client.SendAsync<NotificationQueryResponse>(IpcCommands.GetNotifications, query ?? new NotificationQueryRequest(), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> SendNotificationActionAsync(NotificationActionRequest req, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.NotificationAction, req, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<UnifiedHistoryQueryResponse> QueryUnifiedHistoryAsync(UnifiedHistoryQueryRequest? query = null, CancellationToken token = default) =>
        client.SendAsync<UnifiedHistoryQueryResponse>(IpcCommands.QueryUnifiedHistory, query ?? new UnifiedHistoryQueryRequest(), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<HistoryExportResponse> ExportUnifiedHistoryAsync(HistoryExportRequest req, CancellationToken token = default) =>
        client.SendAsync<HistoryExportResponse>(IpcCommands.ExportUnifiedHistory, req, IpcProtocol.LongOperationTimeoutMs, token);

    public Task<GovernanceSettingsDto> GetGovernanceSettingsAsync(CancellationToken token = default) =>
        client.SendAsync<GovernanceSettingsDto>(IpcCommands.GetGovernanceSettings, null, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GovernanceSettingsDto> SaveGovernanceSettingsAsync(GovernanceSettingsDto settings, string? newPlaintextWebhookUrl = null, CancellationToken token = default) =>
        client.SendAsync<GovernanceSettingsDto>(
            IpcCommands.SaveGovernanceSettings,
            new GenericActionRequest(
                newPlaintextWebhookUrl is null ? "Save" : "SaveWithWebhook",
                newPlaintextWebhookUrl,
                JsonSerializer.Serialize(settings, JsonOptions)),
            IpcProtocol.DefaultRequestTimeoutMs,
            token);

    public Task<AutonomousProfilePreviewDto> PreviewAutonomousProfileAsync(AutonomousOperationProfile profile, CancellationToken token = default) =>
        client.SendAsync<AutonomousProfilePreviewDto>(IpcCommands.PreviewAutonomousProfile, new ApplyAutonomousProfileRequest(profile, false), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<AutonomousProfilePreviewDto> ApplyAutonomousProfileAsync(ApplyAutonomousProfileRequest req, CancellationToken token = default) =>
        client.SendAsync<AutonomousProfilePreviewDto>(IpcCommands.ApplyAutonomousProfile, req, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<CentralDiagnosticsReportDto> GetCentralDiagnosticsAsync(CancellationToken token = default) =>
        client.SendAsync<CentralDiagnosticsReportDto>(IpcCommands.GetCentralDiagnostics, null, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> TestExternalAlertChannelAsync(CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.TestExternalAlertChannel, null, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GovernanceSettingsDto> SetAutomationPauseAsync(bool paused, string? reason = null, CancellationToken token = default) =>
        client.SendAsync<GovernanceSettingsDto>(IpcCommands.SetAutomationPause, new AutomationPauseRequest(paused, reason), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<GenericActionResponse> ConfirmPendingMaintenanceAsync(string? operationId = null, CancellationToken token = default) =>
        client.SendAsync<GenericActionResponse>(IpcCommands.ConfirmPendingMaintenance, new ConfirmPendingMaintenanceRequest(operationId), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<SiteIntegrationsSnapshotDto> GetSiteIntegrationsAsync(CancellationToken token = default) =>
        client.SendAsync<SiteIntegrationsSnapshotDto>(IpcCommands.GetSiteIntegrations, null, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<SiteSyncActionResultDto> SaveSiteIntegrationAsync(SaveSiteIntegrationRequest request, CancellationToken token = default) =>
        client.SendAsync<SiteSyncActionResultDto>(IpcCommands.SaveSiteIntegration, request, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<SiteSyncActionResultDto> DeleteSiteIntegrationAsync(string siteId, CancellationToken token = default) =>
        client.SendAsync<SiteSyncActionResultDto>(IpcCommands.DeleteSiteIntegration, new SiteIntegrationActionRequest(siteId), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<SiteSyncActionResultDto> SetSiteIntegrationPausedAsync(string siteId, bool paused, CancellationToken token = default) =>
        client.SendAsync<SiteSyncActionResultDto>(IpcCommands.SetSiteIntegrationPaused, new SiteIntegrationActionRequest(siteId, paused), IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<SiteSyncActionResultDto> TestSiteIntegrationAsync(string siteId, CancellationToken token = default) =>
        client.SendAsync<SiteSyncActionResultDto>(IpcCommands.TestSiteIntegration, new SiteIntegrationActionRequest(siteId), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<SiteSyncActionResultDto> SyncSiteIntegrationNowAsync(string siteId, CancellationToken token = default) =>
        client.SendAsync<SiteSyncActionResultDto>(IpcCommands.SyncSiteIntegrationNow, new SiteIntegrationActionRequest(siteId), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<SiteSyncActionResultDto> RecoverSiteIntegrationSyncAsync(string siteId, CancellationToken token = default) =>
        client.SendAsync<SiteSyncActionResultDto>(IpcCommands.RecoverSiteIntegrationSync, new SiteIntegrationActionRequest(siteId), IpcProtocol.LongOperationTimeoutMs, token);

    public Task<AutomaticRetakeSnapshotDto> GetAutomaticRetakeSnapshotAsync(CancellationToken token = default) =>
        client.SendAsync<AutomaticRetakeSnapshotDto>(IpcCommands.GetAutomaticRetakeSnapshot, null, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<AutomaticRetakeActionResultDto> SaveAutomaticRetakeConfigAsync(SaveAutomaticRetakeConfigRequest request, CancellationToken token = default) =>
        client.SendAsync<AutomaticRetakeActionResultDto>(IpcCommands.SaveAutomaticRetakeConfig, request, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<RetakeValidationResultDto> ValidateAutomaticRetakeConfigAsync(SaveAutomaticRetakeConfigRequest request, CancellationToken token = default) =>
        client.SendAsync<RetakeValidationResultDto>(IpcCommands.ValidateAutomaticRetakeConfig, request, IpcProtocol.DefaultRequestTimeoutMs, token);

    public Task<AutomaticRetakeActionResultDto> ExecuteAutomaticRetakeActionAsync(AutomaticRetakeActionRequest request, CancellationToken token = default) =>
        client.SendAsync<AutomaticRetakeActionResultDto>(IpcCommands.ExecuteAutomaticRetakeAction, request, IpcProtocol.LongOperationTimeoutMs, token);

    public async Task<bool> StartOrRestartWorkerProcessAsync(bool restartIfRunning, CancellationToken token = default)
    {
        var settings = await new AutonomousSettingsStore(profileDirectory).LoadAsync(token).ConfigureAwait(false);
        bool useWatchdog = settings.RecoverWorkerAfterFailure;
        return restartIfRunning
            ? await RestartWorkerInternalAsync(useWatchdog, token).ConfigureAwait(false)
            : await client.EnsureWorkerRunningAsync(workerExecutablePath, useWatchdog, token).ConfigureAwait(false);
    }

    private async Task<bool> RestartWorkerInternalAsync(bool useWatchdog, CancellationToken token)
    {
        if (await client.TryPingAsync(700, token).ConfigureAwait(false) is not null)
        {
            await ShutdownWorkerAsync(stopServers: false, "Reinício administrativo do Worker", token).ConfigureAwait(false);
            var waitStop = DateTimeOffset.UtcNow.AddSeconds(8);
            while (DateTimeOffset.UtcNow < waitStop && !token.IsCancellationRequested)
            {
                if (WorkerSingleInstanceGuard.TryReadActiveLockMetadata(profileDirectory) is null)
                    break;
                await Task.Delay(150, token).ConfigureAwait(false);
            }
        }
        return await client.EnsureWorkerRunningAsync(workerExecutablePath, useWatchdog, token).ConfigureAwait(false);
    }

    public static InstanceRuntimeSnapshot ToRuntimeSnapshot(InstanceRuntimeDto dto)
    {
        _ = Enum.TryParse<InstanceLifecycleState>(dto.State, ignoreCase: true, out var state);
        Guid? runId = Guid.TryParse(dto.RunId, out var parsed) ? parsed : null;
        return new InstanceRuntimeSnapshot(
            dto.InstanceId,
            state,
            dto.StatusLabel,
            dto.Message,
            runId,
            dto.Generation,
            dto.ProcessId,
            dto.StartedAtUtc,
            dto.ConfirmedPort,
            dto.ConfirmedSlots,
            dto.IsIdentityConfirmed,
            dto.HasSlotMismatch,
            dto.State == nameof(InstanceLifecycleState.Failed) ? dto.Message : null);
    }

    public static InstanceObservationSnapshot ToObservationSnapshot(InstanceObservationDto dto)
    {
        _ = Enum.TryParse<ObservationConfidence>(dto.CpuConfidence, ignoreCase: true, out var cpuConf);
        _ = Enum.TryParse<ObservationConfidence>(dto.MemoryConfidence, ignoreCase: true, out var memConf);
        var uptime = dto.UptimeSeconds is double secs ? TimeSpan.FromSeconds(secs) : (TimeSpan?)null;
        var uptimeConf = uptime.HasValue ? ObservationConfidence.Confirmed : ObservationConfidence.Unknown;

        int maxSlots = dto.MaxPlayers ?? 12;
        var playerObs = dto.ConnectedPlayers is int count
            ? new PlayerCountObservation(count, maxSlots, ObservationConfidence.Confirmed, $"{count} / {maxSlots} (confirmado)")
            : new PlayerCountObservation(null, maxSlots, ObservationConfidence.Unknown, $"Desconhecido / {maxSlots}");

        string rconText = dto.RconResponsive switch
        {
            true => "Confirmado",
            false => "Sem resposta",
            null => "Sem verificação"
        };

        return new InstanceObservationSnapshot(
            dto.InstanceId,
            uptime,
            uptimeConf,
            dto.CpuPercent,
            cpuConf,
            dto.PrivateMemoryMb,
            memConf,
            playerObs,
            dto.WorkingSetMb,
            dto.ConfirmedMap,
            string.IsNullOrWhiteSpace(dto.ConfirmedMap) ? ObservationConfidence.Unknown : ObservationConfidence.Confirmed,
            rconText);
    }

    public static T? DeserializePayload<T>(string? json) =>
        string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, JsonOptions);

    private void OnIpcEventReceived(IpcEventEnvelope evt)
    {
        EventReceived?.Invoke(evt);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        await client.DisposeAsync().ConfigureAwait(false);
    }
}
