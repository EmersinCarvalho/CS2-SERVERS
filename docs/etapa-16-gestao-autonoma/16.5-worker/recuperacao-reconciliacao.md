# Recuperação Automática e Reconciliação sem Duplicação

## 1. Fluxo no arranque do Worker (`WorkerRuntimeEngine.StartAsync`)

1. Adquire os bloqueios exclusivos de instância única (`WorkerSingleInstanceGuard`: `worker.lock` por perfil + `worker-base.lock` por caminho físico normalizado da base CS2).
2. Lê perfis desencriptados via DPAPI (`ProfileStore.ReadAsync`) e inicializa fila persistente do `MaintenanceOrchestratorService`, `PluginAutoUpdateService`, `CentralUpdateCoordinatorService` e `AutomationSchedulerService`.
3. Executa `InstanceLifecycleManager.ReconcileAllAsync(...)` em duas fases (processos reconhecidos por PID + `StartTimeUtc` ± 2 s + caminho `cs2.exe`, seguido de classificação de conflitos externos).
4. Atualiza `OperationalIntentStore`: instâncias reconciliadas como ativas mantêm `ShouldRun` (`AuthorizedForRestore = true`).
5. Se `RestorePreviouslyActiveServers = true`, percorre apenas instâncias com `Intent == ShouldRun && AuthorizedForRestore == true` que ainda não estejam ativas nem com circuit breaker aberto; instâncias `ManuallyStopped` permanecem `Stopped`.

## 2. Correção descoberta na validação real (Monitorização de processos reconciliados)

Durante o **Cenário D em laboratório real** (`task-6912`), identificou-se uma lacuna em `InstanceLifecycleManager.ReconcileAllAsync`:

- **Problema observado**: após queda simulada do Worker (`PID 31364`), o novo Worker sob `--watchdog` reconciliou corretamente o `cs2.exe` `lab-01` (`PID 31244`). Contudo, ao matar seguidamente o processo `cs2.exe` reconciliado, o servidor não passou para `InstanceLifecycleState.Failed` porque um processo reconciliado não possui objeto `IManagedProcess` filho nem evento `Process.Exited`. Como consequência, `AutoRecoveryCoordinator` não era notificado.
- **Correção aplicada em `InstanceLifecycleManager.cs`**:
  - Adicionado `MonitorReconciledProcessExitAsync` associado a `ManagedRuntime.ReconciledMonitorCts`, com `PeriodicTimer` (1 s em produção, configurável nos testes) que revalida identidade (`PID`, `ExecutablePath` e `StartTimeUtc`).
  - Se o processo reconciliado terminar inesperadamente fora de `Stopping`/`DisposeAsync`, o gestor liberta o `RuntimeLease`, remove `runtime-runs/<id>.json`, transita o estado para `InstanceLifecycleState.Failed` e dispara `SnapshotChanged`.
  - Paragens manuais (`StopAsync`), novos arranques (`StartAsync`) e `DetachAllAsync` cancelam `ReconciledMonitorCts` antes de terminar/desanexar, evitando falsos positivos de falha.
- **Validação**:
  - Novo teste unitário `ReconciledProcessCrash_TransitionsToFailed_AndTriggersHeadlessAutoRecovery` (`Stage165DAutonomyTests`) aprovado.
  - Repetição em laboratório real (**Cenário D** em `task-6981`): morte forçada do `cs2.exe` reconciliado (`PID 2964`) disparou recuperação automática autónoma sem interface gráfica (`RecoveredPID=14700` operacional em porta `27115`).
