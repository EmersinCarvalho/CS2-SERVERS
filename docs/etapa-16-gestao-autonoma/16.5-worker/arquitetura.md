# Arquitetura Modular e Propriedade Exclusiva

## 1. Separação em 4 projetos

A solução foi dividida em quatro assemblies principais em `.NET 10`:

1. **`CS2Servers.Contracts`** (`net10.0`, zero dependências WPF):
   - Envelopes IPC (`IpcRequestEnvelope`, `IpcResponseEnvelope`, `IpcEventEnvelope`), enumerações (`IpcEventKind`, `IpcErrorCode`), allowlist `IpcCommands` e `IpcProtocol`.
   - DTOs operacionais (`WorkerStatusDto`, `AutonomousSettingsDto`, `InstanceRuntimeDto`, `InstanceObservationDto`, `OperationalSnapshotDto`, `WorkerDiagnosticsDto`, pedidos e respostas).
2. **`CS2Servers.Core`** (`net10.0`, zero dependências WPF):
   - Lógica funcional partilhada (`InstanceLifecycleManager`, `InstanceObservationService`, `RconService`, `AutoRecoveryCoordinator`, `AutomationSchedulerService`, `MaintenanceOrchestratorService`, `CentralUpdateCoordinatorService`, `BackupService`, frameworks, plugins, Workshop).
   - Novos serviços autónomos em `CS2Servers.Core.Autonomous`: `InstallationPathConfig`, `OperationalIntentStore`, `AutonomousSettingsStore`, `WorkerSingleInstanceGuard`, `WorkerFileLogger`, `WindowsAutostartManager` e `WorkerIpcClient`.
3. **`CS2Servers.Worker`** (`net10.0-windows`, `OutputType=WinExe`, `Microsoft.Extensions.Hosting` `8.0.0`):
   - Motor autónomo 24/7 sem janela nem consola por defeito (consola apenas com `--diagnostic` ou `--console`).
   - Inclui `WorkerRuntimeEngine`, `WorkerHostedService`, `WorkerWatchdogSupervisor` (`--watchdog`) e `NamedPipeIpcServer`.
4. **`CS2Servers.Desktop`** (`net10.0-windows`, WPF):
   - Cliente gráfico do Worker (`WorkerBridgeService`, `CloseActionDialog`, `AutonomousModeView` e indicador `HeaderWorkerStatusPillBtn`).
   - Mantém um modo de compatibilidade local quando `CS2Servers.Worker.exe` não está presente na pasta de execução ou `CS2SERVERS_V2_DISABLE_WORKER=1` está definido (permitindo executar testes STA isolados sem subprocesso).

## 2. Regra de propriedade exclusiva

Quando o modo Worker está ativo no Desktop (`WorkerBridgeService.ShouldUseWorkerMode()`):

- O **Worker** é o único proprietário operacional de:
  - arranque, paragem, reinício e reconciliação de `cs2.exe`;
  - sessões RCON e métricas de CPU/RAM;
  - agendador (`AutomationSchedulerService` com temporizador de 15 s);
  - verificação e instalação automática de atualizações (`CentralUpdateCoordinatorService`, `PluginAutoUpdateService`);
  - orquestrador de manutenção (`MaintenanceOrchestratorService`);
  - recuperação automática (`AutoRecoveryCoordinator`);
  - backups programados e pontos de recuperação;
  - recarga operacional de `instances.json`.
- O **Desktop** **não** inicia:
  - `observationTimer` / `metricsTimer` / `logFlushTimer` locais;
  - `lifecycle.ReconcileAllAsync`;
  - `automationScheduler.InitializeAsync(startTimer: true)` nem subscrições `PeriodicTickAsync` de atualização/manutenção;
  - reinícios automáticos do `AutoRecoveryCoordinator` local;
  - monitorização de `SystemEvents.TimeChanged` / `PowerModeChanged` sobre o agendador local.

## 3. Ficheiros de estado do modo autónomo

Sob `%LOCALAPPDATA%\CS2Servers\V2` (ou `CS2SERVERS_V2_DATA_DIR`):

- `installation-path.txt` — caminho selecionado da base CS2 (partilhado entre Worker e Desktop via `InstallationPathConfig`).
- `worker-settings.json` (+ `.bak`) — preferências persistentes (`AutonomousSettingsDto`).
- `worker-recovery.json` (+ `.bak`) — contador de quedas consecutivas e estado do circuit breaker do watchdog.
- `operational-intent.json` (+ `.bak`) — intenção autorizada por instância (`OperationalIntentStore`).
- `worker.lock` e `<BasePath>\worker-base.lock` — metadados e bloqueios exclusivos de instância única.
- `logs\worker.log` e `logs\ipc-diagnostics.log` (+ `.bak` em rotação de 2 MiB) — registos higienizados do Worker e IPC.
