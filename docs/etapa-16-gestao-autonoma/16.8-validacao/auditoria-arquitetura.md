# Auditoria Geral da Autonomia (Fase 16.8A)

[Voltar ao índice 16.8](README.md)

## Inventário de Responsabilidades (Worker vs Desktop)

| Domínio | Responsável Autónomo | Comunicação Desktop → Worker | Estado pós-auditoria |
| --- | --- | --- | --- |
| Ciclo de vida `cs2.exe` e RCON | `WorkerRuntimeEngine` | `StartInstance`, `StopInstance`, `RestartInstance`, `SendRcon` | Conforme |
| Agendador e recuperação automática | `AutomationSchedulerService` / `AutoRecoveryCoordinator` | `AutomationAction`, `SaveRecoveryPolicy`, `ResetCircuitBreaker` | **Corrigido na 16.8A** (Desktop `AutomationsView` delegava localmente; agora usa IPC quando Worker ativo) |
| Central de manutenção e atualizações | `MaintenanceOrchestratorService` / `CentralUpdateCoordinatorService` | `MaintenanceAction`, `ComponentUpdateAction` | **Corrigido na 16.8A** (`AutomationsView` roteia verificar/aplicar/repetir/cancelar/processar via `WorkerBridgeService`) |
| Backups e agendamentos de backup | `BackupService` no Worker | `BackupAction` (`Create`, `Verify`, `Delete`) + `AutomationAction` | **Corrigido na 16.8A** (`BackupsView` roteia criação/verificação/eliminação/agendamento via Worker IPC) |
| Arranque sob Watchdog | `WorkerWatchdogSupervisor` | `WorkerBridgeService` + `--watchdog` | **Corrigido na 16.8A** (`ConnectAndSyncAsync` e `StartOrRestartWorkerProcessAsync` passam `--watchdog` quando `RecoverWorkerAfterFailure = true`) |
| Paragem ordenada por IPC | `WorkerHostedService` | `ShutdownWorker(StopServers = true/false)` | **Corrigido na 16.8B/E** (`ShutdownRequested(true)` atualiza `stopServersOnExit` para parar processos CS2 geridos) |
| Notificações, Histórico e Governança | `NotificationCenterService`, `UnifiedHistoryService`, `GovernanceManagerService` | `GetNotifications`, `QueryUnifiedHistory`, `GetCentralDiagnostics`, `SaveGovernanceSettings` | Conforme |

## Problemas Identificados e Corrigidos

1. **Escrita concorrente em `AutomationsView` e `BackupsView`:** mesmo com os temporizadores locais do Desktop desligados (`startTimer: false`), cliques de criação/edição/eliminação de tarefas, criação/verificação de backups e controlo da fila de manutenção executavam diretamente nos serviços locais em processo Desktop em vez do `WorkerBridgeService`. Adicionada propriedade `ShouldDelegateToWorker` em [`AutomationsView.xaml.cs`](../../../../src/CS2Servers.Desktop/Views/AutomationsView.xaml.cs), [`BackupsView.xaml.cs`](../../../../src/CS2Servers.Desktop/Views/BackupsView.xaml.cs), [`MainWindow.xaml.cs`](../../../../src/CS2Servers.Desktop/MainWindow.xaml.cs) e [`WorkerBridgeService.cs`](../../../../src/CS2Servers.Desktop/Services/WorkerBridgeService.cs).
2. **Banner enganador em `AutomationsView`:** atualizado o texto de estado para refletir que o agendador é gerido continuamente pelo Worker 24/7.
3. **Lançamento direto sem Watchdog:** corrigido em `WorkerBridgeService.cs` para honrar `AutonomousSettings.RecoverWorkerAfterFailure`.
4. **Regressões cobertas:** [`Stage168AAutonomyAuditTests.cs`](../../../../tests/CS2Servers.Worker.Tests/Stage168AAutonomyAuditTests.cs) (`282/282` aprovados após correção).
