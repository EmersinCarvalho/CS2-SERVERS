using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Automation;

public sealed partial class AutomationSchedulerService : IAsyncDisposable
{
    public static readonly TimeSpan DefaultTickInterval = TimeSpan.FromSeconds(15);

    [GeneratedRegex(@"""public""\s*\{[^{}]*?""buildid""\s*""(\d+)""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex PublicBuildIdRegex();

    private readonly AutomationStore store;
    private readonly AutoRecoveryCoordinator autoRecovery;
    private readonly InstanceLifecycleManager lifecycle;
    private readonly Func<Installation?> resolveInstallation;
    private readonly Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles;
    private readonly Func<bool> isProfileModeActive;
    private readonly RconService? rconService;
    private readonly FrameworkManagerService? frameworkService;
    private readonly SteamWorkshopService? workshopService;
    private readonly BackupService? backupService;
    private readonly Func<Installation, CancellationToken, Task<(bool UpdateAvailable, string? LatestBuildId, string Message)>>? checkCs2UpdateFunc;
    private readonly TimeProvider timeProvider;
    private readonly TimeZoneInfo timeZone;
    private readonly IProcessRunner processRunner;
    private readonly MaintenanceOrchestratorService? orchestrator;
    private readonly Func<bool>? isAutomationPaused;
    private readonly Func<CS2Servers.Contracts.AutonomousOperationProfile>? getOperationProfile;

    private readonly SemaphoreSlim stateGate = new(1, 1);
    private readonly SemaphoreSlim maintenanceGate = new(1, 1);
    private readonly object snapshotSync = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> instanceActionGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> runningCts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> runningExecutions = new(StringComparer.Ordinal);

    private SemaphoreSlim GetInstanceActionGate(string instanceId) =>
        instanceActionGates.GetOrAdd(instanceId, _ => new SemaphoreSlim(1, 1));
    private readonly List<AutomationTaskDefinition> tasks = [];
    private readonly List<AutomationHistoryEntry> history = [];

    private ITimer? centralTimer;
    private DateTimeOffset lastTickUtc;
    private bool initialized;
    private bool disposed;
    private int periodicTickBusy;

    public bool IsInitialized => initialized;

    public event Action? TasksChanged;
    public event Action? HistoryChanged;
    public event Action? RunningTasksChanged;
    public event Func<CancellationToken, Task>? PeriodicTickAsync;

    public AutomationSchedulerService(
        AutomationStore store,
        AutoRecoveryCoordinator autoRecovery,
        InstanceLifecycleManager lifecycle,
        Func<Installation?> resolveInstallation,
        Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles,
        Func<bool> isProfileModeActive,
        RconService? rconService = null,
        FrameworkManagerService? frameworkService = null,
        SteamWorkshopService? workshopService = null,
        Func<Installation, CancellationToken, Task<(bool UpdateAvailable, string? LatestBuildId, string Message)>>? checkCs2UpdateFunc = null,
        TimeProvider? timeProvider = null,
        TimeZoneInfo? timeZone = null,
        IProcessRunner? processRunner = null,
        BackupService? backupService = null,
        MaintenanceOrchestratorService? orchestrator = null,
        Func<bool>? isAutomationPaused = null,
        Func<CS2Servers.Contracts.AutonomousOperationProfile>? getOperationProfile = null)
    {
        this.store = store;
        this.autoRecovery = autoRecovery;
        this.lifecycle = lifecycle;
        this.resolveInstallation = resolveInstallation;
        this.resolveProfiles = resolveProfiles;
        this.isProfileModeActive = isProfileModeActive;
        this.rconService = rconService;
        this.frameworkService = frameworkService;
        this.workshopService = workshopService;
        this.backupService = backupService;
        this.checkCs2UpdateFunc = checkCs2UpdateFunc;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.timeZone = timeZone ?? TimeZoneInfo.Local;
        this.processRunner = processRunner ?? new ProcessRunner();
        this.orchestrator = orchestrator;
        this.isAutomationPaused = isAutomationPaused;
        this.getOperationProfile = getOperationProfile;

        this.autoRecovery.RecoveryEventRecorded += OnRecoveryEventRecorded;
        this.autoRecovery.StateChanged += OnRecoveryStateChanged;
    }

    public async Task InitializeAsync(bool startTimer = true, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        DateTimeOffset now = timeProvider.GetUtcNow();
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (initialized) return;
            var doc = await store.LoadAsync(token).ConfigureAwait(false);
            lock (snapshotSync)
            {
                tasks.Clear();
                tasks.AddRange(doc.Tasks);
                history.Clear();
                history.AddRange(doc.History.TakeLast(AutomationStore.MaxHistoryEntries));
                autoRecovery.LoadPolicies(doc.RecoveryPolicies);

                for (int i = 0; i < tasks.Count; i++)
                {
                    if (tasks[i].IsEnabled && tasks[i].NextRunUtc is null)
                        tasks[i] = tasks[i] with { NextRunUtc = ScheduleCalculator.ComputeNextRunUtc(tasks[i], now, timeZone) };
                }
            }

            await PersistLockedAsync(token).ConfigureAwait(false);
            lastTickUtc = now;
            initialized = true;
        }
        finally
        {
            stateGate.Release();
        }

        TasksChanged?.Invoke();
        HistoryChanged?.Invoke();

        if (isProfileModeActive())
            await EvaluateDueTasksAsync(isStartupOrTimeJump: true, token).ConfigureAwait(false);

        if (startTimer && !disposed)
            centralTimer ??= timeProvider.CreateTimer(_ => _ = OnTimerTickAsync(), null, DefaultTickInterval, DefaultTickInterval);
    }

    public IReadOnlyList<AutomationTaskDefinition> GetTasksSnapshot()
    {
        lock (snapshotSync) return tasks.ToArray();
    }

    public IReadOnlyList<AutomationHistoryEntry> GetHistorySnapshot()
    {
        lock (snapshotSync) return history.ToArray();
    }

    public IReadOnlySet<string> GetRunningTaskIdsSnapshot() =>
        new HashSet<string>(runningCts.Keys, StringComparer.Ordinal);

    public async Task<AutomationTaskDefinition> UpsertTaskAsync(AutomationTaskDefinition task, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateTaskDefinition(task);

        DateTimeOffset now = timeProvider.GetUtcNow();
        AutomationTaskDefinition normalized = task with
        {
            Id = string.IsNullOrWhiteSpace(task.Id) ? Guid.NewGuid().ToString("N")[..10] : task.Id.Trim(),
            Name = task.Name.Trim(),
            IntervalMinutes = Math.Clamp(task.IntervalMinutes, 1, 525600),
            WarnBeforeRestartSeconds = Math.Clamp(task.WarnBeforeRestartSeconds, 0, 300),
            NextRunUtc = task.IsEnabled ? ScheduleCalculator.ComputeNextRunUtc(task, now, timeZone) : null
        };

        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (snapshotSync)
            {
                int idx = tasks.FindIndex(t => t.Id == normalized.Id);
                if (idx >= 0)
                    tasks[idx] = normalized;
                else
                    tasks.Add(normalized);
            }
            await PersistLockedAsync(token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }

        TasksChanged?.Invoke();
        return normalized;
    }

    public async Task<AutomationTaskDefinition?> DuplicateTaskAsync(string taskId, CancellationToken token = default)
    {
        AutomationTaskDefinition? existing;
        lock (snapshotSync) existing = tasks.FirstOrDefault(t => t.Id == taskId);

        if (existing is null) return null;

        var copy = existing with
        {
            Id = Guid.NewGuid().ToString("N")[..10],
            Name = $"{existing.Name} (cópia)",
            IsEnabled = false,
            LastRunUtc = null,
            NextRunUtc = null,
            LastStatus = null,
            LastMessage = null
        };
        return await UpsertTaskAsync(copy, token).ConfigureAwait(false);
    }

    public async Task<bool> DeleteTaskAsync(string taskId, CancellationToken token = default)
    {
        CancelTaskExecution(taskId);
        bool removed;
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (snapshotSync) removed = tasks.RemoveAll(t => t.Id == taskId) > 0;
            if (removed) await PersistLockedAsync(token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
        if (removed) TasksChanged?.Invoke();
        return removed;
    }

    public async Task<AutomationTaskDefinition?> SetTaskEnabledAsync(string taskId, bool enabled, CancellationToken token = default)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        AutomationTaskDefinition? updated = null;
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (snapshotSync)
            {
                int idx = tasks.FindIndex(t => t.Id == taskId);
                if (idx < 0) return null;
                var current = tasks[idx];
                updated = current with
                {
                    IsEnabled = enabled,
                    NextRunUtc = enabled ? ScheduleCalculator.ComputeNextRunUtc(current with { IsEnabled = true }, now, timeZone) : null
                };
                tasks[idx] = updated;
            }
            await PersistLockedAsync(token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
        TasksChanged?.Invoke();
        return updated;
    }

    public async Task SetRecoveryPolicyAsync(AutoRecoveryPolicy policy, CancellationToken token = default)
    {
        autoRecovery.SetPolicy(policy);
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try { await PersistLockedAsync(token).ConfigureAwait(false); }
        finally { stateGate.Release(); }
    }

    public async Task ResetRecoveryCircuitBreakerAsync(string instanceId, CancellationToken token = default)
    {
        autoRecovery.ResetCircuitBreaker(instanceId);
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try { await PersistLockedAsync(token).ConfigureAwait(false); }
        finally { stateGate.Release(); }
    }

    public bool CancelTaskExecution(string taskId)
    {
        if (runningCts.TryGetValue(taskId, out var cts))
        {
            try { cts.Cancel(); return true; }
            catch (ObjectDisposedException) { return false; }
        }
        return false;
    }

    public async Task NotifyTimeOrSystemResumeAsync(CancellationToken token = default)
    {
        if (disposed || !initialized) return;
        await EvaluateDueTasksAsync(isStartupOrTimeJump: true, token);
    }

    public async Task<AutomationHistoryEntry> RunTaskNowAsync(string taskId, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        AutomationTaskDefinition? task;
        lock (snapshotSync) task = tasks.FirstOrDefault(t => t.Id == taskId);

        if (task is null)
            throw new InvalidOperationException("Tarefa não encontrada.");

        return await ExecuteTaskInternalAsync(task, isScheduledRun: false, token).ConfigureAwait(false);
    }

    public async Task EvaluateDueTasksAsync(bool isStartupOrTimeJump = false, CancellationToken token = default)
    {
        if (disposed || !initialized) return;
        if (isAutomationPaused?.Invoke() == true) return;
        if (getOperationProfile?.Invoke() == CS2Servers.Contracts.AutonomousOperationProfile.Manual) return;

        DateTimeOffset now = timeProvider.GetUtcNow();
        TimeSpan delta = now - lastTickUtc;
        bool timeJumpDetected = isStartupOrTimeJump || delta < TimeSpan.Zero || delta > DefaultTickInterval + TimeSpan.FromMinutes(2);
        lastTickUtc = now;

        List<(AutomationTaskDefinition Task, bool WasMissed)> toRun = [];
        List<(string TaskId, string Name, AutomationKind Kind, DateTimeOffset DueAt, string Target)> missedLogs = [];

        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            bool modified = false;
            lock (snapshotSync)
            {
                for (int i = 0; i < tasks.Count; i++)
                {
                    var task = tasks[i];
                    if (!task.IsEnabled) continue;

                    var eval = ScheduleCalculator.EvaluateDue(task, now, timeJumpDetected, timeZone);
                    if (eval.NextRunUtc != task.NextRunUtc)
                    {
                        tasks[i] = task with { NextRunUtc = eval.NextRunUtc };
                        task = tasks[i];
                        modified = true;
                    }

                    if (eval.ShouldRunNow)
                    {
                        if (runningCts.ContainsKey(task.Id))
                            continue;

                        if (tasks[i].LastRunUtc is DateTimeOffset lastRun && Math.Abs((now - lastRun).TotalSeconds) < 1)
                            continue;

                        toRun.Add((task, eval.WasMissed));
                    }
                    else if (eval.WasMissed)
                    {
                        missedLogs.Add((task.Id, task.Name, task.Kind, now, DescribeTarget(task)));
                        tasks[i] = task with
                        {
                            LastStatus = AutomationExecutionStatus.SkippedOrDeferred,
                            LastMessage = "Execução perdida durante indisponibilidade e ignorada conforme política."
                        };
                        modified = true;
                    }
                }

                foreach (var m in missedLogs)
                {
                    AppendHistoryLocked(new AutomationHistoryEntry(
                        Guid.NewGuid().ToString("N"),
                        m.TaskId,
                        m.Name,
                        m.Kind,
                        m.Target,
                        m.DueAt,
                        m.DueAt,
                        AutomationExecutionStatus.SkippedOrDeferred,
                        "Execução perdida durante indisponibilidade e ignorada conforme política."));
                    modified = true;
                }
            }

            if (modified)
                await PersistLockedAsync(token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }

        if (missedLogs.Count > 0)
        {
            TasksChanged?.Invoke();
            HistoryChanged?.Invoke();
        }

        if (toRun.Count == 0) return;

        var executionTasks = toRun.Select(item => ExecuteTaskInternalAsync(item.Task, isScheduledRun: true, token));
        await Task.WhenAll(executionTasks);
    }

    private async Task OnTimerTickAsync()
    {
        if (disposed) return;
        try { await EvaluateDueTasksAsync(false, CancellationToken.None); }
        catch { }

        if (disposed) return;
        var handler = PeriodicTickAsync;
        if (Interlocked.CompareExchange(ref periodicTickBusy, 1, 0) == 0)
        {
            try
            {
                if (handler is not null)
                    await handler(CancellationToken.None);
                if (!disposed && orchestrator is not null)
                    await orchestrator.ProcessPendingAsync(CancellationToken.None);
            }
            catch { }
            finally { Interlocked.Exchange(ref periodicTickBusy, 0); }
        }
    }

    private async Task<AutomationHistoryEntry> ExecuteTaskInternalAsync(
        AutomationTaskDefinition task,
        bool isScheduledRun,
        CancellationToken outerToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        if (!runningCts.TryAdd(task.Id, cts))
        {
            DateTimeOffset skippedNow = timeProvider.GetUtcNow();
            var skipped = new AutomationHistoryEntry(
                Guid.NewGuid().ToString("N"),
                task.Id,
                task.Name,
                task.Kind,
                DescribeTarget(task),
                skippedNow,
                skippedNow,
                AutomationExecutionStatus.SkippedOrDeferred,
                "Execução ignorada: esta tarefa já está em andamento.");
            await RecordResultAsync(task.Id, isScheduledRun, skipped);
            return skipped;
        }

        DateTimeOffset started = timeProvider.GetUtcNow();
        AutomationExecutionStatus status;
        string message;
        var currentTask = TrackExecutionAsync();
        runningExecutions[task.Id] = currentTask;
        return await currentTask;

        async Task<AutomationHistoryEntry> TrackExecutionAsync()
        {
            try
            {
                RunningTasksChanged?.Invoke();
                try
                {
                    if (!isProfileModeActive())
                    {
                        status = AutomationExecutionStatus.SkippedOrDeferred;
                        message = "Modo de demonstração ativo: automatizações reais bloqueadas.";
                    }
                    else
                    {
                        (status, message) = await DispatchTaskAsync(task, cts.Token);
                    }
                }
                catch (OperationCanceledException)
                {
                    status = AutomationExecutionStatus.Cancelled;
                    message = "Execução cancelada pelo utilizador ou encerramento do gestor.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                {
                    status = AutomationExecutionStatus.Failed;
                    message = SanitizeMessage(ex.Message);
                }
                finally
                {
                    runningCts.TryRemove(task.Id, out _);
                    RunningTasksChanged?.Invoke();
                }

                DateTimeOffset finished = timeProvider.GetUtcNow();
                var entry = new AutomationHistoryEntry(
                    Guid.NewGuid().ToString("N"),
                    task.Id,
                    task.Name,
                    task.Kind,
                    DescribeTarget(task),
                    started,
                    finished,
                    status,
                    SanitizeMessage(message));

                await RecordResultAsync(task.Id, isScheduledRun, entry);
                return entry;
            }
            finally
            {
                runningExecutions.TryRemove(task.Id, out _);
            }
        }
    }

    private async Task<(AutomationExecutionStatus Status, string Message)> DispatchTaskAsync(
        AutomationTaskDefinition task,
        CancellationToken token)
    {
        if (task.Kind is AutomationKind.UpdateCs2Base or AutomationKind.CleanOldLogs)
        {
            var inst = resolveInstallation();
            if (inst is not null)
            {
                var (safeBase, safety) = BasePathSafetyValidator.ValidateForAutomaticWrite(inst.Root);
                if (!safeBase)
                    return (AutomationExecutionStatus.SkippedOrDeferred, safety.Message);
            }
        }

        return task.Kind switch
        {
            AutomationKind.ServerStart => await RunServerActionAsync(task, ServerAction.Start, token),
            AutomationKind.ServerStop => await RunServerActionAsync(task, ServerAction.Stop, token),
            AutomationKind.ServerRestart => await RunServerActionAsync(task, ServerAction.Restart, token),
            AutomationKind.ServerRestartIfEmpty => await RunRestartIfEmptyAsync(task, token),
            AutomationKind.CheckCs2Updates => await RunCheckCs2UpdatesAsync(token),
            AutomationKind.UpdateCs2Base => await RunUpdateCs2BaseAsync(task, token),
            AutomationKind.CheckExtensionsUpdates => await RunCheckExtensionsUpdatesAsync(token),
            AutomationKind.CheckWorkshopUpdates => await RunCheckWorkshopUpdatesAsync(token),
            AutomationKind.CleanOldLogs => await RunCleanOldLogsAsync(task, token),
            AutomationKind.CreateBackup => await RunCreateBackupAsync(task, token),
            AutomationKind.RconCommand => await RunRconTaskAsync(task, RconAction.Custom, token),
            AutomationKind.RconSayMessage => await RunRconTaskAsync(task, RconAction.Say, token),
            AutomationKind.RconChangeMap => await RunRconTaskAsync(task, RconAction.ChangeMap, token),
            AutomationKind.RconExecCfg => await RunRconTaskAsync(task, RconAction.ExecCfg, token),
            _ => (AutomationExecutionStatus.Failed, $"Tipo de automatização não suportado: {task.Kind}")
        };
    }

    private enum ServerAction { Start, Stop, Restart }
    private enum RconAction { Custom, Say, ChangeMap, ExecCfg }

    private IReadOnlyList<InstanceLaunchProfile> ResolveTargetProfiles(AutomationTaskDefinition task)
    {
        var all = resolveProfiles();
        if (task.TargetScope == AutomationTargetScope.SharedBase || task.TargetInstanceIds.Count == 0)
            return all;

        var selected = new HashSet<string>(task.TargetInstanceIds, StringComparer.Ordinal);
        return all.Where(p => selected.Contains(p.Instance.Id)).ToArray();
    }

    private async Task<(AutomationExecutionStatus, string)> RunServerActionAsync(
        AutomationTaskDefinition task,
        ServerAction action,
        CancellationToken token)
    {
        var targets = ResolveTargetProfiles(task);
        if (targets.Count == 0)
            return (AutomationExecutionStatus.SkippedOrDeferred, "Nenhuma instância válida selecionada.");

        if (action == ServerAction.Restart && orchestrator is not null && resolveInstallation() is { } restartInst && !string.IsNullOrWhiteSpace(restartInst.BaseDirectory))
        {
            try
            {
                return await orchestrator.ExecuteCoordinatedActionAsync(
                    new MaintenanceOperationRequest(
                        MaintenanceOperationKind.ScheduledRestart,
                        MaintenanceOperationOrigin.Automatic,
                        task.Name,
                        restartInst.BaseDirectory,
                        targets.Select(t => t.Instance.Id).ToArray(),
                        ForceAuthorization: true),
                    async (_, ctx, ct) =>
                    {
                        await ctx.ReportStateAsync(MaintenanceOperationState.RestartingServers, "A reiniciar instâncias", null, null, ct).ConfigureAwait(false);
                        int restartedCount = 0;
                        var restartMsgs = new List<string>();
                        foreach (var prof in targets)
                        {
                            if (!ctx.PreviouslyActiveInstanceIds.Contains(prof.Instance.Id, StringComparer.Ordinal))
                                continue;
                            var rSnap = await lifecycle.StartAsync(prof, ct).ConfigureAwait(false);
                            if (rSnap.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
                            {
                                restartedCount++;
                                restartMsgs.Add($"{prof.Instance.Id}: reiniciado");
                            }
                            else
                            {
                                restartMsgs.Add($"{prof.Instance.Id}: falha ({rSnap.Message})");
                            }
                        }

                        var st = restartedCount == ctx.PreviouslyActiveInstanceIds.Count
                            ? AutomationExecutionStatus.Succeeded
                            : AutomationExecutionStatus.Failed;
                        string msg = restartMsgs.Count > 0 ? string.Join(" | ", restartMsgs) : "Nenhuma instância ativa para reiniciar.";
                        return ((st, msg), new MaintenanceHandlerResult(st == AutomationExecutionStatus.Succeeded, msg));
                    },
                    token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                return (AutomationExecutionStatus.SkippedOrDeferred, ex.Message);
            }
        }

        int ok = 0;
        int deferred = 0;
        int failed = 0;
        var notes = new List<string>();
        foreach (var profile in targets)
        {
            token.ThrowIfCancellationRequested();
            string id = profile.Instance.Id;
            var actionGate = GetInstanceActionGate(id);
            if (!await actionGate.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false))
            {
                deferred++;
                notes.Add($"{id}: operação anterior ainda em curso (adiado)");
                continue;
            }

            try
            {
                var snap = lifecycle.GetSnapshot(id);
                if (snap.State == InstanceLifecycleState.ExternalConflict)
                {
                    failed++;
                    notes.Add($"{id}: conflito externo (não assumido)");
                    continue;
                }

                switch (action)
                {
                    case ServerAction.Start:
                        if (snap.State is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated)
                        {
                            ok++;
                            notes.Add($"{id}: já ativo");
                        }
                        else
                        {
                            var res = await lifecycle.StartAsync(profile, token).ConfigureAwait(false);
                            if (res.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
                            {
                                ok++;
                                notes.Add($"{id}: arrancado");
                            }
                            else
                            {
                                failed++;
                                notes.Add($"{id}: falha ({res.Message})");
                            }
                        }
                        break;

                    case ServerAction.Stop:
                        autoRecovery.MarkIntentionalStop(id);
                        await lifecycle.StopAsync(id, token).ConfigureAwait(false);
                        ok++;
                        notes.Add($"{id}: parado");
                        break;

                    case ServerAction.Restart:
                        autoRecovery.MarkIntentionalStop(id);
                        var r = await lifecycle.RestartAsync(profile, token).ConfigureAwait(false);
                        if (r.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
                        {
                            ok++;
                            notes.Add($"{id}: reiniciado");
                        }
                        else
                        {
                            failed++;
                            notes.Add($"{id}: falha ({r.Message})");
                        }
                        break;
                }
            }
            finally
            {
                actionGate.Release();
            }
        }

        var status = ok == targets.Count
            ? AutomationExecutionStatus.Succeeded
            : ok == 0 && deferred > 0 && failed == 0
                ? AutomationExecutionStatus.SkippedOrDeferred
                : ok > 0 && failed == 0
                    ? AutomationExecutionStatus.Succeeded
                    : AutomationExecutionStatus.Failed;
        return (status, string.Join(" | ", notes));
    }

    private async Task<(AutomationExecutionStatus, string)> RunRestartIfEmptyAsync(
        AutomationTaskDefinition task,
        CancellationToken token)
    {
        var targets = ResolveTargetProfiles(task);
        if (targets.Count == 0)
            return (AutomationExecutionStatus.SkippedOrDeferred, "Nenhuma instância válida selecionada.");
        if (rconService is null)
            return (AutomationExecutionStatus.SkippedOrDeferred, "RCON indisponível para confirmar ausência de jogadores.");

        if (orchestrator is not null && resolveInstallation() is { } restartEmptyInst && !string.IsNullOrWhiteSpace(restartEmptyInst.BaseDirectory))
        {
            try
            {
                return await orchestrator.ExecuteCoordinatedActionAsync(
                    new MaintenanceOperationRequest(
                        MaintenanceOperationKind.ScheduledRestart,
                        MaintenanceOperationOrigin.Automatic,
                        task.Name,
                        restartEmptyInst.BaseDirectory,
                        targets.Select(t => t.Instance.Id).ToArray(),
                        ForceAuthorization: !task.DelayIfPlayersConnected),
                    async (_, ctx, ct) =>
                    {
                        await ctx.ReportStateAsync(MaintenanceOperationState.RestartingServers, "A reiniciar instâncias vazias confirmadas", null, null, ct).ConfigureAwait(false);
                        int restartedEmpty = 0;
                        var msgs = new List<string>();
                        foreach (var prof in targets)
                        {
                            if (!ctx.PreviouslyActiveInstanceIds.Contains(prof.Instance.Id, StringComparer.Ordinal))
                                continue;
                            var rSnap = await lifecycle.StartAsync(prof, ct).ConfigureAwait(false);
                            if (rSnap.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
                            {
                                restartedEmpty++;
                                msgs.Add($"{prof.Instance.Id}: reiniciado sem jogadores");
                            }
                            else
                            {
                                msgs.Add($"{prof.Instance.Id}: falha ao reiniciar ({rSnap.Message})");
                            }
                        }
                        var st = restartedEmpty == ctx.PreviouslyActiveInstanceIds.Count
                            ? AutomationExecutionStatus.Succeeded
                            : AutomationExecutionStatus.Failed;
                        string msg = msgs.Count > 0 ? string.Join(" | ", msgs) : "Nenhuma instância ativa selecionada.";
                        return ((st, msg), new MaintenanceHandlerResult(st == AutomationExecutionStatus.Succeeded, msg));
                    },
                    token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                return (AutomationExecutionStatus.SkippedOrDeferred, ex.Message);
            }
        }

        int restarted = 0;
        int deferred = 0;
        var notes = new List<string>();

        foreach (var profile in targets)
        {
            token.ThrowIfCancellationRequested();
            string id = profile.Instance.Id;
            var actionGate = GetInstanceActionGate(id);
            if (!await actionGate.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false))
            {
                deferred++;
                notes.Add($"{id}: operação anterior ainda em curso (adiado)");
                continue;
            }

            try
            {
                var snap = lifecycle.GetSnapshot(id);
                if (snap.State != InstanceLifecycleState.Ready)
                {
                    deferred++;
                    notes.Add($"{id}: estado {snap.State} (adiado)");
                    continue;
                }

                Guid? initialRunId = snap.RunId;
                long initialGeneration = snap.Generation;

                var query = await rconService.QueryPlayersAsync(id, profile.Instance.Port, token).ConfigureAwait(false);
                if (!query.IsParsed)
                {
                    deferred++;
                    notes.Add($"{id}: contagem não confirmada (adiado)");
                    continue;
                }

                int humanCount = query.Players.Count(p => !p.IsBot);
                if (humanCount > 0)
                {
                    deferred++;
                    notes.Add($"{id}: {humanCount} jogador(es) humano(s) ligado(s) (adiado)");
                    continue;
                }

                var recheck = lifecycle.GetSnapshot(id);
                if (recheck.State != InstanceLifecycleState.Ready || recheck.RunId != initialRunId || recheck.Generation != initialGeneration)
                {
                    deferred++;
                    notes.Add($"{id}: execução alterada durante verificação (adiado)");
                    continue;
                }

                autoRecovery.MarkIntentionalStop(id);
                var restartedSnap = await lifecycle.RestartAsync(profile, token).ConfigureAwait(false);
                if (restartedSnap.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
                {
                    restarted++;
                    notes.Add($"{id}: reiniciado sem jogadores");
                }
                else
                {
                    notes.Add($"{id}: falha ao reiniciar ({restartedSnap.Message})");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                deferred++;
                notes.Add($"{id}: falha ao consultar jogadores ({ex.Message})");
            }
            finally
            {
                actionGate.Release();
            }
        }

        if (restarted > 0 && deferred == 0)
            return (AutomationExecutionStatus.Succeeded, string.Join(" | ", notes));
        if (restarted == 0 && deferred > 0)
            return (AutomationExecutionStatus.SkippedOrDeferred, string.Join(" | ", notes));
        return (restarted > 0 ? AutomationExecutionStatus.Succeeded : AutomationExecutionStatus.Failed, string.Join(" | ", notes));
    }

    private async Task<(AutomationExecutionStatus, string)> RunCheckCs2UpdatesAsync(CancellationToken token)
    {
        var installation = resolveInstallation();
        if (installation is null)
            return (AutomationExecutionStatus.Failed, "Base CS2 V2 não configurada.");

        await maintenanceGate.WaitAsync(token);
        try
        {
            var result = checkCs2UpdateFunc is not null
                ? await checkCs2UpdateFunc(installation, token)
                : await DefaultCheckCs2UpdateAsync(installation, token);
            return (AutomationExecutionStatus.Succeeded, result.Message);
        }
        finally
        {
            maintenanceGate.Release();
        }
    }

    private async Task<(AutomationExecutionStatus, string)> RunUpdateCs2BaseAsync(
        AutomationTaskDefinition task,
        CancellationToken token)
    {
        if (!task.AllowAutomaticInstall)
            return (AutomationExecutionStatus.SkippedOrDeferred, "Atualização automática da base CS2 não autorizada (AllowAutomaticInstall=false).");

        var installation = resolveInstallation();
        if (installation is null)
            return (AutomationExecutionStatus.Failed, "Base CS2 V2 não configurada.");

        if (orchestrator is not null)
        {
            var preInspect = await installation.InspectAsync(token).ConfigureAwait(false);
            if (!preInspect.SteamCmdPresent)
                return (AutomationExecutionStatus.Failed, "SteamCMD não encontrado na instalação V2.");

            if (checkCs2UpdateFunc is not null)
            {
                var check = await checkCs2UpdateFunc(installation, token).ConfigureAwait(false);
                if (!check.UpdateAvailable)
                    return (AutomationExecutionStatus.Succeeded, check.Message);
            }

            try
            {
                return await orchestrator.ExecuteCoordinatedActionAsync(
                    new MaintenanceOperationRequest(
                        MaintenanceOperationKind.Cs2BaseUpdate,
                        MaintenanceOperationOrigin.Automatic,
                        task.Name,
                        installation.BaseDirectory,
                        resolveProfiles().Select(p => p.Instance.Id).ToArray(),
                        ForceAuthorization: !task.DelayIfPlayersConnected),
                    async (_, ctx, ct) =>
                    {
                        var stoppedProfiles = resolveProfiles()
                            .Where(p => ctx.PreviouslyActiveInstanceIds.Contains(p.Instance.Id, StringComparer.Ordinal))
                            .ToArray();

                        if (backupService is not null)
                        {
                            await ctx.ReportStateAsync(MaintenanceOperationState.BackingUp, "Ponto de recuperação pré-CS2", null, null, ct).ConfigureAwait(false);
                            try
                            {
                                await backupService.CreateRecoveryPointAsync("Pré-atualização CS2", BackupComponents.DefaultFull, null, ct).ConfigureAwait(false);
                            }
                            catch (IOException ex)
                            {
                                await ctx.ReportStateAsync(MaintenanceOperationState.RestartingServers, "A reiniciar após falha no backup pré-CS2", null, null, CancellationToken.None).ConfigureAwait(false);
                                foreach (var p in stoppedProfiles)
                                {
                                    try { await lifecycle.StartAsync(p, CancellationToken.None).ConfigureAwait(false); }
                                    catch { }
                                }
                                string deferMsg = $"Atualização adiada: falha ao criar ponto de recuperação ({ex.Message}).";
                                return ((AutomationExecutionStatus.SkippedOrDeferred, deferMsg), new MaintenanceHandlerResult(false, deferMsg, RequiresRecovery: false));
                            }
                        }

                        string csgoDir = Path.Combine(installation.BaseDirectory, "game", "csgo");
                        string giPath = Path.Combine(csgoDir, "gameinfo.gi");
                        bool metamodInstalled = FrameworkManagerService.IsGameInfoConfigured(giPath)
                            || File.Exists(Path.Combine(csgoDir, "addons", "metamod.vdf"))
                            || File.Exists(Path.Combine(csgoDir, "addons", "metamod", "bin", "win64", "metamod.2.cs2.dll"));

                        var installResult = await installation.InstallAsync(null, ct).ConfigureAwait(false);
                        if (!string.Equals(installResult.Status, "Concluída", StringComparison.Ordinal))
                        {
                            string fail = $"Atualização falhou ou foi cancelada: {installResult.Message}";
                            return ((AutomationExecutionStatus.Failed, fail), new MaintenanceHandlerResult(false, fail));
                        }

                        var postInspect = await installation.InspectAsync(ct).ConfigureAwait(false);
                        if (!postInspect.IsBaseVerified)
                        {
                            string fail = "Atualização terminou, mas a verificação de integridade da base CS2 falhou.";
                            return ((AutomationExecutionStatus.Failed, fail), new MaintenanceHandlerResult(false, fail, RequiresRecovery: true));
                        }

                        if (metamodInstalled && !FrameworkManagerService.IsGameInfoConfigured(giPath))
                            FrameworkManagerService.EnsureGameInfoConfigured(giPath);

                        await ctx.ReportStateAsync(MaintenanceOperationState.RestartingServers, "A reiniciar instâncias ativas", null, null, CancellationToken.None).ConfigureAwait(false);
                        int restarted = 0;
                        var restartNotes = new List<string>();
                        foreach (var p in stoppedProfiles)
                        {
                            var snap = await lifecycle.StartAsync(p, ct).ConfigureAwait(false);
                            if (snap.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
                                restarted++;
                            else
                                restartNotes.Add($"{p.Instance.Id}: {snap.Message}");
                        }

                        if (restartNotes.Count > 0)
                        {
                            string rFail = $"Base CS2 verificada (Build {postInspect.BuildId ?? "?"}), mas falha ao reiniciar: {string.Join("; ", restartNotes)}";
                            return ((AutomationExecutionStatus.Failed, rFail), new MaintenanceHandlerResult(false, rFail));
                        }

                        string summary = $"Base CS2 atualizada/verificada (Build {preInspect.BuildId ?? "?"} -> {postInspect.BuildId ?? "?"}). {restarted}/{stoppedProfiles.Length} instância(s) reiniciada(s).";
                        return ((AutomationExecutionStatus.Succeeded, summary), new MaintenanceHandlerResult(true, summary));
                    },
                    token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                return (AutomationExecutionStatus.SkippedOrDeferred, ex.Message);
            }
        }

        await maintenanceGate.WaitAsync(token);
        try
        {
            var preInspect = await installation.InspectAsync(token);
            if (!preInspect.SteamCmdPresent)
                return (AutomationExecutionStatus.Failed, "SteamCMD não encontrado na instalação V2.");

            if (checkCs2UpdateFunc is not null)
            {
                var check = await checkCs2UpdateFunc(installation, token);
                if (!check.UpdateAvailable)
                    return (AutomationExecutionStatus.Succeeded, check.Message);
            }

            var allProfiles = resolveProfiles();
            var externalConflicts = allProfiles
                .Where(p => lifecycle.GetSnapshot(p.Instance.Id).State == InstanceLifecycleState.ExternalConflict)
                .ToArray();
            if (externalConflicts.Length > 0)
                return (AutomationExecutionStatus.SkippedOrDeferred, $"Atualização adiada: conflito de processo externo em {externalConflicts[0].Instance.Id}.");

            var activeProfiles = allProfiles
                .Where(p => lifecycle.GetSnapshot(p.Instance.Id).State is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.StartRequested)
                .ToArray();

            if (activeProfiles.Length > 0 && task.DelayIfPlayersConnected)
            {
                if (rconService is null)
                    return (AutomationExecutionStatus.SkippedOrDeferred, "Atualização adiada: RCON indisponível para confirmar ausência de jogadores em instâncias ativas.");

                foreach (var p in activeProfiles)
                {
                    token.ThrowIfCancellationRequested();
                    var snap = lifecycle.GetSnapshot(p.Instance.Id);
                    if (snap.State != InstanceLifecycleState.Ready)
                        return (AutomationExecutionStatus.SkippedOrDeferred, $"Atualização adiada: instância {p.Instance.Id} em arranque.");

                    try
                    {
                        var players = await rconService.QueryPlayersAsync(p.Instance.Id, p.Instance.Port, token);
                        int humanCount = players.Players.Count(pl => !pl.IsBot);
                        if (!players.IsParsed || humanCount > 0)
                        {
                            string why = !players.IsParsed
                                ? "estado de jogadores não confirmado"
                                : $"{humanCount} jogador(es) humano(s) ligado(s)";
                            return (AutomationExecutionStatus.SkippedOrDeferred, $"Atualização adiada: {p.Instance.Id} tem {why}.");
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                        return (AutomationExecutionStatus.SkippedOrDeferred, $"Atualização adiada: falha RCON em {p.Instance.Id} ({ex.Message}).");
                    }
                }
            }

            int warnedCount = 0;
            if (activeProfiles.Length > 0 && task.WarnBeforeRestartSeconds > 0 && rconService is not null)
            {
                foreach (var p in activeProfiles)
                {
                    if (lifecycle.GetSnapshot(p.Instance.Id).State != InstanceLifecycleState.Ready) continue;
                    try
                    {
                        string warn = RconCommandBuilder.BuildSay($"Manutenção CS2 em {task.WarnBeforeRestartSeconds}s: servidor será reiniciado.");
                        await rconService.SendCommandAsync(p.Instance.Id, p.Instance.Port, warn, token).ConfigureAwait(false);
                        warnedCount++;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }

                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(task.WarnBeforeRestartSeconds, 1, 300)), timeProvider, token).ConfigureAwait(false);
            }

            var stoppedProfiles = new List<InstanceLaunchProfile>();
            foreach (var p in activeProfiles)
            {
                token.ThrowIfCancellationRequested();
                autoRecovery.MarkIntentionalStop(p.Instance.Id);
                await lifecycle.StopAsync(p.Instance.Id, token).ConfigureAwait(false);
                stoppedProfiles.Add(p);
            }

            if (backupService is not null)
            {
                try
                {
                    await backupService.CreateRecoveryPointAsync("Pré-atualização CS2", BackupComponents.DefaultFull, null, token).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    foreach (var p in stoppedProfiles)
                    {
                        try { await lifecycle.StartAsync(p, CancellationToken.None).ConfigureAwait(false); }
                        catch { }
                    }
                    return (AutomationExecutionStatus.SkippedOrDeferred, $"Atualização adiada: falha ao criar ponto de recuperação pré-atualização ({ex.Message}).");
                }
            }

            string csgoDir = Path.Combine(installation.BaseDirectory, "game", "csgo");
            string giPath = Path.Combine(csgoDir, "gameinfo.gi");
            bool metamodInstalled = FrameworkManagerService.IsGameInfoConfigured(giPath)
                || File.Exists(Path.Combine(csgoDir, "addons", "metamod.vdf"))
                || File.Exists(Path.Combine(csgoDir, "addons", "metamod", "bin", "win64", "metamod.2.cs2.dll"));

            var installResult = await installation.InstallAsync(null, token);
            if (!string.Equals(installResult.Status, "Concluída", StringComparison.Ordinal))
                return (AutomationExecutionStatus.Failed, $"Atualização falhou ou foi cancelada: {installResult.Message}");

            var postInspect = await installation.InspectAsync(token);
            if (!postInspect.IsBaseVerified)
                return (AutomationExecutionStatus.Failed, "Atualização terminou, mas a verificação de integridade da base CS2 falhou.");

            if (metamodInstalled && !FrameworkManagerService.IsGameInfoConfigured(giPath))
                FrameworkManagerService.EnsureGameInfoConfigured(giPath);

            int restarted = 0;
            var restartNotes = new List<string>();
            foreach (var p in stoppedProfiles)
            {
                token.ThrowIfCancellationRequested();
                var snap = await lifecycle.StartAsync(p, token);
                if (snap.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
                    restarted++;
                else
                    restartNotes.Add($"{p.Instance.Id}: {snap.Message}");
            }

            if (restartNotes.Count > 0)
                return (AutomationExecutionStatus.Failed, $"Base CS2 verificada (Build {postInspect.BuildId ?? "?"}), mas falha ao reiniciar instância(s): {string.Join("; ", restartNotes)}");

            bool sameBuild = !string.IsNullOrWhiteSpace(preInspect.BuildId)
                && string.Equals(preInspect.BuildId, postInspect.BuildId, StringComparison.Ordinal);
            string warnNote = warnedCount > 0 ? $" Aviso RCON enviado a {warnedCount}/{activeProfiles.Length}." : "";
            string summary = sameBuild
                ? $"Base CS2 verificada (sem nova build; Build {postInspect.BuildId}). {restarted}/{stoppedProfiles.Count} instância(s) reiniciada(s).{warnNote}"
                : $"Base CS2 atualizada e verificada (Build {preInspect.BuildId ?? "?"} -> {postInspect.BuildId ?? "?"}). {restarted}/{stoppedProfiles.Count} instância(s) reiniciada(s).{warnNote}";
            return (AutomationExecutionStatus.Succeeded, summary);
        }
        finally
        {
            maintenanceGate.Release();
        }
    }

    private async Task<(AutomationExecutionStatus, string)> RunCheckExtensionsUpdatesAsync(CancellationToken token)
    {
        if (frameworkService is null)
            return (AutomationExecutionStatus.Failed, "Serviço de extensões indisponível.");

        var installation = resolveInstallation();
        var releases = await frameworkService.FetchLatestReleasesAsync(token);
        var statuses = await frameworkService.InspectAsync(installation, releases, token);
        var updatable = statuses
            .Where(s => s.IsInstalled && !string.IsNullOrWhiteSpace(s.AvailableVersion)
                && !string.Equals(s.InstalledVersion, s.AvailableVersion, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        string summary = updatable.Length > 0
            ? $"{updatable.Length} atualização(ões) disponível(eis): {string.Join(", ", updatable.Select(s => $"{s.DisplayName} -> {s.AvailableVersion}"))}"
            : $"Extensões verificadas ({statuses.Count}): nenhuma atualização pendente.";
        return (AutomationExecutionStatus.Succeeded, summary);
    }

    private async Task<(AutomationExecutionStatus, string)> RunCheckWorkshopUpdatesAsync(CancellationToken token)
    {
        var installation = resolveInstallation();
        if (installation is null)
            return (AutomationExecutionStatus.Failed, "Base CS2 V2 não configurada.");
        if (workshopService is null)
            return (AutomationExecutionStatus.Failed, "Serviço Workshop indisponível.");

        var lib = await workshopService.LoadLibraryAsync(installation.Root, token);
        if (lib.Count == 0)
            return (AutomationExecutionStatus.Succeeded, "Biblioteca Workshop vazia; nenhum mapa para verificar.");

        int updated = 0;
        int checkedCount = 0;
        foreach (var item in lib.Values)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var fetched = await workshopService.FetchMetadataAsync(item.WorkshopId, token);
                checkedCount++;
                var latest = fetched.FirstOrDefault(m => m.WorkshopId == item.WorkshopId);
                if (latest is not null && item.UpdatedAtUtc.HasValue && latest.UpdatedAtUtc.HasValue && latest.UpdatedAtUtc > item.UpdatedAtUtc)
                    updated++;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        return (AutomationExecutionStatus.Succeeded, $"{checkedCount}/{lib.Count} item(ns) Workshop verificados; {updated} com atualização disponível.");
    }

    private Task<(AutomationExecutionStatus, string)> RunCleanOldLogsAsync(
        AutomationTaskDefinition task,
        CancellationToken token)
    {
        var installation = resolveInstallation();
        if (installation is null)
            return Task.FromResult((AutomationExecutionStatus.Failed, "Base CS2 V2 não configurada."));

        int retentionDays = int.TryParse(task.Payload, out int parsed) ? Math.Clamp(parsed, 1, 3650) : 14;
        DateTime cutoffUtc = timeProvider.GetUtcNow().UtcDateTime.AddDays(-retentionDays);

        var targets = ResolveTargetProfiles(task);
        int deleted = 0;
        long reclaimedBytes = 0;

        foreach (var p in targets)
        {
            token.ThrowIfCancellationRequested();
            string logsDir = ServerConfigGenerator.GetInstanceLogsDirectory(installation.Root, p.Instance.Id);
            if (!Directory.Exists(logsDir)) continue;

            foreach (string file in Directory.EnumerateFiles(logsDir, "server.log.*", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                string name = Path.GetFileName(file);
                if (string.Equals(name, "server.log", StringComparison.OrdinalIgnoreCase))
                    continue;

                var info = new FileInfo(file);
                if (info.LastWriteTimeUtc < cutoffUtc)
                {
                    long len = info.Length;
                    info.Delete();
                    deleted++;
                    reclaimedBytes += len;
                }
            }
        }

        return Task.FromResult((AutomationExecutionStatus.Succeeded,
            $"Limpeza de logs concluída (retenção {retentionDays}d): {deleted} ficheiro(s) removido(s), {reclaimedBytes / 1024.0:0.0} KiB libertados."));
    }

    private sealed record ScheduledBackupPayload(
        BackupMode Mode,
        BackupComponents Components,
        string? TargetInstanceId,
        string? DestinationDirectory);

    private async Task<(AutomationExecutionStatus, string)> RunCreateBackupAsync(
        AutomationTaskDefinition task,
        CancellationToken token)
    {
        if (backupService is null)
            return (AutomationExecutionStatus.Failed, "Serviço de backups indisponível.");

        var settings = await backupService.GetSettingsAsync(token);
        BackupMode mode = BackupMode.Full;
        BackupComponents components = settings.DefaultScheduledComponents;
        string? targetId = task.TargetInstanceIds.FirstOrDefault();
        string destDir = settings.StorageDirectory;

        if (!string.IsNullOrWhiteSpace(task.Payload))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<ScheduledBackupPayload>(task.Payload);
                if (parsed is not null)
                {
                    mode = parsed.Mode;
                    components = parsed.Components == BackupComponents.None ? settings.DefaultScheduledComponents : parsed.Components;
                    targetId ??= parsed.TargetInstanceId;
                    if (!string.IsNullOrWhiteSpace(parsed.DestinationDirectory))
                        destDir = parsed.DestinationDirectory;
                }
            }
            catch (JsonException)
            {
                destDir = task.Payload.Trim();
            }
        }

        if (task.TargetScope == AutomationTargetScope.SpecificInstances && !string.IsNullOrWhiteSpace(targetId))
            mode = BackupMode.SingleInstance;

        var entry = await backupService.CreateBackupAsync(new CreateBackupRequest(
            task.Name,
            "Backup agendado automático (Etapa 11/12)",
            mode,
            components,
            BackupPortabilityMode.LocalProtected,
            targetId,
            destDir), null, token);

        int pruned = await backupService.ApplyRetentionAsync(token);
        return (AutomationExecutionStatus.Succeeded,
            $"Backup '{entry.Name}' concluído ({entry.ArchiveSizeBytes / 1024.0:0.0} KiB). Retenção removeu {pruned} antigo(s).");
    }

    private async Task<(AutomationExecutionStatus, string)> RunRconTaskAsync(
        AutomationTaskDefinition task,
        RconAction action,
        CancellationToken token)
    {
        if (rconService is null)
            return (AutomationExecutionStatus.Failed, "Serviço RCON indisponível.");

        string cmd = action switch
        {
            RconAction.Say => RconCommandBuilder.BuildSay(task.Payload ?? ""),
            RconAction.ChangeMap => RconCommandBuilder.BuildChangeMapOrWorkshop(task.Payload ?? ""),
            RconAction.ExecCfg => RconCommandBuilder.BuildExecCfg(task.Payload ?? ""),
            RconAction.Custom => BuildValidatedCustomRconCommand(task.Payload),
            _ => throw new ArgumentException("Ação RCON inválida.")
        };

        var targets = ResolveTargetProfiles(task);
        if (targets.Count == 0)
            return (AutomationExecutionStatus.SkippedOrDeferred, "Nenhuma instância alvo encontrada.");

        int sent = 0;
        int deferred = 0;
        int failed = 0;
        var notes = new List<string>();
        foreach (var p in targets)
        {
            token.ThrowIfCancellationRequested();
            var initialSnap = lifecycle.GetSnapshot(p.Instance.Id);
            if (initialSnap.State is InstanceLifecycleState.StartRequested or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Stopping)
            {
                deferred++;
                notes.Add($"{p.Instance.Id}: estado transitório ({initialSnap.State}; adiado)");
                continue;
            }
            if (initialSnap.State != InstanceLifecycleState.Ready)
            {
                failed++;
                notes.Add($"{p.Instance.Id}: não pronto ({initialSnap.State})");
                continue;
            }

            Guid? initialRunId = initialSnap.RunId;
            long initialGeneration = initialSnap.Generation;
            var actionGate = GetInstanceActionGate(p.Instance.Id);
            if (!await actionGate.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false))
            {
                deferred++;
                notes.Add($"{p.Instance.Id}: fila de ações ocupada (adiado)");
                continue;
            }

            try
            {
                var currentSnap = lifecycle.GetSnapshot(p.Instance.Id);
                if (currentSnap.RunId != initialRunId || currentSnap.Generation != initialGeneration || currentSnap.State != InstanceLifecycleState.Ready)
                {
                    deferred++;
                    notes.Add($"{p.Instance.Id}: instância reiniciou ou mudou de Generation (Generation {initialGeneration} -> {currentSnap.Generation}; comando obsoleto adiado)");
                    continue;
                }

                var resp = await rconService.SendQueuedCommandAsync(
                    p.Instance.Id,
                    p.Instance.Port,
                    cmd,
                    TimeSpan.FromSeconds(10),
                    maxQueuedWaiters: 8,
                    expectedRunId: initialRunId,
                    expectedGeneration: initialGeneration,
                    cancellationToken: token).ConfigureAwait(false);
                sent++;
                string? firstLine = resp.FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
                if (!string.IsNullOrWhiteSpace(firstLine))
                {
                    string safeSnippet = SanitizeMessage(firstLine);
                    if (safeSnippet.Length > 120) safeSnippet = safeSnippet[..120] + "…";
                    notes.Add($"{p.Instance.Id}: enviado [{safeSnippet}]");
                }
                else
                {
                    notes.Add($"{p.Instance.Id}: enviado");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (RconBusyException ex)
            {
                deferred++;
                notes.Add($"{p.Instance.Id}: adiado ({ex.Message})");
            }
            catch (RconStaleExecutionException ex)
            {
                deferred++;
                notes.Add($"{p.Instance.Id}: adiado ({ex.Message})");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failed++;
                notes.Add($"{p.Instance.Id}: erro ({ex.Message})");
            }
            finally
            {
                actionGate.Release();
            }
        }

        var status = sent > 0
            ? AutomationExecutionStatus.Succeeded
            : deferred > 0 && failed == 0
                ? AutomationExecutionStatus.SkippedOrDeferred
                : AutomationExecutionStatus.Failed;
        return (status, $"Comando '{DescribeRconAction(action)}' -> {string.Join(" | ", notes)}");
    }

    private async Task<(bool UpdateAvailable, string? LatestBuildId, string Message)> DefaultCheckCs2UpdateAsync(
        Installation installation,
        CancellationToken token)
    {
        var inspect = await installation.InspectAsync(token);
        if (!inspect.SteamCmdPresent)
            return (false, null, "SteamCMD ausente; não foi possível consultar atualizações.");

        string steamCmdExe = Path.Combine(installation.SteamDirectory, "steamcmd.exe");
        var lines = new List<string>();
        int code = await processRunner.RunAsync(
            steamCmdExe,
            installation.SteamDirectory,
            ["+login", "anonymous", "+app_info_update", "1", "+app_info_print", "730", "+quit"],
            l => lines.Add(l),
            token);

        string joined = string.Join(Environment.NewLine, lines);
        var match = PublicBuildIdRegex().Match(joined);
        if (code != 0 || !match.Success)
            return (false, null, $"Consulta SteamCMD terminou com código {code}; BuildId remoto não confirmado.");

        string remoteBuild = match.Groups[1].Value;
        bool updateAvailable = !string.Equals(remoteBuild, inspect.BuildId, StringComparison.Ordinal);
        string msg = updateAvailable
            ? $"Atualização disponível: local {inspect.BuildId ?? "desconhecido"} -> remoto {remoteBuild}."
            : $"Base CS2 atualizada (BuildId {remoteBuild}).";
        return (updateAvailable, remoteBuild, msg);
    }

    public static void ValidateTaskDefinition(AutomationTaskDefinition task)
    {
        if (string.IsNullOrWhiteSpace(task.Name))
            throw new ArgumentException("Indique um nome para a tarefa.");

        switch (task.Kind)
        {
            case AutomationKind.RconSayMessage:
                RconCommandBuilder.BuildSay(task.Payload ?? "");
                break;
            case AutomationKind.RconChangeMap:
                RconCommandBuilder.BuildChangeMapOrWorkshop(task.Payload ?? "");
                break;
            case AutomationKind.RconExecCfg:
                RconCommandBuilder.BuildExecCfg(task.Payload ?? "");
                break;
            case AutomationKind.RconCommand:
                BuildValidatedCustomRconCommand(task.Payload);
                break;
            case AutomationKind.CleanOldLogs when !string.IsNullOrWhiteSpace(task.Payload):
                if (!int.TryParse(task.Payload.Trim(), out int days) || days < 1 || days > 3650)
                    throw new ArgumentException("A retenção de logs deve ser um número entre 1 e 3650 dias.");
                break;
        }
    }

    public static string BuildValidatedCustomRconCommand(string? payload)
    {
        string clean = (payload ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\0', ' ').Trim();
        if (clean.Length == 0)
            throw new ArgumentException("Indique o comando RCON a executar.");
        if (clean.Length > 512)
            throw new ArgumentException("O comando RCON excede 512 caracteres.");
        if (RconService.ContainsBlockedCredentialMutation(clean))
            throw new ArgumentException("Alterar rcon_password ou sv_password por automatização não é permitido.");
        return clean;
    }

    private async Task RecordResultAsync(string taskId, bool isScheduledRun, AutomationHistoryEntry entry)
    {
        if (disposed) return;
        DateTimeOffset now = timeProvider.GetUtcNow();
        try
        {
            await stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            if (disposed) return;
            lock (snapshotSync)
            {
                int idx = tasks.FindIndex(t => t.Id == taskId);
                if (idx >= 0)
                {
                    var current = tasks[idx];
                    tasks[idx] = current with
                    {
                        LastRunUtc = isScheduledRun ? entry.StartedUtc : current.LastRunUtc ?? entry.StartedUtc,
                        NextRunUtc = current.IsEnabled ? ScheduleCalculator.ComputeNextRunUtc(current with { LastRunUtc = entry.StartedUtc }, now, timeZone) : null,
                        LastStatus = entry.Status,
                        LastMessage = entry.Message
                    };
                }
                AppendHistoryLocked(entry);
            }
            await PersistLockedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }

        TasksChanged?.Invoke();
        HistoryChanged?.Invoke();
    }

    private void OnRecoveryEventRecorded(AutomationHistoryEntry entry)
    {
        if (disposed) return;
        _ = AppendRecoveryHistoryAsync(entry);
    }

    private void OnRecoveryStateChanged(AutoRecoveryRuntimeState state)
    {
        if (disposed) return;
        if (state.IsCircuitBroken)
            _ = PersistPoliciesOnlyAsync();
    }

    private async Task PersistPoliciesOnlyAsync()
    {
        await stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try { await PersistLockedAsync(CancellationToken.None).ConfigureAwait(false); }
        finally { stateGate.Release(); }
    }

    private async Task AppendRecoveryHistoryAsync(AutomationHistoryEntry entry)
    {
        await stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            lock (snapshotSync)
                AppendHistoryLocked(entry with { Message = SanitizeMessage(entry.Message) });
            await PersistLockedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
        HistoryChanged?.Invoke();
    }

    private void AppendHistoryLocked(AutomationHistoryEntry entry)
    {
        history.Add(entry);
        if (history.Count > AutomationStore.MaxHistoryEntries)
            history.RemoveRange(0, history.Count - AutomationStore.MaxHistoryEntries);
    }

    private Task PersistLockedAsync(CancellationToken token)
    {
        AutomationStoreDocument doc;
        lock (snapshotSync)
            doc = new AutomationStoreDocument(1, tasks.ToArray(), autoRecovery.GetPoliciesSnapshot(), history.ToArray());
        return store.SaveAsync(doc, token);
    }

    private string DescribeTarget(AutomationTaskDefinition task) =>
        task.TargetScope == AutomationTargetScope.SharedBase || task.TargetInstanceIds.Count == 0
            ? "Base partilhada"
            : string.Join(", ", task.TargetInstanceIds);

    private static string DescribeRconAction(RconAction action) => action switch
    {
        RconAction.Say => "say",
        RconAction.ChangeMap => "changelevel",
        RconAction.ExecCfg => "exec",
        _ => "rcon"
    };

    private static string SanitizeMessage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string redacted = Regex.Replace(raw, @"(rcon_password|sv_password)\s+""?[^""\s;]+""?", "$1 [PROTEGIDO]", RegexOptions.IgnoreCase);
        return redacted.Length > 400 ? redacted[..400] + "…" : redacted;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        autoRecovery.RecoveryEventRecorded -= OnRecoveryEventRecorded;
        autoRecovery.StateChanged -= OnRecoveryStateChanged;

        if (centralTimer is not null)
        {
            await centralTimer.DisposeAsync();
            centralTimer = null;
        }

        foreach (var cts in runningCts.Values.ToArray())
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        var inFlight = runningExecutions.Values.ToArray();
        if (inFlight.Length > 0)
        {
            try { await Task.WhenAll(inFlight).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch { }
        }

        stateGate.Dispose();
        maintenanceGate.Dispose();
    }
}
