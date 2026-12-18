# Robustez e Recuperação — 20 Cenários (Fase 16.8B)

[Voltar ao índice 16.8](README.md)

| # | Cenário | Tipo de Validação | Resultado | Evidência / Teste |
| --- | --- | --- | --- | --- |
| 1 | Encerramento normal da interface | **Real** (`CS2Servers.Desktop.exe` + `cs2.exe`) | **Aprovado** | Lab `16.8E` (`headlessWorkerOnline=true`, `headlessCs2StillReady=true`) |
| 2 | Encerramento inesperado da interface | **Real** + IPC test | **Aprovado** | Pipe quebrado não afeta Worker (`Stage168BWorkerRobustnessTests`) + Lab `16.8E` (`Kill` Desktop) |
| 3 | Falha inesperada do Worker | Simulação controlada | **Aprovado** | Exit code `1` tratado por `WorkerWatchdogSupervisor` (`Stage168BWorkerRobustnessTests`) |
| 4 | Recuperação automática pelo Watchdog | Simulação controlada + **Real** | **Aprovado** | Backoff progressivo (`2s, 5s`) e saída limpa no código `0`/`2` (`Stage168BWorkerRobustnessTests`) |
| 5 | Falha inesperada de servidor CS2 | **Real** (`cs2.exe` PID terminado) | **Aprovado** | Lab `16.7E`: `lab-01` PID `17536` recuperado no PID `33276` com resolução de alerta |
| 6 | Falhas sucessivas e circuit breaker | Simulação + IPC real | **Aprovado** | `Stage168BWorkerRobustnessTests` + testes Stage 11 (`AutoRecoveryCoordinatorTests`) |
| 7 | Perda temporária da ligação à Internet | Simulação HTTP (`NetworkDropHandler`) | **Aprovado** | `GitHubPluginInspector` falha de forma isolada sem corrupção (`Stage168BRobustnessRecoveryTests`) |
| 8 | GitHub indisponível ou rate limit (`429`) | Simulação HTTP (`429` + reset header) | **Aprovado** | Segunda chamada bloqueada localmente sem tráfego adicional (`Stage168BRobustnessRecoveryTests`) |
| 9 | SteamCMD indisponível / código saída != 0 | Simulação runner + executável | **Aprovado** | Regista estado `Falhou` e mantém `IsBaseVerified = false` (`Stage168BRobustnessRecoveryTests`) |
| 10 | Falha durante atualização de plugin | Testes automatizados `16.2` | **Aprovado** | Rollback automático e quarentena em `PluginAutoUpdateService` (Stage 16.2) |
| 11 | Falha durante atualização de framework | Testes automatizados `16.4` | **Aprovado** | Snapshot verificável e rollback SHA-256 (`FrameworkAutoUpdateService`) |
| 12 | Interrupção durante manutenção | Testes automatizados `16.3` | **Aprovado** | `InitializeAndRecoverAsync` marca estado `RecoveryRequired` sem retomar cegamente (Stage 16.3) |
| 13 | Cancelamento durante backup | Teste automatizado com `CTS` cancelado | **Aprovado** | Catálogo permanece limpo sem entradas verificadas parciais (`Stage168BRobustnessRecoveryTests`) |
| 14 | Espaço insuficiente em disco | Simulação `freeSpaceProvider` | **Aprovado** | Bloqueio antes da escrita em `Installation.InstallAsync` (`Falhou`) e `BackupService` (`IOException`) |
| 15 | Corrupção de ficheiros de estado | Testes diretos de corrupção + `.bak` | **Aprovado** | Fallback validado em `AutonomousSettingsStore`, `NotificationCenterService`, `OperationalIntentStore`, `ComponentUpdateStore`, `SelfUpdateSettingsStore` |
| 16 | Atualização defeituosa do gestor | **Real** + Simulação `16.6` | **Aprovado** | Rollback automático e quarentena de `2.2.0-lab.3` validados na Etapa `16.6` |
| 17 | Recuperação após interrupção do Updater | Testes automatizados `16.6` | **Aprovado** | Journal JSON em `CS2Servers.Updater` reverte estado consistente (Stage `16.6`) |
| 18 | Reconciliação sem arranques duplicados | **Real** + Simulação | **Aprovado** | Lab `16.8E` reabre UI com 1 processo CS2 ativo sem duplicação + `Worker_PreservesManuallyStopped` |
| 19 | Preservação de servidores parados manualmente | Teste IPC real no Worker | **Aprovado** | `OperationalIntentStore` mantém `ManuallyStopped` (`Stage168BWorkerRobustnessTests`) |
| 20 | Recuperação de tarefas pendentes pós-reabertura | Teste automatizado no `AutomationSchedulerService` | **Aprovado** | `RunOnceOnStartup` vs `Ignore` verificados após recarregamento (`Stage168BRobustnessRecoveryTests`) |

## Bug Crítico Descoberto e Corrigido na Fase 16.8B/E

- **Defeito:** [`WorkerHostedService.cs`](../../../../src/CS2Servers.Worker/WorkerHostedService.cs) ignorava o booleano `stopServers` emitido por `engine.ShutdownRequested`, passando sempre o `stopServersOnExit` inicial (`false`) para `DisposeAsync`. Em consequência, encerrar o Worker por IPC com `StopServers = true` deixava os `cs2.exe` ativos.
- **Correção:** atualizado `WorkerHostedService` para registar `if (stopServers) stopServersOnExit = true;` e validado pelo teste de regressão `WorkerHostedService_HonorsStopServersFlag_WhenRequestedViaShutdown` + nova execução limpa do ensaio `16.8E` (`ResidualCs2Processes: []`).
