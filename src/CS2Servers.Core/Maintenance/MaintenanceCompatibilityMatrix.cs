using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Maintenance;

public static class MaintenanceCompatibilityMatrix
{
    public static MaintenanceAccessClass GetAccessClass(MaintenanceOperationKind kind) => kind switch
    {
        MaintenanceOperationKind.Cs2IntegrityCheck => MaintenanceAccessClass.ReadOnly,
        MaintenanceOperationKind.SteamCmdUpdate => MaintenanceAccessClass.ExclusiveBaseWrite,
        MaintenanceOperationKind.Cs2BaseUpdate => MaintenanceAccessClass.ExclusiveBaseWrite,
        MaintenanceOperationKind.FrameworkInstall => MaintenanceAccessClass.ExclusiveBaseWrite,
        MaintenanceOperationKind.FrameworkUpdate => MaintenanceAccessClass.ExclusiveBaseWrite,
        MaintenanceOperationKind.PluginInstall => MaintenanceAccessClass.ExclusiveBaseWrite,
        MaintenanceOperationKind.PluginUpdate => MaintenanceAccessClass.ExclusiveBaseWrite,
        MaintenanceOperationKind.PluginRemove => MaintenanceAccessClass.ExclusiveBaseWrite,
        MaintenanceOperationKind.PluginScopeChange => MaintenanceAccessClass.ExclusiveBaseWrite,
        MaintenanceOperationKind.WorkshopUpdate => MaintenanceAccessClass.ExclusiveBaseWrite,
        MaintenanceOperationKind.Restore => MaintenanceAccessClass.ExclusiveBaseWrite,
        MaintenanceOperationKind.Backup => MaintenanceAccessClass.ReadOnly,
        MaintenanceOperationKind.ScheduledRestart => MaintenanceAccessClass.ProcessControl,
        MaintenanceOperationKind.AutoRecovery => MaintenanceAccessClass.ProcessControl,
        MaintenanceOperationKind.ManagerSelfUpdate => MaintenanceAccessClass.ExclusiveBaseWrite,
        MaintenanceOperationKind.InstanceStart => MaintenanceAccessClass.ProcessControl,
        MaintenanceOperationKind.InstanceStop => MaintenanceAccessClass.ProcessControl,
        MaintenanceOperationKind.InstanceRestart => MaintenanceAccessClass.ProcessControl,
        _ => MaintenanceAccessClass.ExclusiveBaseWrite
    };

    public static bool RequiresServerStop(MaintenanceOperationKind kind) => kind switch
    {
        MaintenanceOperationKind.SteamCmdUpdate => true,
        MaintenanceOperationKind.Cs2BaseUpdate => true,
        MaintenanceOperationKind.FrameworkInstall => true,
        MaintenanceOperationKind.FrameworkUpdate => true,
        MaintenanceOperationKind.PluginInstall => true,
        MaintenanceOperationKind.PluginUpdate => true,
        MaintenanceOperationKind.PluginRemove => true,
        MaintenanceOperationKind.PluginScopeChange => true,
        MaintenanceOperationKind.Restore => true,
        MaintenanceOperationKind.ScheduledRestart => true,
        MaintenanceOperationKind.AutoRecovery => true,
        // Integrity check, backup, and runtime workshop sync do not force server stop on their own
        _ => false
    };

    public static bool RequiresPostValidation(MaintenanceOperationKind kind) => kind switch
    {
        MaintenanceOperationKind.Cs2BaseUpdate => true,
        MaintenanceOperationKind.FrameworkInstall => true,
        MaintenanceOperationKind.FrameworkUpdate => true,
        MaintenanceOperationKind.PluginInstall => true,
        MaintenanceOperationKind.PluginUpdate => true,
        MaintenanceOperationKind.Restore => true,
        MaintenanceOperationKind.ScheduledRestart => true,
        MaintenanceOperationKind.AutoRecovery => true,
        MaintenanceOperationKind.ManagerSelfUpdate => true,
        _ => false
    };

    public static bool IsBatchableOnSharedBase(MaintenanceOperationKind kind) => kind switch
    {
        MaintenanceOperationKind.SteamCmdUpdate => true,
        MaintenanceOperationKind.Cs2BaseUpdate => true,
        MaintenanceOperationKind.Cs2IntegrityCheck => true,
        MaintenanceOperationKind.FrameworkInstall => true,
        MaintenanceOperationKind.FrameworkUpdate => true,
        MaintenanceOperationKind.PluginInstall => true,
        MaintenanceOperationKind.PluginUpdate => true,
        MaintenanceOperationKind.PluginRemove => true,
        MaintenanceOperationKind.WorkshopUpdate => true,
        MaintenanceOperationKind.ScheduledRestart => true,
        // Restore and AutoRecovery execute independently; Backup can follow/precede cleanly
        _ => false
    };

    public static int GetBatchOrderingRank(MaintenanceOperationKind kind) => kind switch
    {
        MaintenanceOperationKind.SteamCmdUpdate => 10,
        MaintenanceOperationKind.Cs2BaseUpdate => 20,
        MaintenanceOperationKind.Cs2IntegrityCheck => 25,
        MaintenanceOperationKind.FrameworkInstall => 30,
        MaintenanceOperationKind.FrameworkUpdate => 35,
        MaintenanceOperationKind.PluginInstall => 40,
        MaintenanceOperationKind.PluginUpdate => 45,
        MaintenanceOperationKind.PluginRemove => 48,
        MaintenanceOperationKind.PluginScopeChange => 49,
        MaintenanceOperationKind.WorkshopUpdate => 50,
        MaintenanceOperationKind.Backup => 60,
        MaintenanceOperationKind.ScheduledRestart => 70,
        MaintenanceOperationKind.AutoRecovery => 80,
        MaintenanceOperationKind.InstanceStart => 72,
        MaintenanceOperationKind.InstanceStop => 74,
        MaintenanceOperationKind.InstanceRestart => 73,
        MaintenanceOperationKind.Restore => 90,
        MaintenanceOperationKind.ManagerSelfUpdate => 95,
        _ => 100
    };

    public static int GetBatchOrderingRank(MaintenanceOperationRecord op)
    {
        if (op.Kind is MaintenanceOperationKind.FrameworkInstall or MaintenanceOperationKind.FrameworkUpdate)
        {
            var fwKind = TryMapToManagedComponent(op);
            return fwKind switch
            {
                ManagedComponentKind.MetamodSource => 30,
                ManagedComponentKind.CounterStrikeSharp => 33,
                ManagedComponentKind.Cs2Fixes => 36,
                _ => GetBatchOrderingRank(op.Kind)
            };
        }
        return GetBatchOrderingRank(op.Kind);
    }

    public static ManagedComponentKind? TryMapToManagedComponent(MaintenanceOperationRecord op) => op.Kind switch
    {
        MaintenanceOperationKind.SteamCmdUpdate => ManagedComponentKind.SteamCmd,
        MaintenanceOperationKind.Cs2BaseUpdate => ManagedComponentKind.Cs2Base,
        MaintenanceOperationKind.FrameworkInstall or MaintenanceOperationKind.FrameworkUpdate =>
            op.PayloadJson?.Contains("Metamod", StringComparison.OrdinalIgnoreCase) == true
                ? ManagedComponentKind.MetamodSource
                : op.PayloadJson?.Contains("CounterStrikeSharp", StringComparison.OrdinalIgnoreCase) == true
                    ? ManagedComponentKind.CounterStrikeSharp
                    : op.PayloadJson?.Contains("Cs2Fixes", StringComparison.OrdinalIgnoreCase) == true
                        ? ManagedComponentKind.Cs2Fixes
                        : ManagedComponentKind.MetamodSource,
        MaintenanceOperationKind.PluginInstall or MaintenanceOperationKind.PluginUpdate => ManagedComponentKind.Plugins,
        MaintenanceOperationKind.WorkshopUpdate => ManagedComponentKind.Workshop,
        _ => null
    };

    public static bool AreCompatible(
        MaintenanceOperationKind kindA,
        string canonicalBaseA,
        MaintenanceOperationKind kindB,
        string canonicalBaseB)
    {
        // Physically distinct CS2 bases execute concurrently without blocking each other
        if (!string.Equals(canonicalBaseA, canonicalBaseB, StringComparison.Ordinal))
            return true;

        var classA = GetAccessClass(kindA);
        var classB = GetAccessClass(kindB);

        // Concurrent Restore conflicts with anything on the same base
        if (kindA == MaintenanceOperationKind.Restore || kindB == MaintenanceOperationKind.Restore)
            return false;

        // ReadOnly & StagingPreparation (e.g., Backup vs Backup or ReadOnly check vs ReadOnly)
        if (kindA == MaintenanceOperationKind.Backup && kindB == MaintenanceOperationKind.Backup)
            return false; // BackupService serializes archive writes per profile

        // Backup conflicts with any ExclusiveBaseWrite (file replacement / SteamCMD / plugin/framework mutation)
        if ((kindA == MaintenanceOperationKind.Backup && classB == MaintenanceAccessClass.ExclusiveBaseWrite) ||
            (kindB == MaintenanceOperationKind.Backup && classA == MaintenanceAccessClass.ExclusiveBaseWrite))
            return false;

        // ExclusiveBaseWrite cannot run concurrently with any other ExclusiveBaseWrite or ProcessControl (AutoRecovery / ScheduledRestart)
        if (classA == MaintenanceAccessClass.ExclusiveBaseWrite &&
            classB is MaintenanceAccessClass.ExclusiveBaseWrite or MaintenanceAccessClass.ProcessControl)
            return false;

        if (classB == MaintenanceAccessClass.ExclusiveBaseWrite &&
            classA is MaintenanceAccessClass.ExclusiveBaseWrite or MaintenanceAccessClass.ProcessControl)
            return false;

        // Two ProcessControl operations on same base should serialize cleanly unless grouped
        if (classA == MaintenanceAccessClass.ProcessControl && classB == MaintenanceAccessClass.ProcessControl)
            return false;

        // Pure ReadOnly operations are compatible with ReadOnly and ProcessControl
        return true;
    }

    public static bool CanGroupTogether(MaintenanceOperationRecord first, MaintenanceOperationRecord candidate)
    {
        if (!string.Equals(first.BasePathNormalized, candidate.BasePathNormalized, StringComparison.Ordinal))
            return false;

        return IsBatchableOnSharedBase(first.Kind) && IsBatchableOnSharedBase(candidate.Kind);
    }
}
