namespace CS2Servers.Core.Maintenance;

public static class MaintenanceStateMachine
{
    public static bool IsTerminal(this MaintenanceOperationState state) =>
        state is MaintenanceOperationState.Completed
            or MaintenanceOperationState.RolledBack
            or MaintenanceOperationState.Quarantined
            or MaintenanceOperationState.Cancelled;

    public static bool IsInProgress(this MaintenanceOperationState state) =>
        state is MaintenanceOperationState.Preparing
            or MaintenanceOperationState.BackingUp
            or MaintenanceOperationState.StoppingServers
            or MaintenanceOperationState.Applying
            or MaintenanceOperationState.RestartingServers
            or MaintenanceOperationState.Validating
            or MaintenanceOperationState.RollingBack;

    public static bool CanCancelSafely(this MaintenanceOperationState state) =>
        state is MaintenanceOperationState.Pending
            or MaintenanceOperationState.WaitingForMaintenance
            or MaintenanceOperationState.Preparing
            or MaintenanceOperationState.Deferred
            or MaintenanceOperationState.Failed;

    public static string ToDisplayLabel(this MaintenanceOperationState state) => state switch
    {
        MaintenanceOperationState.Pending => "Pendente",
        MaintenanceOperationState.WaitingForMaintenance => "A aguardar manutenção",
        MaintenanceOperationState.Preparing => "A preparar",
        MaintenanceOperationState.BackingUp => "A criar backup",
        MaintenanceOperationState.StoppingServers => "A parar servidores",
        MaintenanceOperationState.Applying => "A aplicar",
        MaintenanceOperationState.RestartingServers => "A reiniciar servidores",
        MaintenanceOperationState.Validating => "A validar",
        MaintenanceOperationState.Completed => "Concluída",
        MaintenanceOperationState.Deferred => "Adiada",
        MaintenanceOperationState.Failed => "Falhou",
        MaintenanceOperationState.RollingBack => "A reverter",
        MaintenanceOperationState.RolledBack => "Revertida",
        MaintenanceOperationState.Quarantined => "Em quarentena",
        MaintenanceOperationState.Cancelled => "Cancelada",
        MaintenanceOperationState.RecoveryRequired => "Recuperação necessária",
        _ => state.ToString()
    };

    public static string ToKindDisplayLabel(this MaintenanceOperationKind kind) => kind switch
    {
        MaintenanceOperationKind.Cs2BaseUpdate => "Atualização da base CS2",
        MaintenanceOperationKind.Cs2IntegrityCheck => "Verificação de integridade CS2",
        MaintenanceOperationKind.SteamCmdUpdate => "Atualização SteamCMD",
        MaintenanceOperationKind.FrameworkInstall => "Instalação de framework",
        MaintenanceOperationKind.FrameworkUpdate => "Atualização de framework",
        MaintenanceOperationKind.PluginInstall => "Instalação de plugin",
        MaintenanceOperationKind.PluginUpdate => "Atualização de plugin",
        MaintenanceOperationKind.PluginRemove => "Remoção de plugin",
        MaintenanceOperationKind.PluginScopeChange => "Alteração de âmbito de plugin",
        MaintenanceOperationKind.WorkshopUpdate => "Atualização Workshop",
        MaintenanceOperationKind.Backup => "Backup",
        MaintenanceOperationKind.Restore => "Restauro",
        MaintenanceOperationKind.ScheduledRestart => "Reinício programado",
        MaintenanceOperationKind.AutoRecovery => "Recuperação automática",
        MaintenanceOperationKind.ManagerSelfUpdate => "Atualização do gestor",
        MaintenanceOperationKind.InstanceStart => "Arranque de instância",
        MaintenanceOperationKind.InstanceStop => "Paragem de instância",
        MaintenanceOperationKind.InstanceRestart => "Reinício de instância",
        _ => kind.ToString()
    };

    public static bool IsValidTransition(
        MaintenanceOperationState from,
        MaintenanceOperationState to,
        bool requiresValidation)
    {
        if (from == to) return true;
        if (from.IsTerminal()) return false;

        // Enforce post-operation validation gate: cannot jump directly to Completed without Validating
        if (requiresValidation &&
            to == MaintenanceOperationState.Completed &&
            from is MaintenanceOperationState.Applying or MaintenanceOperationState.RestartingServers or MaintenanceOperationState.BackingUp or MaintenanceOperationState.StoppingServers or MaintenanceOperationState.Preparing or MaintenanceOperationState.Pending)
        {
            return false;
        }

        return (from, to) switch
        {
            (MaintenanceOperationState.Pending,
                MaintenanceOperationState.WaitingForMaintenance
                or MaintenanceOperationState.Preparing
                or MaintenanceOperationState.BackingUp
                or MaintenanceOperationState.StoppingServers
                or MaintenanceOperationState.Applying
                or MaintenanceOperationState.Deferred
                or MaintenanceOperationState.Failed
                or MaintenanceOperationState.Cancelled
                or MaintenanceOperationState.Quarantined
                or MaintenanceOperationState.RecoveryRequired) => true,

            (MaintenanceOperationState.WaitingForMaintenance,
                MaintenanceOperationState.Pending
                or MaintenanceOperationState.Preparing
                or MaintenanceOperationState.BackingUp
                or MaintenanceOperationState.StoppingServers
                or MaintenanceOperationState.Applying
                or MaintenanceOperationState.Deferred
                or MaintenanceOperationState.Failed
                or MaintenanceOperationState.Cancelled
                or MaintenanceOperationState.RecoveryRequired) => true,

            (MaintenanceOperationState.Preparing,
                MaintenanceOperationState.WaitingForMaintenance
                or MaintenanceOperationState.BackingUp
                or MaintenanceOperationState.StoppingServers
                or MaintenanceOperationState.Applying
                or MaintenanceOperationState.Validating
                or MaintenanceOperationState.Deferred
                or MaintenanceOperationState.Failed
                or MaintenanceOperationState.Quarantined
                or MaintenanceOperationState.Cancelled
                or MaintenanceOperationState.RecoveryRequired) => true,

            (MaintenanceOperationState.BackingUp,
                MaintenanceOperationState.StoppingServers
                or MaintenanceOperationState.Applying
                or MaintenanceOperationState.Validating
                or MaintenanceOperationState.Deferred
                or MaintenanceOperationState.Failed
                or MaintenanceOperationState.RollingBack
                or MaintenanceOperationState.Cancelled
                or MaintenanceOperationState.RecoveryRequired) => true,

            (MaintenanceOperationState.StoppingServers,
                MaintenanceOperationState.BackingUp
                or MaintenanceOperationState.Applying
                or MaintenanceOperationState.RestartingServers
                or MaintenanceOperationState.Deferred
                or MaintenanceOperationState.Failed
                or MaintenanceOperationState.RecoveryRequired) => true,

            (MaintenanceOperationState.Applying,
                MaintenanceOperationState.RestartingServers
                or MaintenanceOperationState.Validating
                or MaintenanceOperationState.Completed
                or MaintenanceOperationState.Failed
                or MaintenanceOperationState.RollingBack
                or MaintenanceOperationState.RolledBack
                or MaintenanceOperationState.Quarantined
                or MaintenanceOperationState.RecoveryRequired) => !requiresValidation || to != MaintenanceOperationState.Completed,

            (MaintenanceOperationState.RestartingServers,
                MaintenanceOperationState.Validating
                or MaintenanceOperationState.Completed
                or MaintenanceOperationState.Failed
                or MaintenanceOperationState.RollingBack
                or MaintenanceOperationState.RolledBack
                or MaintenanceOperationState.Quarantined
                or MaintenanceOperationState.RecoveryRequired) => !requiresValidation || to != MaintenanceOperationState.Completed,

            (MaintenanceOperationState.Validating,
                MaintenanceOperationState.Completed
                or MaintenanceOperationState.Failed
                or MaintenanceOperationState.RollingBack
                or MaintenanceOperationState.Quarantined
                or MaintenanceOperationState.RecoveryRequired) => true,

            (MaintenanceOperationState.Deferred,
                MaintenanceOperationState.Pending
                or MaintenanceOperationState.WaitingForMaintenance
                or MaintenanceOperationState.Preparing
                or MaintenanceOperationState.Cancelled
                or MaintenanceOperationState.Failed) => true,

            (MaintenanceOperationState.Failed,
                MaintenanceOperationState.Pending
                or MaintenanceOperationState.WaitingForMaintenance
                or MaintenanceOperationState.Preparing
                or MaintenanceOperationState.Deferred
                or MaintenanceOperationState.RollingBack
                or MaintenanceOperationState.Quarantined
                or MaintenanceOperationState.Cancelled
                or MaintenanceOperationState.RecoveryRequired) => true,

            (MaintenanceOperationState.RollingBack,
                MaintenanceOperationState.RolledBack
                or MaintenanceOperationState.RestartingServers
                or MaintenanceOperationState.Failed
                or MaintenanceOperationState.Quarantined
                or MaintenanceOperationState.RecoveryRequired) => true,

            (MaintenanceOperationState.RecoveryRequired,
                MaintenanceOperationState.RollingBack
                or MaintenanceOperationState.RolledBack
                or MaintenanceOperationState.Pending
                or MaintenanceOperationState.Failed
                or MaintenanceOperationState.Cancelled) => true,

            _ => false
        };
    }

    public static void AssertTransition(
        MaintenanceOperationState from,
        MaintenanceOperationState to,
        bool requiresValidation)
    {
        if (!IsValidTransition(from, to, requiresValidation))
            throw new InvalidOperationException($"Transição de estado de manutenção inválida: '{from}' → '{to}' (validação obrigatória={requiresValidation}).");
    }
}
