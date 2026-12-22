using System.Diagnostics;
using CS2Servers.Contracts;
using CS2Servers.Core;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Backups;
using CS2Servers.Core.SelfUpdate;

namespace CS2Servers.Updater;

public interface IUpdaterWorkerControl
{
    Task<WorkerStatusDto?> TryPingAsync(CancellationToken token);
    Task<OperationalSnapshotDto> GetOperationalSnapshotAsync(CancellationToken token);
    Task<string?> TryCreatePreUpdateBackupAsync(string targetVersion, CancellationToken token);
    Task ShutdownWorkerAsync(bool stopServers, string reason, CancellationToken token);
    Task<int?> LaunchWorkerAsync(string installDirectory, string profileDirectory, CancellationToken token);
    Task KillWorkerProcessAsync(int pid);
}

public sealed class DefaultUpdaterWorkerControl : IUpdaterWorkerControl
{
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private readonly string profileDirectory;

    public DefaultUpdaterWorkerControl(string profileDirectory)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
    }

    public async Task<WorkerStatusDto?> TryPingAsync(CancellationToken token)
    {
        await using var client = new WorkerIpcClient(profileDirectory);
        return await client.TryPingAsync(1500, token).ConfigureAwait(false);
    }

    public async Task<OperationalSnapshotDto> GetOperationalSnapshotAsync(CancellationToken token)
    {
        await using var client = new WorkerIpcClient(profileDirectory);
        return await client.SendAsync<OperationalSnapshotDto>(
            IpcCommands.GetOperationalSnapshot,
            null,
            IpcProtocol.DefaultRequestTimeoutMs,
            token).ConfigureAwait(false);
    }

    public async Task<string?> TryCreatePreUpdateBackupAsync(string targetVersion, CancellationToken token)
    {
        await using var client = new WorkerIpcClient(profileDirectory);
        if (await client.TryPingAsync(1000, token).ConfigureAwait(false) is null)
            return null;

        var req = new CreateBackupRequest(
            $"Pré-atualização gestor {targetVersion}",
            $"Ponto automático antes de atualizar o gestor para {targetVersion}",
            BackupMode.Full,
            BackupComponents.DefaultFull,
            BackupPortabilityMode.LocalProtected,
            IsProtected: true,
            IsRecoveryPoint: true,
            RecoveryTrigger: $"self-update-{targetVersion}");

        var resp = await client.SendAsync<GenericActionResponse>(
            IpcCommands.BackupAction,
            new GenericActionRequest("Create", null, System.Text.Json.JsonSerializer.Serialize(req, JsonOptions)),
            IpcProtocol.LongOperationTimeoutMs,
            token).ConfigureAwait(false);

        return TryParseBackupEntryId(resp.Succeeded ? resp.DataJson : null);
    }

    public static string? TryParseBackupEntryId(string? dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson))
            return null;
        var entry = System.Text.Json.JsonSerializer.Deserialize<BackupCatalogEntry>(dataJson, JsonOptions);
        return entry?.Id;
    }

    public async Task ShutdownWorkerAsync(bool stopServers, string reason, CancellationToken token)
    {
        var lockMeta = WorkerSingleInstanceGuard.TryReadActiveLockMetadata(profileDirectory);
        int? knownPid = lockMeta?.Pid;

        try
        {
            await using var client = new WorkerIpcClient(profileDirectory);
            if (await client.TryPingAsync(1000, token).ConfigureAwait(false) is not null)
                await client.SendAsync<GenericActionResponse>(
                    IpcCommands.ShutdownWorker,
                    new ShutdownWorkerRequest(stopServers, reason),
                    IpcProtocol.DefaultRequestTimeoutMs,
                    token).ConfigureAwait(false);
        }
        catch { }

        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        while (DateTimeOffset.UtcNow < deadline && !token.IsCancellationRequested)
        {
            var meta = WorkerSingleInstanceGuard.TryReadActiveLockMetadata(profileDirectory);
            if (meta is null && (!knownPid.HasValue || !IsPidAlive(knownPid.Value)))
                return;
            await Task.Delay(200, token).ConfigureAwait(false);
        }

        if (knownPid.HasValue && IsPidAlive(knownPid.Value))
        {
            try { Process.GetProcessById(knownPid.Value).Kill(entireProcessTree: false); } catch { }
            await Task.Delay(500, token).ConfigureAwait(false);
        }
    }

    public Task<int?> LaunchWorkerAsync(string installDirectory, string profileDirectory, CancellationToken token)
    {
        string workerExe = Path.Combine(Path.GetFullPath(installDirectory), "CS2Servers.Worker.exe");
        if (!File.Exists(workerExe))
            throw new FileNotFoundException("CS2Servers.Worker.exe não encontrado após substituição.", workerExe);

        var psi = new ProcessStartInfo
        {
            FileName = workerExe,
            Arguments = $"--data-dir \"{Path.GetFullPath(profileDirectory)}\"",
            WorkingDirectory = Path.GetFullPath(installDirectory),
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        var proc = Process.Start(psi);
        return Task.FromResult<int?>(proc?.Id);
    }

    public Task KillWorkerProcessAsync(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.HasExited)
                p.Kill(entireProcessTree: false);
        }
        catch { }
        return Task.CompletedTask;
    }

    private static bool IsPidAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }
}

public sealed record SelfUpdateExecutionResult(
    SelfUpdateOperationState FinalState,
    string InstalledVersionAfter,
    string Summary,
    bool RollbackExecuted,
    IReadOnlyDictionary<string, int?> ReconciledActivePids);

public sealed class SelfUpdateApplier
{
    private readonly string profileDirectory;
    private readonly string installDirectory;
    private readonly IUpdaterWorkerControl workerControl;
    private readonly SelfUpdateStateStore stateStore;
    private readonly SelfUpdateSettingsStore settingsStore;
    private readonly WatchdogSuspensionStore suspensionStore;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan validationTimeout;
    private readonly bool verifyExactWorkerVersion;
    private readonly Func<string, bool>? restoreDataBackupFunc;

    public SelfUpdateApplier(
        string profileDirectory,
        string installDirectory,
        IUpdaterWorkerControl? workerControl = null,
        TimeProvider? timeProvider = null,
        TimeSpan? validationTimeout = null,
        bool verifyExactWorkerVersion = true,
        Func<string, bool>? restoreDataBackupFunc = null)
    {
        this.profileDirectory = Path.GetFullPath(profileDirectory);
        this.installDirectory = Path.GetFullPath(installDirectory);
        this.workerControl = workerControl ?? new DefaultUpdaterWorkerControl(this.profileDirectory);
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.validationTimeout = validationTimeout ?? TimeSpan.FromSeconds(20);
        this.verifyExactWorkerVersion = verifyExactWorkerVersion;
        this.restoreDataBackupFunc = restoreDataBackupFunc;
        stateStore = new SelfUpdateStateStore(this.profileDirectory);
        settingsStore = new SelfUpdateSettingsStore(this.profileDirectory);
        suspensionStore = new WatchdogSuspensionStore(this.profileDirectory, timeProvider: this.timeProvider);
    }

    public async Task<SelfUpdateExecutionResult> ApplyPreparedAsync(
        PreparedSelfUpdatePlan plan,
        string installedVersion,
        bool bypassShadowRunner = false,
        CancellationToken token = default)
    {
        using var guard = UpdaterSingleInstanceGuard.Acquire(profileDirectory, installDirectory, plan.Manifest.Version);
        string runId = plan.RunId;
        int ownerPid = Environment.ProcessId;
        WatchdogSuspensionLease? lease = null;

        var preStatus = await workerControl.TryPingAsync(token).ConfigureAwait(false);
        OperationalSnapshotDto? preSnap = null;
        Dictionary<string, int?> preActivePids = new(StringComparer.Ordinal);
        HashSet<string> manuallyStoppedIds = new(StringComparer.Ordinal);

        if (preStatus is { IsOnline: true })
        {
            if (preStatus.HasActiveNonInterruptibleMaintenance)
            {
                await SaveStateAsync(runId, SelfUpdateOperationState.WaitingForMaintenance, installedVersion, plan.Manifest.Version,
                    plan.StagingDirectory, plan.ExtractedDirectory, null, null, null, plan.Manifest,
                    $"A aguardar fim da manutenção crítica: {preStatus.ActiveMaintenanceTitle}.", token: token).ConfigureAwait(false);
                throw new InvalidOperationException($"Atualização adiada: manutenção crítica ativa ({preStatus.ActiveMaintenanceTitle}).");
            }

            preSnap = await workerControl.GetOperationalSnapshotAsync(token).ConfigureAwait(false);
            foreach (var rt in preSnap.Instances)
            {
                if (rt.State is "Ready" or "ProcessCreated")
                    preActivePids[rt.InstanceId] = rt.ProcessId;
                if (string.Equals(rt.Intent, nameof(ServerOperationalIntent.ManuallyStopped), StringComparison.Ordinal))
                    manuallyStoppedIds.Add(rt.InstanceId);
            }
        }

        string? dataBackupId = await workerControl.TryCreatePreUpdateBackupAsync(plan.Manifest.Version, token).ConfigureAwait(false);
        lease = await suspensionStore.AcquireAsync(ownerPid, plan.Manifest.Version, TimeSpan.FromMinutes(15), "Substituição segura do gestor", token).ConfigureAwait(false);

        string backupDir = Path.Combine(installDirectory, ".updater", "backup", SanitizeSegment(installedVersion));
        var state = await SaveStateAsync(
            runId,
            SelfUpdateOperationState.StoppingComponents,
            installedVersion,
            plan.Manifest.Version,
            plan.StagingDirectory,
            plan.ExtractedDirectory,
            backupDir,
            dataBackupId,
            lease.LeaseId,
            plan.Manifest,
            $"A encerrar Worker para aplicar {plan.Manifest.Version}…",
            token: token).ConfigureAwait(false);

        int? launchedNewPid = null;
        try
        {
            // Stop running Worker cleanly while preserving cs2.exe unless manifest explicitly requires stop
            await workerControl.ShutdownWorkerAsync(
                plan.Manifest.RequiresServerStop,
                $"Atualização do gestor para {plan.Manifest.Version}",
                token).ConfigureAwait(false);

            TerminateMatchingDesktopProcesses(installDirectory);
            await WaitForInstallDirManagerProcessesToExitAsync(installDirectory, TimeSpan.FromSeconds(8), token).ConfigureAwait(false);

            state = await SaveStateAsync(
                runId,
                SelfUpdateOperationState.Applying,
                installedVersion,
                plan.Manifest.Version,
                plan.StagingDirectory,
                plan.ExtractedDirectory,
                backupDir,
                dataBackupId,
                lease.LeaseId,
                plan.Manifest,
                $"A criar snapshot da versão {installedVersion} e aplicar {plan.Manifest.Version}…",
                token: token).ConfigureAwait(false);

            SnapshotCurrentInstallation(installDirectory, backupDir);
            var stageParity = AppInstallationValidator.VerifyExecutableSuiteParity(plan.ExtractedDirectory, plan.Manifest.Version);
            bool stageHasRealPe = stageParity.VersionsByExecutable.Values.Any(v => !string.IsNullOrWhiteSpace(v));
            if (stageParity.MissingExecutables.Count > 0 || (stageHasRealPe && !stageParity.IsValid))
                throw new InvalidDataException($"Pacote de atualização incompleto ou incompatível: {stageParity.Summary}");

            AppInstallationValidator.CleanSafeV2Residuals(installDirectory);
            CopyStagingToInstallation(plan.ExtractedDirectory, installDirectory);

            var parity = AppInstallationValidator.VerifyExecutableSuiteParity(installDirectory, plan.Manifest.Version);
            bool anyRealPeVersion = parity.VersionsByExecutable.Values.Any(v => !string.IsNullOrWhiteSpace(v));
            if (parity.MissingExecutables.Count > 0 || (anyRealPeVersion && !parity.IsValid))
                throw new InvalidDataException($"Falha na verificação de paridade pós-substituição: {parity.Summary}");

            await AppInstallationValidator.WriteManifestAsync(
                installDirectory,
                plan.Manifest.Version,
                NormalizeNumericVersion(plan.Manifest.Version),
                token).ConfigureAwait(false);
            await SelfUpdateStateStore.WriteInstallVersionAsync(
                installDirectory,
                new CurrentInstallVersionRecord(plan.Manifest.Version, installedVersion, backupDir, timeProvider.GetUtcNow()),
                token).ConfigureAwait(false);

            state = await SaveStateAsync(
                runId,
                SelfUpdateOperationState.StartingWorker,
                installedVersion,
                plan.Manifest.Version,
                plan.StagingDirectory,
                plan.ExtractedDirectory,
                backupDir,
                dataBackupId,
                lease.LeaseId,
                plan.Manifest,
                $"A iniciar novo Worker v{plan.Manifest.Version}…",
                token: token).ConfigureAwait(false);

            launchedNewPid = await workerControl.LaunchWorkerAsync(installDirectory, profileDirectory, token).ConfigureAwait(false);

            state = state with
            {
                State = SelfUpdateOperationState.Validating,
                PhaseMessage = $"A validar saúde e reconciliação da versão {plan.Manifest.Version}…"
            };
            await stateStore.SaveAsync(state, token).ConfigureAwait(false);

            var (ok, reason, postSnap) = await ValidateRunningWorkerAsync(
                plan.Manifest.Version,
                plan.Manifest.RequiresServerStop ? new Dictionary<string, int?>() : preActivePids,
                manuallyStoppedIds,
                token).ConfigureAwait(false);

            if (ok)
            {
                try
                {
                    var autoSettings = await new AutonomousSettingsStore(profileDirectory).LoadAsync(token).ConfigureAwait(false);
                    string workerExe = Path.Combine(installDirectory, "CS2Servers.Worker.exe");
                    if (autoSettings.StartWithWindows && File.Exists(workerExe))
                        await new WindowsAutostartManager().ReconcileExecutablePathAsync(workerExe, profileDirectory, shouldBeEnabled: true, token: token).ConfigureAwait(false);
                }
                catch { }

                await SaveStateAsync(
                    runId,
                    SelfUpdateOperationState.Completed,
                    installedVersion,
                    plan.Manifest.Version,
                    plan.StagingDirectory,
                    plan.ExtractedDirectory,
                    backupDir,
                    dataBackupId,
                    null,
                    plan.Manifest,
                    $"Atualização para {plan.Manifest.Version} concluída e validada.",
                    token: token).ConfigureAwait(false);

                await settingsStore.AppendHistoryAsync(new SelfUpdateHistoryEntryDto(
                    plan.Manifest.Version,
                    installedVersion,
                    SelfUpdateOperationState.Completed,
                    SignatureStatus.Valid,
                    $"Atualizado com sucesso ({preActivePids.Count} servidor(es) preservados).",
                    timeProvider.GetUtcNow()), token).ConfigureAwait(false);

                var postPids = postSnap?.Instances.ToDictionary(i => i.InstanceId, i => i.ProcessId, StringComparer.Ordinal)
                    ?? new Dictionary<string, int?>();
                return new SelfUpdateExecutionResult(
                    SelfUpdateOperationState.Completed,
                    plan.Manifest.Version,
                    $"Atualização para {plan.Manifest.Version} concluída.",
                    RollbackExecuted: false,
                    postPids);
            }

            // Validation failed -> automatic rollback + quarantine
            stateStore.Log("WARN", "Validate", $"Nova versão {plan.Manifest.Version} falhou validação ({reason}). A executar rollback automático…");
            return await ExecuteRollbackInternalAsync(
                runId,
                installedVersion,
                plan.Manifest.Version,
                backupDir,
                dataBackupId,
                plan.Manifest.IrreversibleDataMigration,
                launchedNewPid,
                preActivePids,
                manuallyStoppedIds,
                reason,
                plan.Manifest,
                lease.LeaseId,
                quarantineTarget: true,
                token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stateStore.Log("ERROR", "Apply", $"Falha durante aplicação de {plan.Manifest.Version}: {ex.Message}");
            if (Directory.Exists(backupDir) && File.Exists(Path.Combine(backupDir, "CS2Servers.Worker.exe")))
            {
                return await ExecuteRollbackInternalAsync(
                    runId,
                    installedVersion,
                    plan.Manifest.Version,
                    backupDir,
                    dataBackupId,
                    plan.Manifest.IrreversibleDataMigration,
                    launchedNewPid,
                    preActivePids,
                    manuallyStoppedIds,
                    ex.Message,
                    plan.Manifest,
                    lease.LeaseId,
                    quarantineTarget: true,
                    CancellationToken.None).ConfigureAwait(false);
            }

            await SaveStateAsync(
                runId,
                SelfUpdateOperationState.Failed,
                installedVersion,
                plan.Manifest.Version,
                plan.StagingDirectory,
                plan.ExtractedDirectory,
                backupDir,
                dataBackupId,
                null,
                plan.Manifest,
                $"Falha na atualização: {ex.Message}",
                ex.Message,
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (lease is not null)
                await suspensionStore.ReleaseAsync(lease.LeaseId, ownerPid, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<SelfUpdateExecutionResult> RollbackManualAsync(CancellationToken token = default)
    {
        var marker = SelfUpdateStateStore.TryReadInstallVersion(installDirectory)
            ?? throw new InvalidOperationException("Sem registo de versão instalada anterior para rollback.");
        if (string.IsNullOrWhiteSpace(marker.BackupDirectory) || string.IsNullOrWhiteSpace(marker.PreviousVersion) || !Directory.Exists(marker.BackupDirectory))
            throw new InvalidOperationException("Snapshot da versão anterior indisponível.");

        using var guard = UpdaterSingleInstanceGuard.Acquire(profileDirectory, installDirectory, marker.PreviousVersion);
        var lease = await suspensionStore.AcquireAsync(Environment.ProcessId, marker.PreviousVersion, TimeSpan.FromMinutes(10), "Rollback manual do gestor", token).ConfigureAwait(false);
        try
        {
            var preStatus = await workerControl.TryPingAsync(token).ConfigureAwait(false);
            Dictionary<string, int?> preActive = new(StringComparer.Ordinal);
            HashSet<string> manualIds = new(StringComparer.Ordinal);
            if (preStatus is { IsOnline: true })
            {
                var preSnap = await workerControl.GetOperationalSnapshotAsync(token).ConfigureAwait(false);
                foreach (var rt in preSnap.Instances)
                {
                    if (rt.State is "Ready" or "ProcessCreated") preActive[rt.InstanceId] = rt.ProcessId;
                    if (string.Equals(rt.Intent, nameof(ServerOperationalIntent.ManuallyStopped), StringComparison.Ordinal)) manualIds.Add(rt.InstanceId);
                }
            }

            await workerControl.ShutdownWorkerAsync(false, $"Rollback para {marker.PreviousVersion}", token).ConfigureAwait(false);
            TerminateMatchingDesktopProcesses(installDirectory);
            await WaitForInstallDirManagerProcessesToExitAsync(installDirectory, TimeSpan.FromSeconds(8), token).ConfigureAwait(false);

            return await ExecuteRollbackInternalAsync(
                Guid.NewGuid().ToString("N")[..12],
                marker.PreviousVersion,
                marker.Version,
                marker.BackupDirectory,
                null,
                false,
                null,
                preActive,
                manualIds,
                "Rollback solicitado pelo administrador",
                null,
                lease.LeaseId,
                quarantineTarget: false,
                token).ConfigureAwait(false);
        }
        finally
        {
            await suspensionStore.ReleaseAsync(lease.LeaseId, Environment.ProcessId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public async Task<SelfUpdateExecutionResult> RecoverInterruptedAsync(CancellationToken token = default)
    {
        string fallbackVer = SelfUpdateStateStore.TryReadInstallVersion(installDirectory)?.Version ?? AppMetadata.Version;
        var state = await stateStore.LoadAsync(fallbackVer, installDirectory, token).ConfigureAwait(false);

        switch (state.State)
        {
            case SelfUpdateOperationState.Idle:
            case SelfUpdateOperationState.Completed:
            case SelfUpdateOperationState.RolledBack:
                if (!string.IsNullOrWhiteSpace(state.WatchdogLeaseId))
                    await suspensionStore.ReleaseAsync(state.WatchdogLeaseId, Environment.ProcessId, token).ConfigureAwait(false);
                return new SelfUpdateExecutionResult(state.State, fallbackVer, "Nenhuma operação interrompida pendente.", false, new Dictionary<string, int?>());

            case SelfUpdateOperationState.Downloading:
            case SelfUpdateOperationState.Verifying:
                if (!string.IsNullOrWhiteSpace(state.StagingDirectory) && Directory.Exists(state.StagingDirectory))
                {
                    foreach (string part in Directory.EnumerateFiles(state.StagingDirectory, "*.part", SearchOption.AllDirectories))
                    {
                        try { File.Delete(part); } catch { }
                    }
                }
                await SaveStateAsync(state.ActiveRunId, SelfUpdateOperationState.Failed, state.PreviousVersion, state.TargetVersion,
                    state.StagingDirectory, state.ExtractedPackageDirectory, state.InstallBackupDirectory, state.DataBackupId, null, state.Manifest,
                    "Transferência interrompida limpa de forma segura.", "Interrompido durante transferência.", token).ConfigureAwait(false);
                return new SelfUpdateExecutionResult(SelfUpdateOperationState.Failed, state.PreviousVersion, "Transferência interrompida recuperada sem alterar instalação.", false, new Dictionary<string, int?>());

            case SelfUpdateOperationState.Prepared:
            case SelfUpdateOperationState.WaitingForMaintenance:
                if (!string.IsNullOrWhiteSpace(state.WatchdogLeaseId))
                    await suspensionStore.ReleaseAsync(state.WatchdogLeaseId, Environment.ProcessId, token).ConfigureAwait(false);
                return new SelfUpdateExecutionResult(SelfUpdateOperationState.Prepared, state.PreviousVersion, "Atualização preparada preservada.", false, new Dictionary<string, int?>());

            default:
            {
                // Interrupted in StoppingComponents / Applying / StartingWorker / Validating / RollingBack
                using var guard = UpdaterSingleInstanceGuard.Acquire(profileDirectory, installDirectory, state.TargetVersion);
                try
                {
                    if (!string.IsNullOrWhiteSpace(state.InstallBackupDirectory) &&
                        Directory.Exists(state.InstallBackupDirectory) &&
                        File.Exists(Path.Combine(state.InstallBackupDirectory, "CS2Servers.Worker.exe")))
                    {
                        await workerControl.ShutdownWorkerAsync(false, "Recuperação de atualização interrompida", token).ConfigureAwait(false);
                        return await ExecuteRollbackInternalAsync(
                            state.ActiveRunId,
                            state.PreviousVersion,
                            state.TargetVersion ?? "desconhecida",
                            state.InstallBackupDirectory,
                            state.DataBackupId,
                            state.DataMigrated,
                            null,
                            new Dictionary<string, int?>(),
                            new HashSet<string>(StringComparer.Ordinal),
                            $"Recuperação automática após interrupção no estado {state.State}.",
                            state.Manifest,
                            state.WatchdogLeaseId,
                            quarantineTarget: true,
                            token).ConfigureAwait(false);
                    }

                    var idle = SelfUpdateStateRecord.CreateIdle(state.PreviousVersion, installDirectory, timeProvider.GetUtcNow());
                    await stateStore.SaveAsync(idle, token).ConfigureAwait(false);
                    return new SelfUpdateExecutionResult(SelfUpdateOperationState.Idle, state.PreviousVersion, "Estado limpo sem alterações aplicadas.", false, new Dictionary<string, int?>());
                }
                finally
                {
                    if (!string.IsNullOrWhiteSpace(state.WatchdogLeaseId))
                        await suspensionStore.ReleaseAsync(state.WatchdogLeaseId, Environment.ProcessId, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<SelfUpdateExecutionResult> ExecuteRollbackInternalAsync(
        string runId,
        string previousVersion,
        string faultyTargetVersion,
        string backupDir,
        string? dataBackupId,
        bool dataMigrated,
        int? faultyWorkerPid,
        IReadOnlyDictionary<string, int?> preActivePids,
        IReadOnlySet<string> manuallyStoppedIds,
        string reason,
        SelfUpdateManifest? manifest,
        string? watchdogLeaseId,
        bool quarantineTarget,
        CancellationToken token)
    {
        await SaveStateAsync(runId, SelfUpdateOperationState.RollingBack, previousVersion, faultyTargetVersion, null, null, backupDir, dataBackupId, watchdogLeaseId, manifest,
            $"A executar rollback para {previousVersion}: {reason}", reason, token).ConfigureAwait(false);

        if (faultyWorkerPid.HasValue)
            await workerControl.KillWorkerProcessAsync(faultyWorkerPid.Value).ConfigureAwait(false);
        await workerControl.ShutdownWorkerAsync(false, "Rollback automático", token).ConfigureAwait(false);
        TerminateMatchingDesktopProcesses(installDirectory);

        CopyStagingToInstallation(backupDir, installDirectory);
        await SelfUpdateStateStore.WriteInstallVersionAsync(
            installDirectory,
            new CurrentInstallVersionRecord(previousVersion, null, null, timeProvider.GetUtcNow()),
            token).ConfigureAwait(false);

        if (dataMigrated && !string.IsNullOrWhiteSpace(dataBackupId) && restoreDataBackupFunc is not null)
            restoreDataBackupFunc(dataBackupId);

        if (quarantineTarget && !string.IsNullOrWhiteSpace(faultyTargetVersion))
            await settingsStore.QuarantineVersionAsync(faultyTargetVersion, token).ConfigureAwait(false);

        await workerControl.LaunchWorkerAsync(installDirectory, profileDirectory, token).ConfigureAwait(false);
        var (recOk, recReason, postSnap) = await ValidateRunningWorkerAsync(previousVersion, preActivePids, manuallyStoppedIds, token).ConfigureAwait(false);

        var finalState = recOk ? SelfUpdateOperationState.RolledBack : SelfUpdateOperationState.RecoveryRequired;
        string finalMsg = recOk
            ? $"Rollback para {previousVersion} concluído ({reason}). Versão {faultyTargetVersion} em quarentena={quarantineTarget}."
            : $"CRÍTICO: rollback para {previousVersion} falhou validação ({recReason}). RecoveryRequired.";

        await SaveStateAsync(runId, finalState, previousVersion, faultyTargetVersion, null, null, backupDir, dataBackupId, null, manifest, finalMsg, reason, token).ConfigureAwait(false);
        await settingsStore.AppendHistoryAsync(new SelfUpdateHistoryEntryDto(
            faultyTargetVersion,
            previousVersion,
            finalState,
            manifest is not null ? SignatureStatus.Valid : SignatureStatus.NotVerified,
            finalMsg,
            timeProvider.GetUtcNow()), token).ConfigureAwait(false);

        var postPids = postSnap?.Instances.ToDictionary(i => i.InstanceId, i => i.ProcessId, StringComparer.Ordinal)
            ?? new Dictionary<string, int?>();
        return new SelfUpdateExecutionResult(finalState, previousVersion, finalMsg, RollbackExecuted: true, postPids);
    }

    private async Task<(bool Ok, string Reason, OperationalSnapshotDto? Snapshot)> ValidateRunningWorkerAsync(
        string expectedVersion,
        IReadOnlyDictionary<string, int?> expectedActivePids,
        IReadOnlySet<string> manuallyStoppedIds,
        CancellationToken token)
    {
        var deadline = timeProvider.GetUtcNow().Add(validationTimeout);
        while (timeProvider.GetUtcNow() < deadline && !token.IsCancellationRequested)
        {
            var status = await workerControl.TryPingAsync(token).ConfigureAwait(false);
            if (status is { IsOnline: true })
            {
                if (verifyExactWorkerVersion && !string.Equals(status.Version, expectedVersion, StringComparison.OrdinalIgnoreCase))
                    return (false, $"Versão em execução ({status.Version}) difere da esperada ({expectedVersion}).", null);

                if (status.ProtocolVersion != IpcProtocol.CurrentVersion)
                    return (false, $"Protocolo IPC incompatível ({status.ProtocolVersion}).", null);

                if (status.Services.Any(s => string.Equals(s.HealthState, "Failed", StringComparison.OrdinalIgnoreCase)))
                    return (false, "Um ou mais serviços internos do Worker falharam o health-check.", null);

                try
                {
                    var snap = await workerControl.GetOperationalSnapshotAsync(token).ConfigureAwait(false);
                    foreach (var kv in expectedActivePids)
                    {
                        var rt = snap.Instances.FirstOrDefault(i => i.InstanceId == kv.Key);
                        if (rt is null || rt.State is not ("Ready" or "ProcessCreated"))
                            continue; // Wait slightly if still reconciling
                        if (kv.Value.HasValue && rt.ProcessId.HasValue && kv.Value.Value != rt.ProcessId.Value)
                            return (false, $"PID da instância '{kv.Key}' mudou inesperadamente durante atualização sem paragem ({kv.Value} -> {rt.ProcessId}).", snap);
                    }

                    bool allActiveReconciled = expectedActivePids.All(kv =>
                        snap.Instances.Any(i => i.InstanceId == kv.Key && i.State is "Ready" or "ProcessCreated"));
                    if (!allActiveReconciled)
                    {
                        await Task.Delay(300, token).ConfigureAwait(false);
                        continue;
                    }

                    foreach (string mId in manuallyStoppedIds)
                    {
                        var rt = snap.Instances.FirstOrDefault(i => i.InstanceId == mId);
                        if (rt is not null && rt.State is "Ready" or "ProcessCreated" or "StartRequested")
                            return (false, $"Instância manualmente parada '{mId}' foi arrancada indevidamente.", snap);
                    }

                    return (true, "OK", snap);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await Task.Delay(300, token).ConfigureAwait(false);
                    continue;
                }
            }

            await Task.Delay(250, token).ConfigureAwait(false);
        }

        return (false, $"Timeout ({validationTimeout.TotalSeconds:F0}s) a aguardar arranque/saúde do Worker {expectedVersion}.", null);
    }

    public static bool IsRunningInsideInstallDir(string installDirectory)
    {
        string baseDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        string instDir = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar);
        return string.Equals(baseDir, instDir, StringComparison.OrdinalIgnoreCase);
    }

    public static string StageShadowRunnerCopy(string installDirectory, string runId)
    {
        string shadowDir = Path.Combine(Path.GetTempPath(), $"CS2ServersV2_UpdaterShadow_{runId}");
        if (Directory.Exists(shadowDir))
            Directory.Delete(shadowDir, recursive: true);
        Directory.CreateDirectory(shadowDir);

        foreach (string file in Directory.EnumerateFiles(installDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (name.StartsWith("unins", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Contains("Desktop", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Contains("Worker", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(shadowDir, name), overwrite: true);
        }
        return Path.Combine(shadowDir, "CS2Servers.Updater.exe");
    }

    private static void SnapshotCurrentInstallation(string installDirectory, string backupDir)
    {
        if (Directory.Exists(backupDir))
            Directory.Delete(backupDir, recursive: true);
        Directory.CreateDirectory(backupDir);

        CopyTreeFiltered(installDirectory, backupDir, skipReserved: true);
    }

    private static void CopyStagingToInstallation(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        CopyTreeFiltered(sourceDir, destDir, skipReserved: true);
    }

    public static async Task WaitForInstallDirManagerProcessesToExitAsync(
        string installDirectory,
        TimeSpan graceTimeout,
        CancellationToken token = default)
    {
        string fullInstall = Path.GetFullPath(installDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        int selfPid = Environment.ProcessId;
        var deadline = DateTimeOffset.UtcNow.Add(graceTimeout);

        while (DateTimeOffset.UtcNow < deadline && !token.IsCancellationRequested)
        {
            if (!AnyInstallDirManagerAlive(fullInstall, selfPid))
                return;
            await Task.Delay(150, token).ConfigureAwait(false);
        }

        // Force-close ONLY CS2Servers manager executables residing directly inside installDir (never external tools or cs2.exe)
        foreach (string name in new[] { "CS2Servers.Worker", "CS2Servers.Updater", "CS2Servers.Desktop" })
        {
            foreach (var proc in Process.GetProcessesByName(name))
            {
                try
                {
                    if (proc.Id == selfPid || proc.HasExited) continue;
                    string? exe = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(exe) &&
                        Path.GetFullPath(exe).StartsWith(fullInstall, StringComparison.OrdinalIgnoreCase))
                    {
                        proc.Kill(entireProcessTree: false);
                        proc.WaitForExit(3000);
                    }
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
    }

    private static bool AnyInstallDirManagerAlive(string fullInstallPrefix, int selfPid)
    {
        foreach (string name in new[] { "CS2Servers.Worker", "CS2Servers.Updater", "CS2Servers.Desktop" })
        {
            foreach (var proc in Process.GetProcessesByName(name))
            {
                try
                {
                    if (proc.Id == selfPid || proc.HasExited) continue;
                    string? exe = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(exe) &&
                        Path.GetFullPath(exe).StartsWith(fullInstallPrefix, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        return false;
    }

    private static void CopyTreeFiltered(string srcRoot, string dstRoot, bool skipReserved)
    {
        foreach (string dir in Directory.EnumerateDirectories(srcRoot, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(dir);
            if (skipReserved && name is ".updater" or "logs" or "staging")
                continue;
            CopyTreeFiltered(dir, Path.Combine(dstRoot, name), skipReserved: false);
        }

        Directory.CreateDirectory(dstRoot);
        foreach (string file in Directory.EnumerateFiles(srcRoot, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (skipReserved && name.StartsWith("unins", StringComparison.OrdinalIgnoreCase))
                continue;
            CopyFileWithRetry(file, Path.Combine(dstRoot, name));
        }
    }

    private static void CopyFileWithRetry(string sourceFile, string destFile)
    {
        const int maxAttempts = 6;
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(sourceFile, destFile, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(200);
            }
        }
    }

    private static void TerminateMatchingDesktopProcesses(string installDirectory)
    {
        string targetExe = Path.GetFullPath(Path.Combine(installDirectory, "CS2Servers.Desktop.exe"));
        foreach (var proc in Process.GetProcessesByName("CS2Servers.Desktop"))
        {
            try
            {
                string? path = proc.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path) &&
                    string.Equals(Path.GetFullPath(path), targetExe, StringComparison.OrdinalIgnoreCase))
                {
                    proc.Kill(entireProcessTree: false);
                    proc.WaitForExit(3000);
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }
    }

    private async Task<SelfUpdateStateRecord> SaveStateAsync(
        string runId,
        SelfUpdateOperationState state,
        string previousVersion,
        string? targetVersion,
        string? stagingDir,
        string? extractedDir,
        string? backupDir,
        string? dataBackupId,
        string? watchdogLeaseId,
        SelfUpdateManifest? manifest,
        string message,
        string? lastError = null,
        CancellationToken token = default)
    {
        var rec = new SelfUpdateStateRecord(
            runId,
            state,
            previousVersion,
            targetVersion,
            installDirectory,
            stagingDir,
            extractedDir,
            backupDir,
            dataBackupId,
            watchdogLeaseId,
            manifest?.RequiresServerStop ?? false,
            manifest?.IrreversibleDataMigration ?? false,
            manifest is not null ? SignatureStatus.Valid : SignatureStatus.NotVerified,
            message,
            lastError,
            manifest,
            timeProvider.GetUtcNow(),
            timeProvider.GetUtcNow());
        await stateStore.SaveAsync(rec, token).ConfigureAwait(false);
        return rec;
    }

    private static string NormalizeNumericVersion(string version)
    {
        string core = version.Split('-', '+')[0].Trim();
        var parts = core.Split('.').ToList();
        while (parts.Count < 4) parts.Add("0");
        return string.Join('.', parts.Take(4));
    }

    private static string SanitizeSegment(string s)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        return new string(s.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }
}
