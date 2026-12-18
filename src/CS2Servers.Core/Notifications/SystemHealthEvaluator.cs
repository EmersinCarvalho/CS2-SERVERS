using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Operations;

namespace CS2Servers.Core.Notifications;

public static class SystemHealthEvaluator
{
    public static SystemHealthSummaryDto Evaluate(
        bool isWorkerModeEnabled,
        bool workerOnline,
        IReadOnlyList<InstanceRuntimeSnapshot> instances,
        IReadOnlyList<AutoRecoveryRuntimeState> recoveryStates,
        MaintenanceStoreDocument? maintenanceDoc,
        NotificationQueryResponse? notificationsSummary,
        int pendingUpdatesCount,
        DateTimeOffset capturedAtUtc)
    {
        int unread = notificationsSummary?.UnreadCount ?? 0;
        int activeCritical = notificationsSummary?.ActiveCriticalCount ?? 0;
        int activeError = notificationsSummary?.ActiveErrorCount ?? 0;
        int activeWarning = notificationsSummary?.ActiveWarningCount ?? 0;

        if (isWorkerModeEnabled && !workerOnline)
        {
            return new SystemHealthSummaryDto(
                SystemHealthState.WorkerUnavailable,
                "Worker indisponível",
                "O agente autónomo CS2Servers.Worker está desligado ou sem ligação IPC.",
                activeCritical,
                activeError,
                activeWarning,
                unread,
                "Settings",
                capturedAtUtc);
        }

        bool hasBlockedBase = maintenanceDoc is { BlockedBasesRequiringRecovery.Count: > 0 };
        bool hasCircuitBreaker = recoveryStates.Any(r => r.IsCircuitBroken);
        bool hasMaintRecovery = maintenanceDoc?.Queue.Any(q => q.State == MaintenanceOperationState.RecoveryRequired) == true;

        if (activeCritical > 0 || hasBlockedBase || hasCircuitBreaker || hasMaintRecovery)
        {
            string reason = activeCritical > 0
                ? $"{activeCritical} alerta(s) crítico(s) ativo(s) por resolver."
                : hasBlockedBase
                    ? "Existe uma base CS2 bloqueada a aguardar recuperação."
                    : hasCircuitBreaker
                        ? "Circuit breaker de recuperação automática ativo."
                        : "Manutenção requer recuperação manual.";

            return new SystemHealthSummaryDto(
                SystemHealthState.CriticalFailure,
                "Falha crítica",
                reason,
                activeCritical,
                activeError,
                activeWarning,
                unread,
                hasBlockedBase || hasMaintRecovery ? "Automations" : "Diagnostics",
                capturedAtUtc);
        }

        int failedServers = instances.Count(i => i.State is InstanceLifecycleState.Failed or InstanceLifecycleState.ExternalConflict);
        bool hasFailedMaint = maintenanceDoc?.Queue.Any(q => q.State is MaintenanceOperationState.Failed or MaintenanceOperationState.Quarantined) == true;

        if (activeError > 0 || failedServers > 0 || hasFailedMaint)
        {
            string reason = failedServers > 0
                ? $"{failedServers} instância(s) com falha ou conflito externo."
                : activeError > 0
                    ? $"{activeError} erro(s) operacional(is) ativo(s)."
                    : "Existe operação de manutenção falhada ou em quarentena.";

            return new SystemHealthSummaryDto(
                SystemHealthState.AttentionRequired,
                "Atenção necessária",
                reason,
                activeCritical,
                activeError,
                activeWarning,
                unread,
                failedServers > 0 ? "Servers" : "Notifications",
                capturedAtUtc);
        }

        var inProgressMaint = maintenanceDoc?.Queue.FirstOrDefault(q => q.State.IsInProgress());
        if (inProgressMaint is not null)
        {
            return new SystemHealthSummaryDto(
                SystemHealthState.MaintenanceInProgress,
                "Manutenção em andamento",
                inProgressMaint.Title,
                activeCritical,
                activeError,
                activeWarning,
                unread,
                "Automations",
                capturedAtUtc);
        }

        if (activeWarning > 0 || pendingUpdatesCount > 0)
        {
            string reason = activeWarning > 0
                ? $"{activeWarning} aviso(s) ativo(s) e {pendingUpdatesCount} atualização(ões) pendente(s)."
                : $"{pendingUpdatesCount} atualização(ões) disponível(is) para revisão.";

            return new SystemHealthSummaryDto(
                SystemHealthState.OperationalWithWarnings,
                "Operacional com avisos",
                reason,
                activeCritical,
                activeError,
                activeWarning,
                unread,
                pendingUpdatesCount > 0 ? "Automations" : "Notifications",
                capturedAtUtc);
        }

        return new SystemHealthSummaryDto(
            SystemHealthState.Operational,
            "Sistema operacional",
            "Todos os serviços monitorizados funcionam normalmente.",
            0,
            0,
            0,
            unread,
            "Diagnostics",
            capturedAtUtc);
    }
}
