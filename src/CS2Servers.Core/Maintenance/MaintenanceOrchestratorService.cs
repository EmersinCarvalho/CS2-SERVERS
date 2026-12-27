using System.Collections.Concurrent;
using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Governance;
using CS2Servers.Core.Operations;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Maintenance;

public sealed record MaintenanceHandlerResult(
    bool Succeeded,
    string Summary,
    bool ShouldQuarantine = false,
    bool RollbackSucceeded = false,
    string? RollbackDetail = null,
    string? BackupReference = null,
    bool RequiresRecovery = false);

internal static class MaintenanceAmbientScope
{
    private static readonly AsyncLocal<AmbientLeaseInfo?> Current = new();

    internal sealed record AmbientLeaseInfo(string LeaseId, string BaseCanonicalKey, string OperationId);

    public static AmbientLeaseInfo? Active => Current.Value;

    public static IDisposable Enter(string leaseId, string baseCanonicalKey, string operationId)
    {
        var previous = Current.Value;
        Current.Value = new AmbientLeaseInfo(leaseId, baseCanonicalKey, operationId);
        return new ScopeRestore(previous);
    }

    public static IDisposable Suppress()
    {
        var previous = Current.Value;
        Current.Value = null;
        return new ScopeRestore(previous);
    }

    private sealed class ScopeRestore(AmbientLeaseInfo? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}

public sealed class MaintenanceOrchestratorService : IAsyncDisposable
{
    public const long MinimumFreeBytesRequired = 100L * 1024 * 1024;

    private sealed class ActiveBaseLease
    {
        public string LeaseId { get; } = Guid.NewGuid().ToString("N")[..12];
        public required string BaseCanonicalKey { get; init; }
        public required string OperationId { get; init; }
        public required MaintenanceOperationKind Kind { get; init; }
        public bool IsInstanceScopedOnly { get; init; }
        public HashSet<string> ScopedInstanceIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> AuthorizedStartInstanceIds { get; } = new(StringComparer.Ordinal);
        public object Sync { get; } = new();
    }

    private sealed class CompositeLockDisposable(IReadOnlyList<IDisposable> locks) : IDisposable
    {
        public void Dispose()
        {
            foreach (var l in locks)
            {
                try { l.Dispose(); } catch { }
            }
        }
    }

    private readonly string profileDirectory;
    private readonly Func<Installation?> resolveInstallation;
    private readonly Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles;
    private readonly InstanceLifecycleManager lifecycle;
    private readonly AutoRecoveryCoordinator autoRecovery;
    private readonly RconService? rconService;
    private readonly MaintenanceQueueStore store;
    private readonly Func<string, long> freeSpaceProvider;
    private readonly TimeProvider timeProvider;
    private readonly MaintenancePlayerWarningCoordinator warningCoordinator;
    private readonly Func<bool>? isAutomationPaused;
    private readonly Func<AutonomousOperationProfile>? getOperationProfile;
    private readonly Func<string, InstanceOperationPolicyDto?>? getInstancePolicy;
    private readonly Func<OperationDecisionRecord, CancellationToken, Task>? recordDecisionAsync;

    private readonly SemaphoreSlim stateGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> baseCoordinatorGates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveBaseLease> activeLeases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<MaintenanceOperationKind, Func<MaintenanceOperationRecord, MaintenanceExecutionContext, CancellationToken, Task<MaintenanceHandlerResult>>> handlers = new();
    private readonly ConcurrentDictionary<MaintenanceOperationKind, Func<MaintenanceOperationRecord, MaintenanceExecutionContext, MaintenanceHandlerResult, CancellationToken, Task<MaintenanceHandlerResult>>> postRestartValidators = new();
    private readonly CancellationTokenSource lifetimeCts = new();

    private MaintenanceStoreDocument currentDoc = new(
        MaintenanceQueueStore.CurrentSchemaVersion,
        new MaintenancePolicy(),
        [],
        [],
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    private bool initialized;
    private bool disposed;

    public event Action? StateChanged;

    public MaintenanceOrchestratorService(
        string profileDirectory,
        Func<Installation?> resolveInstallation,
        Func<IReadOnlyList<InstanceLaunchProfile>> resolveProfiles,
        InstanceLifecycleManager lifecycle,
        AutoRecoveryCoordinator autoRecovery,
        RconService? rconService = null,
        MaintenanceQueueStore? store = null,
        Func<string, long>? freeSpaceProvider = null,
        TimeProvider? timeProvider = null,
        Func<bool>? isAutomationPaused = null,
        Func<AutonomousOperationProfile>? getOperationProfile = null,
        Func<string, InstanceOperationPolicyDto?>? getInstancePolicy = null,
        Func<OperationDecisionRecord, CancellationToken, Task>? recordDecisionAsync = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        this.resolveInstallation = resolveInstallation;
        this.resolveProfiles = resolveProfiles;
        this.lifecycle = lifecycle;
        this.autoRecovery = autoRecovery;
        this.rconService = rconService;
        this.store = store ?? new MaintenanceQueueStore();
        this.freeSpaceProvider = freeSpaceProvider ?? DefaultFreeSpaceBytes;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.isAutomationPaused = isAutomationPaused;
        this.getOperationProfile = getOperationProfile;
        this.getInstancePolicy = getInstancePolicy;
        this.recordDecisionAsync = recordDecisionAsync;
        warningCoordinator = new MaintenancePlayerWarningCoordinator(rconService, this.timeProvider);
    }

    public MaintenancePlayerWarningCoordinator WarningCoordinator => warningCoordinator;
    public DateTimeOffset? GetNextMaintenanceWindowUtc() => MaintenanceWindowEvaluator.ComputeNextWindowStartUtc(timeProvider.GetUtcNow(), currentDoc.Policy);

    public (DateTimeOffset? NextUtc, string? ActiveDeferralReason, int WaitingConfirmationCount, string? WaitingConfirmationSummary) GetEffectiveScheduleSummary(DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? timeProvider.GetUtcNow();
        var doc = currentDoc;
        var waiting = doc.Queue
            .Where(q => q.State == MaintenanceOperationState.WaitingForMaintenance ||
                        (q.State == MaintenanceOperationState.Deferred &&
                         q.DeferReason?.Contains("Semiautomático", StringComparison.OrdinalIgnoreCase) == true))
            .ToArray();

        DateTimeOffset? nextRetry = doc.Queue
            .Where(q => q.NextAttemptUtc.HasValue && q.NextAttemptUtc.Value >= now && !q.State.IsTerminal())
            .OrderBy(q => q.NextAttemptUtc)
            .Select(q => q.NextAttemptUtc)
            .FirstOrDefault();

        DateTimeOffset? nextWin = MaintenanceWindowEvaluator.ComputeNextWindowStartUtc(now, doc.Policy);
        DateTimeOffset? nextUtc = (nextRetry, nextWin) switch
        {
            (DateTimeOffset r, DateTimeOffset w) => r < w ? r : w,
            (DateTimeOffset r, null) => r,
            (null, DateTimeOffset w) => w,
            _ => null
        };

        string? deferralReason = doc.Queue
            .Where(q => !string.IsNullOrWhiteSpace(q.DeferReason) && !q.State.IsTerminal())
            .OrderByDescending(q => q.CreatedUtc)
            .Select(q => q.DeferReason)
            .FirstOrDefault();

        string? waitingSummary = waiting.Length == 0
            ? null
            : waiting.Length == 1
                ? waiting[0].Title
                : $"{waiting.Length} operações aguardam confirmação ({waiting[0].Title}, ...)";

        return (nextUtc, deferralReason, waiting.Length, waitingSummary);
    }

    public MaintenanceStoreDocument GetSnapshot() => currentDoc;

    public void RegisterHandler(
        MaintenanceOperationKind kind,
        Func<MaintenanceOperationRecord, MaintenanceExecutionContext, CancellationToken, Task<MaintenanceHandlerResult>> handler)
    {
        handlers[kind] = handler;
    }

    public void RegisterPostRestartValidator(
        MaintenanceOperationKind kind,
        Func<MaintenanceOperationRecord, MaintenanceExecutionContext, MaintenanceHandlerResult, CancellationToken, Task<MaintenanceHandlerResult>> validator)
    {
        postRestartValidators[kind] = validator;
    }

    public bool IsBaseLockedForIncompatible(string? basePath, MaintenanceOperationKind candidateKind)
    {
        if (!BasePathNormalizer.TryNormalize(basePath, out var norm, out _) || norm is null)
            return false;

        if (currentDoc.BlockedBasesRequiringRecovery.ContainsKey(norm.CanonicalKey))
            return true;

        if (activeLeases.TryGetValue(norm.CanonicalKey, out var lease))
        {
            var ambient = MaintenanceAmbientScope.Active;
            if (ambient is not null &&
                string.Equals(ambient.LeaseId, lease.LeaseId, StringComparison.Ordinal) &&
                string.Equals(ambient.BaseCanonicalKey, norm.CanonicalKey, StringComparison.Ordinal))
            {
                return false;
            }

            if (!MaintenanceCompatibilityMatrix.AreCompatible(lease.Kind, lease.BaseCanonicalKey, candidateKind, norm.CanonicalKey))
                return true;
        }

        return false;
    }

    public bool IsInstanceStartBlocked(string instanceId, string? basePath = null)
    {
        string? rawBase = basePath ?? resolveInstallation()?.BaseDirectory;
        if (string.IsNullOrWhiteSpace(rawBase))
            return false;
        if (!BasePathNormalizer.TryNormalize(rawBase, out var norm, out _) || norm is null)
            return false;

        if (currentDoc.BlockedBasesRequiringRecovery.ContainsKey(norm.CanonicalKey))
            return true;

        if (activeLeases.TryGetValue(norm.CanonicalKey, out var lease))
        {
            var access = MaintenanceCompatibilityMatrix.GetAccessClass(lease.Kind);
            if (access == MaintenanceAccessClass.ExclusiveBaseWrite ||
                lease.Kind == MaintenanceOperationKind.Restore ||
                lease.Kind == MaintenanceOperationKind.ScheduledRestart)
            {
                if (lease.IsInstanceScopedOnly && !lease.ScopedInstanceIds.Contains(instanceId))
                    return false;

                lock (lease.Sync)
                {
                    if (lease.AuthorizedStartInstanceIds.Contains(instanceId))
                        return false;
                }
                return true;
            }
        }

        return false;
    }

    public async Task InitializeAndRecoverAsync(
        Func<MaintenanceOperationRecord, CancellationToken, Task<bool>>? trySafeRecoverAsync = null,
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        await stateGate.WaitAsync(token).ConfigureAwait(false);
        bool recoveredAny = false;
        try
        {
            var loaded = await store.LoadAsync(profileDirectory, token).ConfigureAwait(false);
            var queue = loaded.Queue.ToList();
            var history = loaded.History.ToList();
            var blocked = new Dictionary<string, string>(loaded.BlockedBasesRequiringRecovery, StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < queue.Count; i++)
            {
                var op = queue[i];
                if (!op.State.IsInProgress())
                    continue;

                recoveredAny = true;
                var now = timeProvider.GetUtcNow();

                if (op.State is MaintenanceOperationState.Preparing or MaintenanceOperationState.BackingUp)
                {
                    var reset = op with
                    {
                        State = MaintenanceOperationState.Pending,
                        Progress = new MaintenanceProgressInfo("Pendente (recuperado pós-encerramento)", null, "Preparação anterior interrompida; pronta para nova tentativa."),
                        DeferReason = "Operação interrompida durante preparação."
                    };
                    queue[i] = reset;
                    continue;
                }

                // Mid-execution states: StoppingServers, Applying, RestartingServers, Validating, RollingBack
                bool safeRecovered = false;
                if (trySafeRecoverAsync is not null)
                {
                    try
                    {
                        safeRecovered = await trySafeRecoverAsync(op, token).ConfigureAwait(false);
                    }
                    catch { safeRecovered = false; }
                }

                if (safeRecovered)
                {
                    var rolled = op with
                    {
                        State = MaintenanceOperationState.RolledBack,
                        CompletedUtc = now,
                        Progress = new MaintenanceProgressInfo("Revertida", 100, "Recuperação segura após encerramento inesperado."),
                        ResultSummary = "Estado anterior restaurado automaticamente após reinício do gestor."
                    };
                    queue.RemoveAt(i--);
                    history.Add(rolled);
                }
                else
                {
                    string reason = $"Operação '{op.Title}' interrompida na fase '{op.State.ToDisplayLabel()}' sem confirmação automática segura.";
                    var reqRec = op with
                    {
                        State = MaintenanceOperationState.RecoveryRequired,
                        FailureReason = reason,
                        Progress = new MaintenanceProgressInfo("Recuperação necessária", null, reason)
                    };
                    queue[i] = reqRec;
                    blocked[op.BasePathNormalized] = reason;
                }
            }

            currentDoc = new MaintenanceStoreDocument(
                MaintenanceQueueStore.CurrentSchemaVersion,
                loaded.Policy,
                queue,
                history.TakeLast(MaintenanceQueueStore.MaxHistoryEntries).ToArray(),
                blocked);
            await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
            initialized = true;
        }
        finally
        {
            stateGate.Release();
        }

        if (recoveredAny)
            using (MaintenanceAmbientScope.Suppress())
            StateChanged?.Invoke();
    }

    public async Task UpdatePolicyAsync(MaintenancePolicy policy, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await EnsureInitializedAsync(token).ConfigureAwait(false);

        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            currentDoc = currentDoc with { Policy = policy };
            await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
        using (MaintenanceAmbientScope.Suppress())
            StateChanged?.Invoke();
    }

    public async Task<MaintenanceOperationRecord> EnqueueAsync(MaintenanceOperationRequest request, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await EnsureInitializedAsync(token).ConfigureAwait(false);

        if (!BasePathNormalizer.TryNormalize(request.BasePath, out var norm, out string? normErr) || norm is null)
            throw new InvalidDataException(normErr ?? "Caminho da base CS2 inválido.");

        var now = timeProvider.GetUtcNow();
        string dedupKey = string.IsNullOrWhiteSpace(request.DeduplicationKey)
            ? $"{request.Kind}:{norm.CanonicalKey}:{string.Join(",", request.AffectedInstanceIds.OrderBy(x => x, StringComparer.Ordinal))}"
            : request.DeduplicationKey.Trim();

        MaintenanceOperationRecord result;
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            var existing = queue.FirstOrDefault(q =>
                q.DeduplicationKey.Equals(dedupKey, StringComparison.OrdinalIgnoreCase) &&
                !q.State.IsTerminal() &&
                q.State != MaintenanceOperationState.RecoveryRequired);

            if (existing is not null)
                return existing;

            bool requiresValidation = request.RequiresValidationOverride
                ?? MaintenanceCompatibilityMatrix.RequiresPostValidation(request.Kind);

            var priority = request.PriorityOverride ?? DefaultPriorityForKind(request.Kind, request.Origin);

            result = new MaintenanceOperationRecord(
                Id: Guid.NewGuid().ToString("N")[..12],
                DeduplicationKey: dedupKey,
                Kind: request.Kind,
                Origin: request.Origin,
                Title: string.IsNullOrWhiteSpace(request.Title) ? request.Kind.ToKindDisplayLabel() : request.Title.Trim(),
                BasePathNormalized: norm.CanonicalKey,
                DisplayBasePath: norm.PhysicalPath,
                AffectedInstanceIds: request.AffectedInstanceIds.Distinct(StringComparer.Ordinal).ToArray(),
                Priority: priority,
                State: MaintenanceOperationState.Pending,
                Dependencies: request.Dependencies?.ToArray() ?? [],
                CreatedUtc: now,
                StartedUtc: null,
                CompletedUtc: null,
                AttemptCount: 0,
                MaxAttempts: currentDoc.Policy.MaxAttempts,
                NextAttemptUtc: null,
                Progress: new MaintenanceProgressInfo("Pendente", null, null),
                ResultSummary: null,
                FailureReason: null,
                DeferReason: null,
                BackupReference: null,
                RecoveryReference: null,
                BatchGroupId: null,
                PreMaintenanceInstances: null,
                PayloadJson: request.PayloadJson,
                RequiresValidation: requiresValidation,
                IsInstanceScopedOnly: request.IsInstanceScopedOnly);

            queue.Add(result);
            currentDoc = currentDoc with { Queue = queue };
            await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }

        using (MaintenanceAmbientScope.Suppress())
            StateChanged?.Invoke();
        return result;
    }

    public async Task CancelOperationAsync(string operationId, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await EnsureInitializedAsync(token).ConfigureAwait(false);

        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            int idx = queue.FindIndex(q => q.Id == operationId);
            if (idx < 0) return;

            var op = queue[idx];
            if (!op.State.CanCancelSafely())
                throw new InvalidOperationException($"Não é seguro cancelar '{op.Title}' na fase atual ({op.State.ToDisplayLabel()}).");

            MaintenanceStateMachine.AssertTransition(op.State, MaintenanceOperationState.Cancelled, op.RequiresValidation);
            var cancelled = op with
            {
                State = MaintenanceOperationState.Cancelled,
                CompletedUtc = timeProvider.GetUtcNow(),
                FailureReason = "Cancelada pelo utilizador.",
                Progress = new MaintenanceProgressInfo("Cancelada", null, "Cancelada antes de modificar a base CS2.")
            };

            queue.RemoveAt(idx);
            var history = currentDoc.History.ToList();
            history.Add(cancelled);

            currentDoc = currentDoc with
            {
                Queue = queue,
                History = history.TakeLast(MaintenanceQueueStore.MaxHistoryEntries).ToArray()
            };
            await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
            warningCoordinator.CancelPendingWarnings(operationId);
        }
        finally
        {
            stateGate.Release();
        }

        using (MaintenanceAmbientScope.Suppress())
            StateChanged?.Invoke();
    }

    public async Task RetryOperationAsync(string operationId, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await EnsureInitializedAsync(token).ConfigureAwait(false);

        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            int idx = queue.FindIndex(q => q.Id == operationId);
            if (idx < 0) return;

            var op = queue[idx];
            if (op.State is not (MaintenanceOperationState.Failed or MaintenanceOperationState.Deferred or MaintenanceOperationState.RecoveryRequired))
                throw new InvalidOperationException($"A operação '{op.Title}' no estado '{op.State.ToDisplayLabel()}' não pode ser reenviada.");

            MaintenanceStateMachine.AssertTransition(op.State, MaintenanceOperationState.Pending, op.RequiresValidation);
            queue[idx] = op with
            {
                State = MaintenanceOperationState.Pending,
                NextAttemptUtc = null,
                DeferReason = null,
                FailureReason = null,
                Progress = new MaintenanceProgressInfo("Pendente", null, "Reagendada manualmente.")
            };
            currentDoc = currentDoc with { Queue = queue };
            await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }

        using (MaintenanceAmbientScope.Suppress())
            StateChanged?.Invoke();
    }

    public async Task ResolveRecoveryRequiredAsync(string operationId, string resolutionNote, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await EnsureInitializedAsync(token).ConfigureAwait(false);

        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            int idx = queue.FindIndex(q => q.Id == operationId);
            if (idx < 0) return;

            var op = queue[idx];
            if (op.State != MaintenanceOperationState.RecoveryRequired)
                return;

            MaintenanceStateMachine.AssertTransition(op.State, MaintenanceOperationState.Pending, op.RequiresValidation);
            var resolved = op with
            {
                State = MaintenanceOperationState.Pending,
                NextAttemptUtc = null,
                FailureReason = null,
                DeferReason = string.IsNullOrWhiteSpace(resolutionNote) ? "Recuperação confirmada manualmente." : resolutionNote.Trim(),
                Progress = new MaintenanceProgressInfo("Pendente", null, "Desbloqueada após resolução manual.")
            };
            queue[idx] = resolved;

            var blocked = new Dictionary<string, string>(currentDoc.BlockedBasesRequiringRecovery, StringComparer.OrdinalIgnoreCase);
            if (!queue.Any(q => q.Id != operationId && q.BasePathNormalized == op.BasePathNormalized && q.State == MaintenanceOperationState.RecoveryRequired))
                blocked.Remove(op.BasePathNormalized);

            currentDoc = currentDoc with { Queue = queue, BlockedBasesRequiringRecovery = blocked };
            await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }

        using (MaintenanceAmbientScope.Suppress())
            StateChanged?.Invoke();
    }

    public IReadOnlyList<CoordinatedMaintenanceBatch> TryBuildCompatibleBatch(DateTimeOffset? nowOverride = null)
    {
        var now = nowOverride ?? timeProvider.GetUtcNow();
        var doc = currentDoc;
        var completedIds = doc.History
            .Where(h => h.State == MaintenanceOperationState.Completed)
            .Select(h => h.Id)
            .ToHashSet(StringComparer.Ordinal);

        var runnable = doc.Queue
            .Where(op =>
                op.State is MaintenanceOperationState.Pending or MaintenanceOperationState.WaitingForMaintenance or MaintenanceOperationState.Deferred or MaintenanceOperationState.Failed &&
                op.AttemptCount < op.MaxAttempts &&
                (op.NextAttemptUtc is null || now >= op.NextAttemptUtc.Value) &&
                !doc.BlockedBasesRequiringRecovery.ContainsKey(op.BasePathNormalized) &&
                op.Dependencies.All(d => completedIds.Contains(d)))
            .OrderByDescending(op => ComputeEffectivePriority(op, doc.Policy, now))
            .ThenBy(op => op.CreatedUtc)
            .ToList();

        var batches = new List<CoordinatedMaintenanceBatch>();
        var consumed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var seed in runnable)
        {
            if (consumed.Contains(seed.Id)) continue;

            // Skip base if an incompatible lease is already active right now
            if (activeLeases.TryGetValue(seed.BasePathNormalized, out var existingLease) &&
                !MaintenanceCompatibilityMatrix.AreCompatible(existingLease.Kind, existingLease.BaseCanonicalKey, seed.Kind, seed.BasePathNormalized))
            {
                continue;
            }

            var group = new List<MaintenanceOperationRecord> { seed };
            consumed.Add(seed.Id);

            if (MaintenanceCompatibilityMatrix.IsBatchableOnSharedBase(seed.Kind))
            {
                foreach (var cand in runnable)
                {
                    if (consumed.Contains(cand.Id)) continue;
                    if (MaintenanceCompatibilityMatrix.CanGroupTogether(seed, cand))
                    {
                        group.Add(cand);
                        consumed.Add(cand.Id);
                    }
                }
            }

            var ordered = group
                .OrderBy(MaintenanceCompatibilityMatrix.GetBatchOrderingRank)
                .ThenByDescending(op => ComputeEffectivePriority(op, doc.Policy, now))
                .ToArray();

            var combinedInstances = ordered
                .SelectMany(o => o.AffectedInstanceIds)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            bool requiresStop = ordered.Any(o => MaintenanceCompatibilityMatrix.RequiresServerStop(o.Kind));

            batches.Add(new CoordinatedMaintenanceBatch(
                Guid.NewGuid().ToString("N")[..10],
                seed.BasePathNormalized,
                seed.DisplayBasePath,
                ordered,
                combinedInstances,
                requiresStop));
        }

        return batches;
    }

    public async Task<T> ExecuteCoordinatedActionAsync<T>(
        MaintenanceOperationRequest request,
        Func<MaintenanceOperationRecord, MaintenanceExecutionContext, CancellationToken, Task<(T Result, MaintenanceHandlerResult Outcome)>> action,
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await EnsureInitializedAsync(token).ConfigureAwait(false);

        if (!BasePathNormalizer.TryNormalize(request.BasePath, out var norm, out string? normErr) || norm is null)
            throw new InvalidDataException(normErr ?? "Caminho da base CS2 inválido.");

        // Check explicit reentrant maintenance scope (only when caller explicitly opts in for nested sub-operations)
        var ambient = MaintenanceAmbientScope.Active;
        if (request.AllowNestedWithinActiveLease &&
            ambient is not null &&
            activeLeases.TryGetValue(norm.CanonicalKey, out var activeOuter) &&
            string.Equals(ambient.LeaseId, activeOuter.LeaseId, StringComparison.Ordinal))
        {
            var syntheticOp = await EnqueueAsync(request with { DeduplicationKey = "nested-" + Guid.NewGuid().ToString("N")[..10] }, token).ConfigureAwait(false);
            await TransitionRecordAsync(syntheticOp.Id, MaintenanceOperationState.Preparing, "Em curso (sub-operação coordenada)", null, null, token).ConfigureAwait(false);

            var nestedCtx = new MaintenanceExecutionContext(
                syntheticOp.Id,
                norm.CanonicalKey,
                norm.PhysicalPath,
                [],
                [],
                new HashSet<string>(activeOuter.AuthorizedStartInstanceIds, StringComparer.Ordinal),
                (st, lbl, pct, dtl, ct) => TransitionRecordAsync(syntheticOp.Id, st, lbl, pct, dtl, ct),
                _ => Task.FromResult<IDisposable?>(null),
                () => ValueTask.CompletedTask);

            try
            {
                var (innerRes, outcome) = await action(syntheticOp, nestedCtx, token).ConfigureAwait(false);
                if (syntheticOp.RequiresValidation && outcome.Succeeded)
                    await TransitionRecordAsync(syntheticOp.Id, MaintenanceOperationState.Validating, "Validado no âmbito ativo", 95, outcome.Summary, CancellationToken.None).ConfigureAwait(false);
                await FinalizeRecordAsync(syntheticOp.Id, outcome, CancellationToken.None).ConfigureAwait(false);
                return innerRes;
            }
            catch (Exception ex)
            {
                await FinalizeRecordAsync(syntheticOp.Id, new MaintenanceHandlerResult(false, ex.Message), CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        // Enqueue first, then check active leases / recovery blocks immediately BEFORE waiting on base gate so incompatible concurrent ops defer fast without blocking
        var record = await EnqueueAsync(request, token).ConfigureAwait(false);

        if (currentDoc.BlockedBasesRequiringRecovery.TryGetValue(norm.CanonicalKey, out var earlyBlockReason))
        {
            await DeferRecordAsync(record.Id, $"Base CS2 bloqueada até resolução de recuperação: {earlyBlockReason}", null, token).ConfigureAwait(false);
            throw new InvalidOperationException(earlyBlockReason);
        }

        if (activeLeases.TryGetValue(norm.CanonicalKey, out var earlyClash) &&
            !AreLeasesIncompatible(earlyClash, request))
        {
            // Non-overlapping instance-scoped operation allowed concurrently with another instance's scoped op.
        }
        else if (activeLeases.TryGetValue(norm.CanonicalKey, out var earlyBlockClash) &&
            !MaintenanceCompatibilityMatrix.AreCompatible(earlyBlockClash.Kind, earlyBlockClash.BaseCanonicalKey, request.Kind, norm.CanonicalKey))
        {
            string reason = $"Operação incompatível em curso na base CS2 ('{earlyBlockClash.Kind.ToKindDisplayLabel()}').";
            await DeferRecordAsync(record.Id, reason, null, token).ConfigureAwait(false);
            throw new IOException(reason);
        }

        var gate = baseCoordinatorGates.GetOrAdd(norm.CanonicalKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Re-check compatibility inside gate in case another compatible/exclusive caller entered simultaneously
            if (currentDoc.BlockedBasesRequiringRecovery.TryGetValue(norm.CanonicalKey, out var blockedReason))
            {
                await DeferRecordAsync(record.Id, $"Base CS2 bloqueada até resolução de recuperação: {blockedReason}", null, token).ConfigureAwait(false);
                throw new InvalidOperationException(blockedReason);
            }

            if (activeLeases.TryGetValue(norm.CanonicalKey, out var clashLease) &&
                !MaintenanceCompatibilityMatrix.AreCompatible(clashLease.Kind, clashLease.BaseCanonicalKey, request.Kind, norm.CanonicalKey))
            {
                string reason = $"Operação incompatível em curso na base CS2 ('{clashLease.Kind.ToKindDisplayLabel()}').";
                await DeferRecordAsync(record.Id, reason, null, token).ConfigureAwait(false);
                throw new IOException(reason);
            }

            bool requiresStop = MaintenanceCompatibilityMatrix.RequiresServerStop(request.Kind);
            var (canProceed, deferReason, affectedProfiles, snapshots) = await EvaluatePreMaintenanceAsync(
                norm.CanonicalKey,
                norm.PhysicalPath,
                request,
                requiresStop,
                token).ConfigureAwait(false);

            if (!canProceed)
            {
                await DeferRecordAsync(record.Id, deferReason ?? "Condições de manutenção não satisfeitas.", null, token).ConfigureAwait(false);
                throw new InvalidOperationException(deferReason ?? "Operação adiada pelas políticas de manutenção.");
            }

            // Create logical lease BEFORE stopping servers and retain it until Validating/RolledBack finishes!
            var lease = new ActiveBaseLease
            {
                BaseCanonicalKey = norm.CanonicalKey,
                OperationId = record.Id,
                Kind = request.Kind,
                IsInstanceScopedOnly = request.IsInstanceScopedOnly && request.AffectedInstanceIds.Count > 0
            };
            if (lease.IsInstanceScopedOnly)
            {
                foreach (string scopedId in request.AffectedInstanceIds)
                    lease.ScopedInstanceIds.Add(scopedId);
            }

            if (!activeLeases.TryAdd(norm.CanonicalKey, lease))
                throw new IOException("Base CS2 já possui outra manutenção exclusiva em curso.");

            List<InstanceLaunchProfile> stoppedActive = [];
            var suspendedIds = affectedProfiles.Select(p => p.Instance.Id).ToArray();
            using var ambientScope = MaintenanceAmbientScope.Enter(lease.LeaseId, norm.CanonicalKey, record.Id);

            try
            {
                await TransitionWithPreSnapshotsAsync(record.Id, MaintenanceOperationState.Preparing, "A preparar manutenção", null, null, snapshots, token).ConfigureAwait(false);

                if (requiresStop)
                {
                    autoRecovery.SuspendForMaintenance(suspendedIds, $"Manutenção: {record.Title}");
                    await TransitionRecordAsync(record.Id, MaintenanceOperationState.StoppingServers, "A parar instâncias ativas", null, null, token).ConfigureAwait(false);

                    foreach (var snap in snapshots.Where(s => s.WasActive))
                    {
                        var prof = affectedProfiles.FirstOrDefault(p => p.Instance.Id == snap.InstanceId);
                        if (prof is null) continue;
                        autoRecovery.MarkIntentionalStop(prof.Instance.Id);
                        await lifecycle.StopAsync(prof.Instance.Id, token).ConfigureAwait(false);
                        stoppedActive.Add(prof);
                    }
                }

                string[] previouslyActiveIds = stoppedActive.Select(p => p.Instance.Id).ToArray();
                lock (lease.Sync)
                {
                    foreach (string id in previouslyActiveIds)
                        lease.AuthorizedStartInstanceIds.Add(id);
                }

                var installation = resolveInstallation();
                await using var execCtx = new MaintenanceExecutionContext(
                    record.Id,
                    norm.CanonicalKey,
                    norm.PhysicalPath,
                    snapshots,
                    previouslyActiveIds,
                    new HashSet<string>(previouslyActiveIds, StringComparer.Ordinal),
                    (st, lbl, pct, dtl, ct) => TransitionRecordAsync(record.Id, st, lbl, pct, dtl, ct),
                    ct => lease.IsInstanceScopedOnly
                        ? AcquireInstanceLocksAsync(installation, lease.ScopedInstanceIds.ToArray(), ct)
                        : AcquirePhysicalLockForBaseAsync(installation, norm.CanonicalKey, ct),
                    () => ValueTask.CompletedTask,
                    id => { lock (lease.Sync) { lease.AuthorizedStartInstanceIds.Add(id); } });

                var (result, outcome) = await action(record, execCtx, token).ConfigureAwait(false);

                // Ensure valid progression through Applying -> Validating (if required) BEFORE releasing lease
                var currentRecord = currentDoc.Queue.FirstOrDefault(q => q.Id == record.Id);
                if (currentRecord is not null && !currentRecord.State.IsTerminal() && outcome.Succeeded)
                {
                    if (currentRecord.State is MaintenanceOperationState.Preparing or MaintenanceOperationState.BackingUp or MaintenanceOperationState.StoppingServers)
                    {
                        await TransitionRecordAsync(record.Id, MaintenanceOperationState.Applying, "A concluir aplicação", null, outcome.Summary, CancellationToken.None).ConfigureAwait(false);
                        currentRecord = currentDoc.Queue.FirstOrDefault(q => q.Id == record.Id);
                    }

                    if (currentRecord is not null &&
                        currentRecord.RequiresValidation &&
                        currentRecord.State != MaintenanceOperationState.Validating)
                    {
                        await TransitionRecordAsync(record.Id, MaintenanceOperationState.Validating, "A validar estado pós-manutenção", null, outcome.Summary, CancellationToken.None).ConfigureAwait(false);
                    }
                }

                await FinalizeRecordAsync(record.Id, outcome, CancellationToken.None).ConfigureAwait(false);
                return result;
            }
            catch (Exception ex)
            {
                await FinalizeRecordAsync(record.Id, new MaintenanceHandlerResult(false, ex.Message), CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            finally
            {
                activeLeases.TryRemove(new KeyValuePair<string, ActiveBaseLease>(norm.CanonicalKey, lease));
                if (requiresStop)
                    autoRecovery.ResumeAfterMaintenance(suspendedIds);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task ProcessPendingAsync(CancellationToken token = default)
    {
        if (disposed || !initialized) return;

        bool paused = isAutomationPaused?.Invoke() == true;
        var profile = getOperationProfile?.Invoke() ?? AutonomousOperationProfile.Custom;
        bool stateChanged = false;

        if (paused || profile is AutonomousOperationProfile.Manual or AutonomousOperationProfile.Assisted)
        {
            await stateGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var queue = currentDoc.Queue.ToList();
                var now = timeProvider.GetUtcNow();
                var heldRecords = new List<(MaintenanceOperationRecord Record, string Reason)>();

                for (int i = 0; i < queue.Count; i++)
                {
                    var op = queue[i];
                    if (op.Origin != MaintenanceOperationOrigin.Automatic || op.State.IsTerminal() || op.State.IsInProgress() || op.State == MaintenanceOperationState.RecoveryRequired)
                        continue;

                    bool requiresApproval = MaintenanceCompatibilityMatrix.RequiresServerStop(op.Kind) ||
                        MaintenanceCompatibilityMatrix.GetAccessClass(op.Kind) == MaintenanceAccessClass.ExclusiveBaseWrite;

                    if (paused)
                    {
                        const string reason = "Automações pausadas temporariamente";
                        if (op.DeferReason != reason && op.State is MaintenanceOperationState.Pending or MaintenanceOperationState.WaitingForMaintenance or MaintenanceOperationState.Deferred)
                        {
                            queue[i] = op with
                            {
                                State = MaintenanceOperationState.Deferred,
                                DeferReason = reason,
                                Progress = new MaintenanceProgressInfo("Adiada (pausa)", null, reason)
                            };
                            heldRecords.Add((queue[i], reason));
                            stateChanged = true;
                        }
                    }
                    else if (profile == AutonomousOperationProfile.Assisted && requiresApproval)
                    {
                        const string reason = "Modo Semiautomático: aguarda confirmação do utilizador para instalar ou reiniciar.";
                        if (op.State is MaintenanceOperationState.Pending or MaintenanceOperationState.Deferred && op.DeferReason != reason)
                        {
                            MaintenanceStateMachine.AssertTransition(op.State, MaintenanceOperationState.WaitingForMaintenance, op.RequiresValidation);
                            queue[i] = op with
                            {
                                State = MaintenanceOperationState.WaitingForMaintenance,
                                DeferReason = reason,
                                NextAttemptUtc = null,
                                Progress = new MaintenanceProgressInfo("Aguarda confirmação", null, reason)
                            };
                            heldRecords.Add((queue[i], reason));
                            stateChanged = true;
                        }
                    }
                }

                if (stateChanged)
                {
                    currentDoc = currentDoc with { Queue = queue };
                    await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
                }

                foreach (var (rec, rsn) in heldRecords)
                {
                    await EmitDecisionAsync(new OperationDecisionRecord(
                        Guid.NewGuid().ToString("N")[..12],
                        rec.Title,
                        rec.AffectedInstanceIds.FirstOrDefault(),
                        rsn,
                        rec.CreatedUtc,
                        now,
                        true,
                        "Adiada",
                        "Automática"), token).ConfigureAwait(false);
                }
            }
            finally
            {
                stateGate.Release();
            }

            if (stateChanged)
                using (MaintenanceAmbientScope.Suppress())
                StateChanged?.Invoke();
        }

        var batches = TryBuildCompatibleBatch();
        foreach (var batch in batches)
        {
            token.ThrowIfCancellationRequested();
            if (!batch.Operations.All(op => handlers.ContainsKey(op.Kind)))
                continue;

            bool hasOnlyAutomatic = batch.Operations.All(op => op.Origin == MaintenanceOperationOrigin.Automatic);
            if (hasOnlyAutomatic)
            {
                if (paused)
                    continue;
                if (profile == AutonomousOperationProfile.Manual)
                    continue;
                if (profile == AutonomousOperationProfile.Assisted &&
                    batch.Operations.Any(op =>
                        MaintenanceCompatibilityMatrix.RequiresServerStop(op.Kind) ||
                        MaintenanceCompatibilityMatrix.GetAccessClass(op.Kind) == MaintenanceAccessClass.ExclusiveBaseWrite))
                {
                    continue;
                }
            }
            else if (paused || profile is AutonomousOperationProfile.Manual or AutonomousOperationProfile.Assisted)
            {
                var manualOps = batch.Operations.Where(op => op.Origin == MaintenanceOperationOrigin.Manual).ToArray();
                if (manualOps.Length == 0)
                    continue;
                var manualBatch = batch with
                {
                    Operations = manualOps,
                    CombinedAffectedInstanceIds = manualOps.SelectMany(o => o.AffectedInstanceIds).Distinct(StringComparer.Ordinal).ToArray(),
                    RequiresServerStop = manualOps.Any(o => MaintenanceCompatibilityMatrix.RequiresServerStop(o.Kind))
                };
                await ExecuteBatchAsync(manualBatch, token).ConfigureAwait(false);
                continue;
            }

            await ExecuteBatchAsync(batch, token).ConfigureAwait(false);
        }
    }

    public async Task<int> ConfirmPendingOperationsAsync(string? operationId = null, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await EnsureInitializedAsync(token).ConfigureAwait(false);

        int confirmed = 0;
        var confirmedTitles = new List<MaintenanceOperationRecord>();
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            for (int i = 0; i < queue.Count; i++)
            {
                var op = queue[i];
                if (operationId is not null && !string.Equals(op.Id, operationId, StringComparison.Ordinal))
                    continue;
                if (op.State is not (MaintenanceOperationState.WaitingForMaintenance or MaintenanceOperationState.Deferred))
                    continue;

                MaintenanceStateMachine.AssertTransition(op.State, MaintenanceOperationState.Pending, op.RequiresValidation);
                queue[i] = op with
                {
                    Origin = MaintenanceOperationOrigin.Manual,
                    State = MaintenanceOperationState.Pending,
                    NextAttemptUtc = null,
                    DeferReason = null,
                    Progress = new MaintenanceProgressInfo("Confirmada pelo utilizador", null, "A aguardar execução na fila.")
                };
                confirmedTitles.Add(queue[i]);
                confirmed++;
            }

            if (confirmed > 0)
            {
                currentDoc = currentDoc with { Queue = queue };
                await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
            }
        }
        finally
        {
            stateGate.Release();
        }

        if (confirmed > 0)
        {
            var now = timeProvider.GetUtcNow();
            foreach (var rec in confirmedTitles)
            {
                await EmitDecisionAsync(new OperationDecisionRecord(
                    Guid.NewGuid().ToString("N")[..12],
                    rec.Title,
                    rec.AffectedInstanceIds.FirstOrDefault(),
                    "Operação confirmada manualmente para execução.",
                    now,
                    now,
                    true,
                    "Confirmada",
                    "Manual"), token).ConfigureAwait(false);
            }
            using (MaintenanceAmbientScope.Suppress())
                StateChanged?.Invoke();
            await ProcessPendingAsync(token).ConfigureAwait(false);
        }

        return confirmed;
    }

    public async Task<IReadOnlyList<MaintenanceOperationRecord>> ExecuteBatchAsync(
        CoordinatedMaintenanceBatch batch,
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await EnsureInitializedAsync(token).ConfigureAwait(false);

        var gate = baseCoordinatorGates.GetOrAdd(batch.BasePathCanonical, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var results = new List<MaintenanceOperationRecord>();
            if (currentDoc.BlockedBasesRequiringRecovery.ContainsKey(batch.BasePathCanonical))
                return results;

            var leadOp = batch.Operations[0];
            bool forceAuth = batch.Operations.Any(o => o.Origin == MaintenanceOperationOrigin.Manual);

            var (canProceed, deferReason, affectedProfiles, snapshots) = await EvaluatePreMaintenanceAsync(
                batch.BasePathCanonical,
                batch.BasePathPhysical,
                new MaintenanceOperationRequest(leadOp.Kind, leadOp.Origin, leadOp.Title, batch.BasePathPhysical, batch.CombinedAffectedInstanceIds, ForceAuthorization: forceAuth),
                batch.RequiresServerStop,
                token).ConfigureAwait(false);

            if (!canProceed)
            {
                foreach (var op in batch.Operations)
                {
                    await DeferRecordAsync(op.Id, deferReason ?? "Condições não satisfeitas.", null, token).ConfigureAwait(false);
                    results.Add(currentDoc.Queue.Concat(currentDoc.History).First(x => x.Id == op.Id));
                }
                return results;
            }

            var lease = new ActiveBaseLease
            {
                BaseCanonicalKey = batch.BasePathCanonical,
                OperationId = leadOp.Id,
                Kind = leadOp.Kind
            };

            if (!activeLeases.TryAdd(batch.BasePathCanonical, lease))
                return results;

            var suspendedIds = affectedProfiles.Select(p => p.Instance.Id).ToArray();
            var stoppedProfiles = new List<InstanceLaunchProfile>();
            using var ambientScope = MaintenanceAmbientScope.Enter(lease.LeaseId, batch.BasePathCanonical, leadOp.Id);

            try
            {
                foreach (var op in batch.Operations)
                    await TransitionWithPreSnapshotsAsync(op.Id, MaintenanceOperationState.Preparing, "Lote em preparação", null, batch.BatchGroupId, snapshots, token).ConfigureAwait(false);

                if (batch.RequiresServerStop)
                {
                    autoRecovery.SuspendForMaintenance(suspendedIds, $"Lote de manutenção {batch.BatchGroupId}");
                    foreach (var op in batch.Operations)
                        await TransitionRecordAsync(op.Id, MaintenanceOperationState.StoppingServers, "A parar instâncias ativas da base", null, null, token).ConfigureAwait(false);

                    var activeStopTargets = snapshots
                        .Where(s => s.WasActive)
                        .Select(s => affectedProfiles.FirstOrDefault(p => p.Instance.Id == s.InstanceId))
                        .Where(p => p is not null)
                        .Cast<InstanceLaunchProfile>()
                        .ToArray();

                    if (activeStopTargets.Length > 0 && currentDoc.Policy.WarningScheduleSeconds is { Count: > 0 })
                    {
                        await warningCoordinator.DispatchDueWarningsAsync(
                            leadOp.Id,
                            leadOp.Title,
                            activeStopTargets,
                            timeProvider.GetUtcNow(),
                            currentDoc.Policy,
                            token).ConfigureAwait(false);
                    }

                    foreach (var prof in activeStopTargets)
                    {
                        autoRecovery.MarkIntentionalStop(prof.Instance.Id);
                        await lifecycle.StopAsync(prof.Instance.Id, token).ConfigureAwait(false);
                        stoppedProfiles.Add(prof);
                    }
                }

                string[] activeIds = stoppedProfiles.Select(p => p.Instance.Id).ToArray();
                lock (lease.Sync)
                {
                    foreach (string id in activeIds)
                        lease.AuthorizedStartInstanceIds.Add(id);
                }

                var installation = resolveInstallation();
                var perOpOutcomes = new Dictionary<string, MaintenanceHandlerResult>(StringComparer.Ordinal);
                var perOpContexts = new Dictionary<string, MaintenanceExecutionContext>(StringComparer.Ordinal);
                var failedUpstreams = new List<(ManagedComponentKind Kind, string Title)>();

                // Run each handler in dependency-respecting batch order WITHOUT extra server restarts between items
                foreach (var op in batch.Operations)
                {
                    var candidateComp = MaintenanceCompatibilityMatrix.TryMapToManagedComponent(op);
                    if (candidateComp is { } cKind)
                    {
                        var blockingFailure = failedUpstreams.FirstOrDefault(u => DependencyCompatibilityEvaluator.IsDependentOn(cKind, u.Kind));
                        if (!string.IsNullOrEmpty(blockingFailure.Title))
                        {
                            string abortMsg = $"Etapa dependente cancelada devido à falha anterior em '{blockingFailure.Title}'.";
                            await TransitionRecordAsync(op.Id, MaintenanceOperationState.Applying, "Cancelado por dependência", null, abortMsg, token).ConfigureAwait(false);
                            perOpOutcomes[op.Id] = new MaintenanceHandlerResult(false, abortMsg);
                            failedUpstreams.Add((cKind, op.Title));
                            continue;
                        }
                    }

                    if (!handlers.TryGetValue(op.Kind, out var handler))
                    {
                        perOpOutcomes[op.Id] = new MaintenanceHandlerResult(false, $"Nenhum adaptador registado para '{op.Kind}'.");
                        if (candidateComp is { } fKind)
                            failedUpstreams.Add((fKind, op.Title));
                        continue;
                    }

                    await TransitionRecordAsync(op.Id, MaintenanceOperationState.Applying, $"A aplicar: {op.Title}", null, null, token).ConfigureAwait(false);
                    var ctx = new MaintenanceExecutionContext(
                        op.Id,
                        batch.BasePathCanonical,
                        batch.BasePathPhysical,
                        snapshots,
                        activeIds,
                        new HashSet<string>(activeIds, StringComparer.Ordinal),
                        (st, lbl, pct, dtl, ct) => TransitionRecordAsync(op.Id, st, lbl, pct, dtl, ct),
                        ct => AcquirePhysicalLockForBaseAsync(installation, batch.BasePathCanonical, ct),
                        () => ValueTask.CompletedTask,
                        id => { lock (lease.Sync) { lease.AuthorizedStartInstanceIds.Add(id); } });
                    perOpContexts[op.Id] = ctx;

                    try
                    {
                        var outcome = await handler(op, ctx, token).ConfigureAwait(false);
                        perOpOutcomes[op.Id] = outcome;
                        if (!outcome.Succeeded && candidateComp is { } fKind2)
                            failedUpstreams.Add((fKind2, op.Title));
                    }
                    catch (Exception ex)
                    {
                        perOpOutcomes[op.Id] = new MaintenanceHandlerResult(false, ex.Message);
                        if (candidateComp is { } fKind3)
                            failedUpstreams.Add((fKind3, op.Title));
                    }
                }

                // Restart ONLY previously active instances ONCE after the whole batch applied!
                if (stoppedProfiles.Count > 0)
                {
                    foreach (var op in batch.Operations)
                    {
                        await TransitionRecordAsync(op.Id, MaintenanceOperationState.RestartingServers, "A reiniciar instâncias ativas", null, null, CancellationToken.None).ConfigureAwait(false);
                    }

                    foreach (var prof in stoppedProfiles)
                    {
                        try { await lifecycle.StartAsync(prof, CancellationToken.None).ConfigureAwait(false); }
                        catch { }
                    }
                }

                // Validate & finalize each operation inside the logical lease BEFORE releasing lease
                foreach (var op in batch.Operations)
                {
                    var outcome = perOpOutcomes[op.Id];
                    if (outcome.Succeeded &&
                        postRestartValidators.TryGetValue(op.Kind, out var postValidator) &&
                        perOpContexts.TryGetValue(op.Id, out var opCtx))
                    {
                        await TransitionRecordAsync(op.Id, MaintenanceOperationState.Validating, "A validar estado pós-reinício", null, outcome.Summary, CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            outcome = await postValidator(op, opCtx, outcome, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            outcome = new MaintenanceHandlerResult(false, $"Falha na validação pós-reinício: {ex.Message}", BackupReference: outcome.BackupReference, RequiresRecovery: true);
                        }
                    }

                    if (perOpContexts.TryGetValue(op.Id, out var disposeCtx))
                        await disposeCtx.DisposeAsync().ConfigureAwait(false);

                    var latest = currentDoc.Queue.FirstOrDefault(q => q.Id == op.Id);
                    if (latest is not null && latest.RequiresValidation && latest.State != MaintenanceOperationState.Validating && outcome.Succeeded)
                    {
                        await TransitionRecordAsync(op.Id, MaintenanceOperationState.Validating, "A validar estado pós-lote", null, outcome.Summary, CancellationToken.None).ConfigureAwait(false);
                    }

                    await FinalizeRecordAsync(op.Id, outcome, CancellationToken.None).ConfigureAwait(false);
                    var done = currentDoc.Queue.Concat(currentDoc.History).FirstOrDefault(x => x.Id == op.Id);
                    if (done is not null) results.Add(done);
                }
            }
            finally
            {
                activeLeases.TryRemove(new KeyValuePair<string, ActiveBaseLease>(batch.BasePathCanonical, lease));
                if (batch.RequiresServerStop)
                    autoRecovery.ResumeAfterMaintenance(suspendedIds);
            }

            return results;
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool AreLeasesIncompatible(ActiveBaseLease active, MaintenanceOperationRequest candidate)
    {
        if (active.IsInstanceScopedOnly && candidate.IsInstanceScopedOnly && candidate.AffectedInstanceIds.Count > 0)
        {
            return candidate.AffectedInstanceIds.Any(id => active.ScopedInstanceIds.Contains(id));
        }
        return true;
    }

    private static async Task<IDisposable?> AcquireInstanceLocksAsync(
        Installation? installation,
        IReadOnlyList<string> instanceIds,
        CancellationToken token)
    {
        if (installation is null || instanceIds.Count == 0) return null;
        return await Task.Run<IDisposable>(() =>
        {
            var acquired = new List<IDisposable>(instanceIds.Count);
            try
            {
                foreach (string id in instanceIds.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    acquired.Add(installation.AcquireInstanceMaintenance(id));
                return new CompositeLockDisposable(acquired);
            }
            catch
            {
                foreach (var l in acquired)
                    try { l.Dispose(); } catch { }
                throw;
            }
        }, token).ConfigureAwait(false);
    }

    private async Task<IDisposable?> AcquirePhysicalLockForBaseAsync(Installation? installation, string baseCanonicalKey, CancellationToken token)
    {
        if (installation is null) return null;
        if (!BasePathNormalizer.TryNormalize(installation.BaseDirectory, out var norm, out _) || norm is null)
            return null;
        if (!string.Equals(norm.CanonicalKey, baseCanonicalKey, StringComparison.Ordinal))
            return null;

        return await Task.Run(() => installation.AcquireMaintenance(), token).ConfigureAwait(false);
    }

    private async Task<(bool CanProceed, string? DeferReason, InstanceLaunchProfile[] AffectedProfiles, InstanceMaintenanceSnapshot[] Snapshots)> EvaluatePreMaintenanceAsync(
        string baseCanonicalKey,
        string basePhysicalPath,
        MaintenanceOperationRequest request,
        bool requiresServerStop,
        CancellationToken token)
    {
        var policy = currentDoc.Policy;
        var nowUtc = timeProvider.GetUtcNow();

        // Guard any exclusive base write or automatic write operation against V1 or unconfirmed base ownership
        if (MaintenanceCompatibilityMatrix.GetAccessClass(request.Kind) == MaintenanceAccessClass.ExclusiveBaseWrite)
        {
            string? checkRoot = resolveInstallation()?.Root ?? Path.GetDirectoryName(basePhysicalPath);
            var (safeToWrite, safety) = BasePathSafetyValidator.ValidateForAutomaticWrite(checkRoot);
            if (!safeToWrite)
                return (false, safety.Message, [], []);
        }

        // Check configured maintenance window (with timezone, DST, cross-midnight and per-instance overrides) for automatic destructive updates
        if (requiresServerStop && request.Origin == MaintenanceOperationOrigin.Automatic && !request.ForceAuthorization)
        {
            var winEval = MaintenanceWindowEvaluator.EvaluateWindow(nowUtc, policy);
            if (!winEval.IsWithinWindow)
                return (false, winEval.DeferReason ?? "Fora da janela autorizada de manutenção.", [], []);

            if (getInstancePolicy is not null)
            {
                foreach (string instId in request.AffectedInstanceIds)
                {
                    var instPol = getInstancePolicy(instId);
                    if (instPol is null) continue;
                    TimeOnly? iStart = TimeOnly.TryParseExact(instPol.MaintenanceWindowStartLocal, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var s) ? s : null;
                    TimeOnly? iEnd = TimeOnly.TryParseExact(instPol.MaintenanceWindowEndLocal, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var e) ? e : null;
                    if (iStart.HasValue && iEnd.HasValue)
                    {
                        var overridePolicy = policy with { WindowStartLocal = iStart, WindowEndLocal = iEnd };
                        var iEval = MaintenanceWindowEvaluator.EvaluateWindow(nowUtc, overridePolicy);
                        if (!iEval.IsWithinWindow)
                            return (false, $"Instância '{instId}': {iEval.DeferReason}", [], []);
                    }
                }
            }
        }

        // Check disk space before destructive write or backup
        if (MaintenanceCompatibilityMatrix.GetAccessClass(request.Kind) == MaintenanceAccessClass.ExclusiveBaseWrite ||
            request.Kind == MaintenanceOperationKind.Backup)
        {
            long freeBytes = freeSpaceProvider(basePhysicalPath);
            if (freeBytes < MinimumFreeBytesRequired)
                return (false, $"Espaço em disco insuficiente ({freeBytes / (1024 * 1024)} MiB < 100 MiB).", [], []);
        }

        var installBase = resolveInstallation()?.BaseDirectory;
        BasePathNormalizer.TryNormalize(installBase, out var normInstall, out _);

        var allProfiles = resolveProfiles();
        var affected = request.IsInstanceScopedOnly && request.AffectedInstanceIds.Count > 0
            ? allProfiles.Where(p => request.AffectedInstanceIds.Contains(p.Instance.Id, StringComparer.OrdinalIgnoreCase)).ToArray()
            : allProfiles.Where(p =>
            {
                bool sameBase = normInstall is not null && string.Equals(normInstall.CanonicalKey, baseCanonicalKey, StringComparison.Ordinal);
                if (!sameBase && request.AffectedInstanceIds.Count == 0) return false;
                return request.AffectedInstanceIds.Count == 0 ||
                       sameBase ||
                       request.AffectedInstanceIds.Contains(p.Instance.Id, StringComparer.Ordinal);
            }).ToArray();

        var snapshots = new List<InstanceMaintenanceSnapshot>(affected.Length);
        foreach (var prof in affected)
        {
            var snap = lifecycle.GetSnapshot(prof.Instance.Id);
            if (snap.State == InstanceLifecycleState.ExternalConflict)
                return (false, $"Conflito de processo externo na instância '{prof.Instance.Name}' ({prof.Instance.Id}).", affected, []);

            bool isActive = snap.State is InstanceLifecycleState.Ready or InstanceLifecycleState.ProcessCreated or InstanceLifecycleState.StartRequested or InstanceLifecycleState.Stopping;
            var recPolicy = autoRecovery.GetPolicy(prof.Instance.Id);
            snapshots.Add(new InstanceMaintenanceSnapshot(
                prof.Instance.Id,
                prof.Instance.Name,
                snap.ProcessId,
                snap.RunId,
                snap.Generation,
                snap.State,
                isActive,
                !isActive && snap.State == InstanceLifecycleState.Stopped,
                recPolicy.Enabled));
        }

        var activeTargets = snapshots.Where(s => s.WasActive).ToArray();
        var effectivePlayersPolicy = policy.ConnectedPlayersPolicy;
        if (getInstancePolicy is not null && activeTargets.Length > 0)
        {
            foreach (var s in activeTargets)
            {
                var ov = getInstancePolicy(s.InstanceId)?.ConnectedPlayersPolicyOverride;
                if (ov.HasValue && GetRestrictivenessRank(ov.Value) > GetRestrictivenessRank(effectivePlayersPolicy))
                    effectivePlayersPolicy = ov.Value;
            }
        }

        bool enforcePlayerCheck = requiresServerStop && !request.ForceAuthorization &&
            (policy.OnlyWhenNoHumanPlayers || effectivePlayersPolicy != ConnectedPlayersMaintenancePolicy.WarnAndProceedWhenUrgent);
        bool urgentBypassAllowed = policy.AllowUrgentSecurityBypass && effectivePlayersPolicy == ConnectedPlayersMaintenancePolicy.WarnAndProceedWhenUrgent;

        if (enforcePlayerCheck && !urgentBypassAllowed && activeTargets.Length > 0)
        {
            if (effectivePlayersPolicy == ConnectedPlayersMaintenancePolicy.BlockAlways)
                return (false, $"Política configurada para bloquear manutenção com {activeTargets.Length} servidor(es) ativo(s).", affected, [.. snapshots]);

            if (effectivePlayersPolicy == ConnectedPlayersMaintenancePolicy.ExecuteOnSchedule)
            {
                var profTargets = activeTargets
                    .Select(s => affected.FirstOrDefault(p => p.Instance.Id == s.InstanceId))
                    .Where(p => p is not null)
                    .Cast<InstanceLaunchProfile>()
                    .ToArray();
                if (profTargets.Length > 0 && rconService is not null)
                {
                    await warningCoordinator.DispatchDueWarningsAsync(
                        "sched-" + request.Kind,
                        request.Title,
                        profTargets,
                        nowUtc,
                        policy,
                        token).ConfigureAwait(false);
                }
                return (true, null, affected, [.. snapshots]);
            }

            if (rconService is null)
                return (false, "RCON indisponível para confirmar ausência de jogadores nas instâncias ativas.", affected, [.. snapshots]);

            foreach (var s in activeTargets)
            {
                if (s.PreState != InstanceLifecycleState.Ready)
                    return (false, $"Instância '{s.InstanceName}' em estado transitório ({s.PreState}).", affected, [.. snapshots]);

                var prof = affected.First(p => p.Instance.Id == s.InstanceId);
                try
                {
                    var players = await rconService.QueryPlayersAsync(prof.Instance.Id, prof.Instance.Port, token).ConfigureAwait(false);
                    if (!players.IsParsed)
                        return (false, $"Contagem de jogadores desconhecida em '{s.InstanceName}' (não assume 0 jogadores).", affected, [.. snapshots]);

                    int humans = players.Players.Count(pl => !pl.IsBot);
                    if (humans > 0)
                    {
                        if (effectivePlayersPolicy == ConnectedPlayersMaintenancePolicy.WarnAndDefer)
                        {
                            try
                            {
                                string warnMsg = MaintenancePlayerWarningCoordinator.FormatSafeMessage(
                                    "Manutencao ({motivo}) adiada: {servidor} possui jogadores ligados.",
                                    request.Title,
                                    Math.Max(60, policy.BaseBackoffMinutes * 60),
                                    prof.Instance.Name);
                                await rconService.SendCommandAsync(prof.Instance.Id, prof.Instance.Port, RconCommandBuilder.BuildSay(warnMsg), token).ConfigureAwait(false);
                            }
                            catch { }
                            return (false, $"Jogadores avisados em '{s.InstanceName}' ({humans} ligado(s)); manutenção adiada.", affected, [.. snapshots]);
                        }
                        return (false, $"'{s.InstanceName}' possui {humans} jogador(es) humano(s) ligado(s).", affected, [.. snapshots]);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or System.Net.Sockets.SocketException)
                {
                    return (false, $"Falha RCON ao confirmar jogadores em '{s.InstanceName}': {ex.Message}", affected, [.. snapshots]);
                }
            }
        }

        return (true, null, affected, [.. snapshots]);
    }

    private async Task TransitionWithPreSnapshotsAsync(
        string opId,
        MaintenanceOperationState targetState,
        string phaseLabel,
        double? percent,
        string? batchGroupId,
        IReadOnlyList<InstanceMaintenanceSnapshot> preSnapshots,
        CancellationToken token)
    {
        await EnsureInitializedAsync(token).ConfigureAwait(false);
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            int idx = queue.FindIndex(q => q.Id == opId);
            if (idx < 0) return;

            var op = queue[idx];
            MaintenanceStateMachine.AssertTransition(op.State, targetState, op.RequiresValidation);
            queue[idx] = op with
            {
                State = targetState,
                StartedUtc = op.StartedUtc ?? timeProvider.GetUtcNow(),
                BatchGroupId = batchGroupId ?? op.BatchGroupId,
                PreMaintenanceInstances = preSnapshots,
                DeferReason = null,
                Progress = new MaintenanceProgressInfo(phaseLabel, percent, null)
            };
            currentDoc = currentDoc with { Queue = queue };
            await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
        using (MaintenanceAmbientScope.Suppress())
            StateChanged?.Invoke();
    }

    private async Task TransitionRecordAsync(
        string opId,
        MaintenanceOperationState targetState,
        string phaseLabel,
        double? percent,
        string? detail,
        CancellationToken token)
    {
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            int idx = queue.FindIndex(q => q.Id == opId);
            if (idx < 0) return;

            var op = queue[idx];
            MaintenanceStateMachine.AssertTransition(op.State, targetState, op.RequiresValidation);
            queue[idx] = op with
            {
                State = targetState,
                StartedUtc = op.StartedUtc ?? (targetState.IsInProgress() ? timeProvider.GetUtcNow() : null),
                Progress = new MaintenanceProgressInfo(phaseLabel, percent, detail)
            };
            currentDoc = currentDoc with { Queue = queue };
            await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
        using (MaintenanceAmbientScope.Suppress())
            StateChanged?.Invoke();
    }

    private async Task DeferRecordAsync(string opId, string reason, TimeSpan? delayOverride, CancellationToken token)
    {
        MaintenanceOperationRecord? deferredSnapshot = null;
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            int idx = queue.FindIndex(q => q.Id == opId);
            if (idx < 0) return;

            var op = queue[idx];
            if (op.State.IsTerminal()) return;
            MaintenanceStateMachine.AssertTransition(op.State, MaintenanceOperationState.Deferred, op.RequiresValidation);

            var delay = delayOverride ?? TimeSpan.FromMinutes(Math.Max(1, currentDoc.Policy.BaseBackoffMinutes));
            var nextAttempt = timeProvider.GetUtcNow().Add(delay);
            deferredSnapshot = op with
            {
                State = MaintenanceOperationState.Deferred,
                DeferReason = reason,
                NextAttemptUtc = nextAttempt,
                Progress = new MaintenanceProgressInfo("Adiada", null, reason)
            };
            queue[idx] = deferredSnapshot;
            warningCoordinator.RescheduleOnDefer(opId, nextAttempt);
            currentDoc = currentDoc with { Queue = queue };
            await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
        }
        finally
        {
            stateGate.Release();
        }
        if (deferredSnapshot is not null)
        {
            await EmitDecisionAsync(new OperationDecisionRecord(
                Guid.NewGuid().ToString("N")[..12],
                deferredSnapshot.Title,
                deferredSnapshot.AffectedInstanceIds.FirstOrDefault(),
                reason,
                deferredSnapshot.StartedUtc ?? deferredSnapshot.CreatedUtc,
                timeProvider.GetUtcNow(),
                true,
                "Adiada",
                deferredSnapshot.Origin == MaintenanceOperationOrigin.Manual ? "Manual" : "Automática"), token).ConfigureAwait(false);
        }
        using (MaintenanceAmbientScope.Suppress())
            StateChanged?.Invoke();
    }

    private async Task FinalizeRecordAsync(string opId, MaintenanceHandlerResult outcome, CancellationToken token)
    {
        OperationDecisionRecord? finalDecisionRecord = null;
        await stateGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var queue = currentDoc.Queue.ToList();
            int idx = queue.FindIndex(q => q.Id == opId);
            if (idx < 0) return;

            var op = queue[idx];
            var now = timeProvider.GetUtcNow();
            var blocked = new Dictionary<string, string>(currentDoc.BlockedBasesRequiringRecovery, StringComparer.OrdinalIgnoreCase);

            MaintenanceOperationState nextState;
            DateTimeOffset? nextAttempt = null;
            int attempts = op.AttemptCount;

            if (outcome.Succeeded)
            {
                nextState = MaintenanceOperationState.Completed;
            }
            else if (outcome.RequiresRecovery)
            {
                nextState = MaintenanceOperationState.RecoveryRequired;
                blocked[op.BasePathNormalized] = outcome.Summary;
            }
            else if (outcome.ShouldQuarantine)
            {
                nextState = outcome.RollbackSucceeded
                    ? MaintenanceOperationState.Quarantined
                    : MaintenanceOperationState.RecoveryRequired;
                if (nextState == MaintenanceOperationState.RecoveryRequired)
                    blocked[op.BasePathNormalized] = outcome.Summary;
            }
            else if (outcome.RollbackSucceeded)
            {
                nextState = MaintenanceOperationState.RolledBack;
            }
            else
            {
                attempts++;
                nextState = MaintenanceOperationState.Failed;
                if (attempts < op.MaxAttempts)
                {
                    int backoffMin = Math.Min(
                        currentDoc.Policy.MaxBackoffMinutes,
                        (int)(currentDoc.Policy.BaseBackoffMinutes * Math.Pow(2, Math.Max(0, attempts - 1))));
                    nextAttempt = now.AddMinutes(backoffMin);
                }
            }

            MaintenanceStateMachine.AssertTransition(op.State, nextState, op.RequiresValidation);

            var updated = op with
            {
                State = nextState,
                AttemptCount = attempts,
                CompletedUtc = nextState.IsTerminal() ? now : null,
                NextAttemptUtc = nextAttempt,
                ResultSummary = outcome.Summary,
                FailureReason = outcome.Succeeded ? null : outcome.Summary,
                BackupReference = outcome.BackupReference ?? op.BackupReference,
                RecoveryReference = outcome.RollbackDetail ?? op.RecoveryReference,
                Progress = new MaintenanceProgressInfo(nextState.ToDisplayLabel(), outcome.Succeeded ? 100 : null, outcome.Summary)
            };

            if (nextState.IsTerminal())
            {
                queue.RemoveAt(idx);
                var history = currentDoc.History.ToList();
                history.Add(updated);
                currentDoc = currentDoc with
                {
                    Queue = queue,
                    History = history.TakeLast(MaintenanceQueueStore.MaxHistoryEntries).ToArray(),
                    BlockedBasesRequiringRecovery = blocked
                };
            }
            else
            {
                queue[idx] = updated;
                currentDoc = currentDoc with { Queue = queue, BlockedBasesRequiringRecovery = blocked };
            }

            await store.SaveAsync(profileDirectory, currentDoc, token).ConfigureAwait(false);
            finalDecisionRecord = new OperationDecisionRecord(
                Guid.NewGuid().ToString("N")[..12],
                updated.Title,
                updated.AffectedInstanceIds.FirstOrDefault(),
                outcome.Summary,
                updated.StartedUtc ?? updated.CreatedUtc,
                now,
                outcome.Succeeded,
                nextState.ToDisplayLabel(),
                updated.Origin == MaintenanceOperationOrigin.Manual ? "Manual" : "Automática");
        }
        finally
        {
            stateGate.Release();
        }
        if (finalDecisionRecord is not null)
            await EmitDecisionAsync(finalDecisionRecord, CancellationToken.None).ConfigureAwait(false);
        using (MaintenanceAmbientScope.Suppress())
            StateChanged?.Invoke();
    }

    private static int GetRestrictivenessRank(ConnectedPlayersMaintenancePolicy p) => p switch
    {
        ConnectedPlayersMaintenancePolicy.BlockAlways => 5,
        ConnectedPlayersMaintenancePolicy.DeferUntilEmpty => 4,
        ConnectedPlayersMaintenancePolicy.WarnAndDefer => 3,
        ConnectedPlayersMaintenancePolicy.WarnAndProceedWhenUrgent => 2,
        ConnectedPlayersMaintenancePolicy.ExecuteOnSchedule => 1,
        _ => 4
    };

    private async Task EmitDecisionAsync(OperationDecisionRecord record, CancellationToken token)
    {
        if (recordDecisionAsync is null) return;
        try { await recordDecisionAsync(record, token).ConfigureAwait(false); }
        catch { }
    }

    private async Task EnsureInitializedAsync(CancellationToken token)
    {
        if (!initialized)
            await InitializeAndRecoverAsync(null, token).ConfigureAwait(false);
    }

    private static int ComputeEffectivePriority(MaintenanceOperationRecord op, MaintenancePolicy policy, DateTimeOffset now)
    {
        double ageMinutes = Math.Max(0, (now - op.CreatedUtc).TotalMinutes);
        int ageBoost = policy.AntiStarvationAgeBoostMinutes > 0
            ? (int)(ageMinutes / policy.AntiStarvationAgeBoostMinutes) * 10
            : 0;
        return (int)op.Priority + Math.Min(ageBoost, 60);
    }

    private static MaintenancePriority DefaultPriorityForKind(MaintenanceOperationKind kind, MaintenanceOperationOrigin origin)
    {
        if (kind == MaintenanceOperationKind.AutoRecovery)
            return MaintenancePriority.ServerRecovery;
        if (kind == MaintenanceOperationKind.Restore)
            return MaintenancePriority.InterruptedRecovery;
        if (origin == MaintenanceOperationOrigin.Manual)
            return MaintenancePriority.ManualOperation;
        if (kind is MaintenanceOperationKind.Backup or MaintenanceOperationKind.Cs2IntegrityCheck)
            return MaintenancePriority.BackupAndCheck;
        return MaintenancePriority.ScheduledUpdate;
    }

    private static long DefaultFreeSpaceBytes(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? 0 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return 0; }
    }

    public ValueTask DisposeAsync()
    {
        if (disposed) return ValueTask.CompletedTask;
        disposed = true;
        lifetimeCts.Cancel();
        lifetimeCts.Dispose();
        stateGate.Dispose();
        foreach (var g in baseCoordinatorGates.Values)
            g.Dispose();
        baseCoordinatorGates.Clear();
        return ValueTask.CompletedTask;
    }
}
