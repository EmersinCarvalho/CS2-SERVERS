using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Extensions;
using CS2Servers.Core.Maintenance;
using CS2Servers.Core.Notifications;
using CS2Servers.Core.SelfUpdate;
using CS2Servers.Core.Updates;

namespace CS2Servers.Core.Governance;

public static class AutonomousProfileService
{
    public static async Task<AutonomousProfilePreviewDto> PreviewAsync(
        AutonomousOperationProfile targetProfile,
        AutonomousSettingsStore autonomousStore,
        MaintenanceOrchestratorService maintenanceOrchestrator,
        CentralUpdateCoordinatorService updateCoordinator,
        SelfUpdateCoordinatorService selfUpdateCoordinator,
        BackupMetadataStore backupStore,
        CancellationToken token = default)
    {
        var currentAuto = await autonomousStore.LoadAsync(token).ConfigureAwait(false);
        var currentMaint = maintenanceOrchestrator.GetSnapshot().Policy;
        var currentCompDoc = updateCoordinator.GetSnapshot();
        var currentSelfUpd = selfUpdateCoordinator.GetStatusSnapshot();
        var currentBk = await backupStore.LoadSettingsAsync(token).ConfigureAwait(false);

        var diffs = new List<AutonomousProfileDiffEntryDto>();
        if (targetProfile == AutonomousOperationProfile.Custom)
        {
            return new AutonomousProfilePreviewDto(
                targetProfile,
                "Modo personalizado preserva individualmente todas as definições atuais de cada módulo.",
                RequiresConfirmation: false,
                diffs);
        }

        string basePath = currentCompDoc.Components.FirstOrDefault()?.BasePhysicalPath ?? "Base ativa";

        switch (targetProfile)
        {
            case AutonomousOperationProfile.Manual:
                AddDiff(diffs, "Modo autónomo", "ContinueAfterUiClose", currentAuto.ContinueAfterUiClose.ToString(), "False");
                AddDiff(diffs, "Atualizações automáticas", "Atualizações da base/componentes",
                    currentCompDoc.BaseSettings.Values.Any(b => b.AutomaticUpdatesEnabled) ? "Ativas" : "Manual",
                    "Manual",
                    "Políticas individuais de plugins e recuperações explicitamente autorizadas são preservadas.");
                AddDiff(diffs, "Atualização do gestor", "Política", currentSelfUpd.Policy.ToString(), SelfUpdatePolicy.Manual.ToString());
                return new AutonomousProfilePreviewDto(
                    targetProfile,
                    diffs.Count == 0
                        ? "O perfil 'Manual' já corresponde às definições atuais."
                        : $"Serão revistas {diffs.Count} definição(ões) ao aplicar o perfil 'Manual'.",
                    RequiresConfirmation: diffs.Count > 0,
                    diffs,
                    AutomaticActionsSummary:
                    [
                        "Nenhuma ação automática de arranque, atualização ou manutenção é executada."
                    ],
                    ManualActionsSummary:
                    [
                        "Iniciar, parar e reiniciar servidores pela interface.",
                        "Verificar e instalar atualizações da base CS2, SteamCMD, frameworks e plugins.",
                        "Executar manutenção e backups manualmente."
                    ]);

            case AutonomousOperationProfile.Assisted:
                AddDiff(diffs, "Modo autónomo", "ContinueAfterUiClose", currentAuto.ContinueAfterUiClose.ToString(), "True");
                AddDiff(diffs, "Modo autónomo", "AutoReconnectUi", currentAuto.AutoReconnectUi.ToString(), "True");
                AddDiff(diffs, "Atualizações automáticas", $"Modo automático ({basePath})",
                    currentCompDoc.BaseSettings.Values.Any(b => b.AutomaticUpdatesEnabled) ? "Ativas" : "Manual",
                    "Manual (verificar e notificar)",
                    "Verifica periodicamente e alerta sem instalar automaticamente.");
                AddDiff(diffs, "Atualização do gestor", "Política", currentSelfUpd.Policy.ToString(), SelfUpdatePolicy.CheckAndNotify.ToString());
                return new AutonomousProfilePreviewDto(
                    targetProfile,
                    diffs.Count == 0
                        ? "O perfil 'Semiautomático' já corresponde às definições atuais."
                        : $"Serão revistas {diffs.Count} definição(ões) ao aplicar o perfil 'Semiautomático'.",
                    RequiresConfirmation: diffs.Count > 0,
                    diffs,
                    AutomaticActionsSummary:
                    [
                        "Opcionalmente iniciar o Worker com o Windows (sessão atual, HKCU Run).",
                        "Arrancar automaticamente apenas as instâncias selecionadas por instância.",
                        "Verificar periodicamente atualizações e preparar a fila de manutenção."
                    ],
                    ManualActionsSummary:
                    [
                        "Confirmar explicitamente antes de instalar atualizações da base CS2, SteamCMD, frameworks ou plugins.",
                        "Confirmar reinícios que exijam paragem de servidores ativos."
                    ]);

            case AutonomousOperationProfile.ConservativeAutonomous:
                AddDiff(diffs, "Modo autónomo", "ContinueAfterUiClose", currentAuto.ContinueAfterUiClose.ToString(), "True");
                AddDiff(diffs, "Modo autónomo", "RecoverWorkerAfterFailure", currentAuto.RecoverWorkerAfterFailure.ToString(), "True");
                AddDiff(diffs, "Modo autónomo", "RestorePreviouslyActiveServers", currentAuto.RestorePreviouslyActiveServers.ToString(), "True");
                AddDiff(diffs, "Manutenção global", "OnlyWhenNoHumanPlayers / NeverAssumeUnknownZero",
                    $"{currentMaint.OnlyWhenNoHumanPlayers}/{currentMaint.NeverAssumeUnknownPlayersZero}",
                    "True/True");
                AddDiff(diffs, "Backups", "AutoRecoveryPointsEnabled", currentBk.AutoRecoveryPointsEnabled.ToString(), "True");
                AddDiff(diffs, "Atualizações automáticas", $"Modo automático ({basePath})",
                    currentCompDoc.BaseSettings.Values.Any(b => b.AutomaticUpdatesEnabled) ? "Ativas" : "Manual",
                    "Ativas (componentes autorizados)",
                    "Plugins em modo Manual continuam bloqueados até autorização explícita no módulo Plugins.");
                string selfUpdateNote = currentSelfUpd.IsProductionChannelAuthenticated
                    ? "Canal oficial autenticado permite CheckAndNotify/Automatic conforme autorização."
                    : "Canal de produção sem chave pública autenticada: política automática do gestor permanece bloqueada em CheckAndNotify.";
                AddDiff(diffs, "Atualização do gestor", "Política", currentSelfUpd.Policy.ToString(),
                    currentSelfUpd.IsProductionChannelAuthenticated ? SelfUpdatePolicy.Automatic.ToString() : SelfUpdatePolicy.CheckAndNotify.ToString(),
                    selfUpdateNote);
                return new AutonomousProfilePreviewDto(
                    targetProfile,
                    diffs.Count == 0
                        ? "O perfil 'Automático' já corresponde às definições atuais."
                        : $"Serão revistas {diffs.Count} definição(ões) ao aplicar o perfil 'Automático'.",
                    RequiresConfirmation: diffs.Count > 0,
                    diffs,
                    AutomaticActionsSummary:
                    [
                        "Iniciar o Worker com o Windows (quando autorizado) e manter os servidores ativos mesmo após fechar a janela.",
                        "Arrancar e recuperar as instâncias selecionadas após falha (com backoff e circuit breaker).",
                        "Verificar e aplicar atualizações da base CS2, SteamCMD, frameworks e plugins autorizados na janela configurada.",
                        "Criar pontos de recuperação automáticos e respeitar a política de jogadores ligados antes de reiniciar."
                    ],
                    ManualActionsSummary:
                    [
                        "Plugins em política Manual ou Pinned continuam a exigir intervenção explícita.",
                        "Atualizações do próprio gestor permanecem bloqueadas sem canal oficial autenticado.",
                        "Resolução manual quando a base entra em Recuperação necessária ou Circuit Breaker."
                    ]);
        }

        string summary = diffs.Count == 0
            ? $"O perfil '{targetProfile}' já corresponde às definições atuais."
            : $"Serão revistas {diffs.Count} definição(ões) ao aplicar o perfil '{targetProfile}'.";

        return new AutonomousProfilePreviewDto(targetProfile, summary, RequiresConfirmation: diffs.Count > 0, diffs);
    }

    public static async Task<AutonomousProfilePreviewDto> ApplyAsync(
        ApplyAutonomousProfileRequest request,
        string? activeInstallRoot,
        AutonomousSettingsStore autonomousStore,
        MaintenanceOrchestratorService maintenanceOrchestrator,
        CentralUpdateCoordinatorService updateCoordinator,
        SelfUpdateCoordinatorService selfUpdateCoordinator,
        BackupMetadataStore backupStore,
        CancellationToken token = default)
    {
        var preview = await PreviewAsync(
            request.TargetProfile,
            autonomousStore,
            maintenanceOrchestrator,
            updateCoordinator,
            selfUpdateCoordinator,
            backupStore,
            token).ConfigureAwait(false);

        if (preview.RequiresConfirmation && !request.Confirmed)
            throw new InvalidOperationException("É necessário confirmar explicitamente as alterações do perfil antes de aplicar.");

        if (request.TargetProfile == AutonomousOperationProfile.Custom)
            return preview;

        var auto = await autonomousStore.LoadAsync(token).ConfigureAwait(false);
        var maint = maintenanceOrchestrator.GetSnapshot().Policy;
        var selfStatus = selfUpdateCoordinator.GetStatusSnapshot();
        var bkSettings = await backupStore.LoadSettingsAsync(token).ConfigureAwait(false);

        var curSelfSettings = new SelfUpdateSettingsDto(
            selfStatus.Policy,
            selfStatus.Channel,
            selfStatus.CheckIntervalHours,
            selfStatus.LastCheckUtc,
            selfStatus.NextCheckUtc,
            null,
            selfStatus.QuarantinedVersions,
            selfStatus.History);

        switch (request.TargetProfile)
        {
            case AutonomousOperationProfile.Manual:
                await autonomousStore.SaveAsync(auto with { ContinueAfterUiClose = false, UpdatedAtUtc = DateTimeOffset.UtcNow }, token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(activeInstallRoot))
                    await updateCoordinator.SetBaseAutomaticUpdatesAsync(activeInstallRoot, false, token).ConfigureAwait(false);
                await selfUpdateCoordinator.SaveSettingsAsync(curSelfSettings with { Policy = SelfUpdatePolicy.Manual }, token).ConfigureAwait(false);
                break;

            case AutonomousOperationProfile.Assisted:
                await autonomousStore.SaveAsync(auto with
                {
                    ContinueAfterUiClose = true,
                    AutoReconnectUi = true,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                }, token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(activeInstallRoot))
                    await updateCoordinator.SetBaseAutomaticUpdatesAsync(activeInstallRoot, false, token).ConfigureAwait(false);
                await selfUpdateCoordinator.SaveSettingsAsync(curSelfSettings with { Policy = SelfUpdatePolicy.CheckAndNotify }, token).ConfigureAwait(false);
                break;

            case AutonomousOperationProfile.ConservativeAutonomous:
                await autonomousStore.SaveAsync(auto with
                {
                    ContinueAfterUiClose = true,
                    RecoverWorkerAfterFailure = true,
                    RestorePreviouslyActiveServers = true,
                    AutoReconnectUi = true,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                }, token).ConfigureAwait(false);
                await maintenanceOrchestrator.UpdatePolicyAsync(maint with
                {
                    OnlyWhenNoHumanPlayers = true,
                    NeverAssumeUnknownPlayersZero = true,
                    RequireExplicitAuthorizationForDestructive = true,
                    ConnectedPlayersPolicy = ConnectedPlayersMaintenancePolicy.DeferUntilEmpty
                }, token).ConfigureAwait(false);
                await backupStore.SaveSettingsAsync(bkSettings with { AutoRecoveryPointsEnabled = true }, token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(activeInstallRoot))
                    await updateCoordinator.SetBaseAutomaticUpdatesAsync(activeInstallRoot, true, token).ConfigureAwait(false);

                // Never bypass authentication requirement for Manager Automatic updates
                var safeSelfPolicy = selfStatus.IsProductionChannelAuthenticated
                    ? SelfUpdatePolicy.Automatic
                    : SelfUpdatePolicy.CheckAndNotify;
                await selfUpdateCoordinator.SaveSettingsAsync(curSelfSettings with { Policy = safeSelfPolicy }, token).ConfigureAwait(false);
                break;
        }

        return preview;
    }

    private static void AddDiff(
        List<AutonomousProfileDiffEntryDto> list,
        string area,
        string name,
        string before,
        string after,
        string? note = null)
    {
        if (!string.Equals(before, after, StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(note))
            list.Add(new AutonomousProfileDiffEntryDto(area, name, before, after, note));
    }
}
