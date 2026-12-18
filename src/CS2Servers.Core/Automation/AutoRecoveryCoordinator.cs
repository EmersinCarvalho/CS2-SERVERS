using System.Collections.Concurrent;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Automation;

public sealed class AutoRecoveryCoordinator : IDisposable
{
    private readonly InstanceLifecycleManager lifecycle;
    private readonly Func<string, InstanceLaunchProfile?> resolveProfile;
    private readonly Func<bool> isProfileModeActive;
    private readonly TimeProvider timeProvider;
    private readonly object sync = new();

    private readonly Dictionary<string, AutoRecoveryPolicy> policies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AutoRecoveryRuntimeState> states = new(StringComparer.Ordinal);
    private readonly HashSet<string> intentionalStops = new(StringComparer.Ordinal);
    private readonly HashSet<string> processHadStarted = new(StringComparer.Ordinal);
    private readonly HashSet<string> suspendedForMaintenance = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ITimer> pendingTimers = new(StringComparer.Ordinal);
    private bool disposed;

    public event Action<AutoRecoveryRuntimeState>? StateChanged;
    public event Action<AutomationHistoryEntry>? RecoveryEventRecorded;

    public AutoRecoveryCoordinator(
        InstanceLifecycleManager lifecycle,
        Func<string, InstanceLaunchProfile?> resolveProfile,
        Func<bool> isProfileModeActive,
        TimeProvider? timeProvider = null)
    {
        this.lifecycle = lifecycle;
        this.resolveProfile = resolveProfile;
        this.isProfileModeActive = isProfileModeActive;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.lifecycle.SnapshotChanged += OnSnapshotChanged;
    }

    public void LoadPolicies(IEnumerable<AutoRecoveryPolicy> loaded)
    {
        lock (sync)
        {
            policies.Clear();
            foreach (var p in loaded)
                policies[p.InstanceId] = p;
        }
    }

    public IReadOnlyList<AutoRecoveryPolicy> GetPoliciesSnapshot()
    {
        lock (sync) return policies.Values.OrderBy(p => p.InstanceId, StringComparer.Ordinal).ToArray();
    }

    public AutoRecoveryPolicy GetPolicy(string instanceId)
    {
        lock (sync)
        {
            return policies.TryGetValue(instanceId, out var p)
                ? p
                : new AutoRecoveryPolicy(instanceId, false, 10, 3, 15, true, false);
        }
    }

    public IReadOnlyList<AutoRecoveryRuntimeState> GetRuntimeStatesSnapshot()
    {
        lock (sync) return states.Values.OrderBy(s => s.InstanceId, StringComparer.Ordinal).ToArray();
    }

    public AutoRecoveryPolicy SetPolicy(AutoRecoveryPolicy policy)
    {
        var normalized = policy with
        {
            RestartDelaySeconds = Math.Clamp(policy.RestartDelaySeconds, 1, 3600),
            MaxAttempts = Math.Clamp(policy.MaxAttempts, 1, 20),
            FailureWindowMinutes = Math.Clamp(policy.FailureWindowMinutes, 1, 1440)
        };

        AutoRecoveryRuntimeState? nextState = null;
        lock (sync)
        {
            policies[normalized.InstanceId] = normalized;
            if (!normalized.Enabled && pendingTimers.Remove(normalized.InstanceId, out var timer))
            {
                timer.Dispose();
                nextState = new AutoRecoveryRuntimeState(
                    normalized.InstanceId, 0, null, null, normalized.IsCircuitBroken,
                    "Recuperação automática desativada.", timeProvider.GetUtcNow());
                states[normalized.InstanceId] = nextState;
            }
        }
        if (nextState is not null) StateChanged?.Invoke(nextState);
        return normalized;
    }

    public void ResetCircuitBreaker(string instanceId)
    {
        AutoRecoveryRuntimeState? updated = null;
        lock (sync)
        {
            if (policies.TryGetValue(instanceId, out var p))
                policies[instanceId] = p with { IsCircuitBroken = false };

            updated = new AutoRecoveryRuntimeState(
                instanceId, 0, null, null, false,
                "Bloqueio de recuperação rearmado manualmente.", timeProvider.GetUtcNow());
            states[instanceId] = updated;
        }
        if (updated is not null) StateChanged?.Invoke(updated);
    }

    public void MarkIntentionalStop(string instanceId)
    {
        ITimer? timerToDispose = null;
        AutoRecoveryRuntimeState? cleared = null;
        lock (sync)
        {
            intentionalStops.Add(instanceId);
            if (pendingTimers.Remove(instanceId, out timerToDispose))
            {
                cleared = new AutoRecoveryRuntimeState(
                    instanceId,
                    states.TryGetValue(instanceId, out var prev) ? prev.AttemptsInWindow : 0,
                    prev?.WindowStartUtc,
                    null,
                    prev?.IsCircuitBroken ?? false,
                    "Recuperação cancelada por paragem intencional.",
                    timeProvider.GetUtcNow());
                states[instanceId] = cleared;
            }
        }
        timerToDispose?.Dispose();
        if (cleared is not null) StateChanged?.Invoke(cleared);
    }

    public bool IsSuspendedForMaintenance(string instanceId)
    {
        lock (sync) return suspendedForMaintenance.Contains(instanceId);
    }

    public void SuspendForMaintenance(IEnumerable<string> instanceIds, string reason)
    {
        var toDispose = new List<ITimer>();
        var emitted = new List<AutoRecoveryRuntimeState>();
        DateTimeOffset now = timeProvider.GetUtcNow();

        lock (sync)
        {
            foreach (string id in instanceIds)
            {
                suspendedForMaintenance.Add(id);
                if (pendingTimers.Remove(id, out var t))
                    toDispose.Add(t);

                states.TryGetValue(id, out var prev);
                var st = new AutoRecoveryRuntimeState(
                    id,
                    prev?.AttemptsInWindow ?? 0,
                    prev?.WindowStartUtc,
                    null,
                    prev?.IsCircuitBroken ?? false,
                    string.IsNullOrWhiteSpace(reason) ? "Suspensa durante manutenção coordenada." : reason,
                    now);
                states[id] = st;
                emitted.Add(st);
            }
        }

        foreach (var t in toDispose) t.Dispose();
        foreach (var st in emitted) StateChanged?.Invoke(st);
    }

    public void ResumeAfterMaintenance(IEnumerable<string> instanceIds)
    {
        var emitted = new List<AutoRecoveryRuntimeState>();
        DateTimeOffset now = timeProvider.GetUtcNow();

        lock (sync)
        {
            foreach (string id in instanceIds)
            {
                if (!suspendedForMaintenance.Remove(id))
                    continue;
                states.TryGetValue(id, out var prev);
                var st = new AutoRecoveryRuntimeState(
                    id,
                    prev?.AttemptsInWindow ?? 0,
                    prev?.WindowStartUtc,
                    null,
                    prev?.IsCircuitBroken ?? false,
                    "Monitorização de recuperação retomada após manutenção.",
                    now);
                states[id] = st;
                emitted.Add(st);
            }
        }

        foreach (var st in emitted) StateChanged?.Invoke(st);
    }

    private void OnSnapshotChanged(InstanceRuntimeSnapshot snap)
    {
        if (disposed || !isProfileModeActive()) return;

        string id = snap.InstanceId;
        if (snap.State is InstanceLifecycleState.StartRequested)
        {
            lock (sync) intentionalStops.Remove(id);
            return;
        }

        if (snap.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready)
        {
            lock (sync)
            {
                intentionalStops.Remove(id);
                if (snap.IsIdentityConfirmed)
                    processHadStarted.Add(id);
            }
            return;
        }

        if (snap.State == InstanceLifecycleState.Stopping)
        {
            lock (sync) intentionalStops.Add(id);
            return;
        }

        if (snap.State is InstanceLifecycleState.Stopped or InstanceLifecycleState.ExternalConflict)
        {
            ITimer? toDispose = null;
            lock (sync)
            {
                intentionalStops.Remove(id);
                processHadStarted.Remove(id);
                pendingTimers.Remove(id, out toDispose);
            }
            toDispose?.Dispose();
            return;
        }

        if (snap.State == InstanceLifecycleState.Failed)
        {
            HandleFailure(snap);
        }
    }

    private void HandleFailure(InstanceRuntimeSnapshot snap)
    {
        string id = snap.InstanceId;
        DateTimeOffset now = timeProvider.GetUtcNow();
        AutoRecoveryRuntimeState? emittedState = null;
        AutomationHistoryEntry? historyEvent = null;

        lock (sync)
        {
            bool wasIntentional = intentionalStops.Remove(id);
            bool hadProcess = processHadStarted.Remove(id);

            if (wasIntentional || !hadProcess || suspendedForMaintenance.Contains(id))
                return;

            if (!policies.TryGetValue(id, out var policy) || !policy.Enabled)
                return;

            if (policy.IsCircuitBroken)
            {
                emittedState = new AutoRecoveryRuntimeState(
                    id, policy.MaxAttempts, now, null, true,
                    "Recuperação bloqueada por falhas consecutivas anteriores.", now);
                states[id] = emittedState;
                return;
            }

            if (pendingTimers.ContainsKey(id))
                return;

            states.TryGetValue(id, out var prev);
            int attempts = prev?.AttemptsInWindow ?? 0;
            DateTimeOffset windowStart = prev?.WindowStartUtc ?? now;
            if (now - windowStart > TimeSpan.FromMinutes(policy.FailureWindowMinutes))
            {
                attempts = 0;
                windowStart = now;
            }

            attempts++;
            if (attempts > policy.MaxAttempts)
            {
                policies[id] = policy with { IsCircuitBroken = true };
                emittedState = new AutoRecoveryRuntimeState(
                    id, policy.MaxAttempts, windowStart, null, true,
                    $"Bloqueio automático ativado após {policy.MaxAttempts} falhas em {policy.FailureWindowMinutes} min.", now);
                states[id] = emittedState;
                historyEvent = new AutomationHistoryEntry(
                    Guid.NewGuid().ToString("N"),
                    "auto-recovery",
                    "Recuperação automática",
                    AutomationKind.ServerRestart,
                    id,
                    now,
                    now,
                    AutomationExecutionStatus.Failed,
                    emittedState.StatusMessage);
            }
            else
            {
                int delaySeconds = policy.RestartDelaySeconds * (policy.UseProgressiveBackoff ? attempts : 1);
                DateTimeOffset targetUtc = now.AddSeconds(delaySeconds);
                emittedState = new AutoRecoveryRuntimeState(
                    id, attempts, windowStart, targetUtc, false,
                    $"Reinício automático #{attempts}/{policy.MaxAttempts} agendado em {delaySeconds}s.", now);
                states[id] = emittedState;

                var timer = timeProvider.CreateTimer(_ => _ = ExecuteRecoveryAsync(id, attempts), null, TimeSpan.FromSeconds(delaySeconds), Timeout.InfiniteTimeSpan);
                pendingTimers[id] = timer;
            }
        }

        if (emittedState is not null) StateChanged?.Invoke(emittedState);
        if (historyEvent is not null) RecoveryEventRecorded?.Invoke(historyEvent);
    }

    private async Task ExecuteRecoveryAsync(string instanceId, int attemptNumber)
    {
        ITimer? finishedTimer = null;
        bool aborted = false;
        lock (sync)
        {
            if (pendingTimers.Remove(instanceId, out finishedTimer))
            {
                if (disposed || !isProfileModeActive() || intentionalStops.Contains(instanceId))
                    aborted = true;
            }
            else
            {
                return;
            }
        }
        finishedTimer.Dispose();
        if (aborted) return;

        DateTimeOffset started = timeProvider.GetUtcNow();
        var profile = resolveProfile(instanceId);
        if (profile is null)
        {
            var errState = new AutoRecoveryRuntimeState(instanceId, attemptNumber, started, null, false, "Perfil da instância não encontrado para recuperação.", started);
            lock (sync) states[instanceId] = errState;
            StateChanged?.Invoke(errState);
            return;
        }

        try
        {
            var snap = await lifecycle.StartAsync(profile);
            bool ok = snap.State is InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.Ready;
            var finished = timeProvider.GetUtcNow();
            var nextState = new AutoRecoveryRuntimeState(
                instanceId, attemptNumber,
                states.TryGetValue(instanceId, out var prev) ? prev.WindowStartUtc : started,
                null, false,
                ok ? $"Recuperação #{attemptNumber} iniciada (PID {snap.ProcessId})." : $"Recuperação #{attemptNumber} falhou: {snap.Message}",
                finished);
            lock (sync) states[instanceId] = nextState;
            StateChanged?.Invoke(nextState);
            RecoveryEventRecorded?.Invoke(new AutomationHistoryEntry(
                Guid.NewGuid().ToString("N"),
                "auto-recovery",
                "Recuperação automática",
                AutomationKind.ServerRestart,
                instanceId,
                started,
                finished,
                ok ? AutomationExecutionStatus.Succeeded : AutomationExecutionStatus.Failed,
                nextState.StatusMessage));
        }
        catch (Exception ex)
        {
            var finished = timeProvider.GetUtcNow();
            var err = new AutoRecoveryRuntimeState(instanceId, attemptNumber, started, null, false, ex.Message, finished);
            lock (sync) states[instanceId] = err;
            StateChanged?.Invoke(err);
            RecoveryEventRecorded?.Invoke(new AutomationHistoryEntry(
                Guid.NewGuid().ToString("N"),
                "auto-recovery",
                "Recuperação automática",
                AutomationKind.ServerRestart,
                instanceId,
                started,
                finished,
                AutomationExecutionStatus.Failed,
                ex.Message));
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifecycle.SnapshotChanged -= OnSnapshotChanged;
        List<ITimer> toDispose;
        lock (sync)
        {
            toDispose = pendingTimers.Values.ToList();
            pendingTimers.Clear();
        }
        foreach (var t in toDispose) t.Dispose();
    }
}
