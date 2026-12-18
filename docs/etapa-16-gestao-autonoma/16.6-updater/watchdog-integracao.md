# Integração com Worker, Orquestrador e Watchdog (`16.6`)

[Voltar ao índice](README.md)

## Orquestração de manutenção

- `MaintenanceOperationKind.ManagerSelfUpdate` é classificado em `MaintenanceCompatibilityMatrix` como **`ExclusiveBaseWrite`** com pós-validação obrigatória (`RequiresPostValidation == true`).
- Antes de iniciar o encerramento dos componentes, `SelfUpdateCoordinatorService.RequestApplyOrRollbackAsync` e `SelfUpdateApplier.ApplyPreparedAsync` verificam se existe manutenção não-interruptível ativa (ex.: atualização da Base CS2 ou SteamCMD); caso exista, a operação transita para `WaitingForMaintenance` em vez de interromper tarefas críticas em curso.

## Coordenação com `WorkerWatchdogSupervisor`

1. **`WatchdogSuspensionStore` (`watchdog-suspend.json`):** antes de encerrar o `Worker`, o `SelfUpdateApplier` adquire uma lease atómica registando `OwnerPid`, `TargetVersion`, `CreatedAtUtc` e `ExpiresAtUtc` (`15 min` por padrão). Leases expiradas ou de PIDs mortos são automaticamente invalidadas.
2. **Suspensão pré-arranque:** `WorkerWatchdogSupervisor.WaitWhileSuspendedAsync` consulta o ficheiro de suspensão antes de iniciar ou reiniciar o processo filho `CS2Servers.Worker.exe` e aguarda até que a atualização conclua.
3. **Saída limpa sem disputa:**
   - Durante `ShutdownWorkerAsync`, o `Worker` responde ao pedido IPC e termina com código `0`; o Watchdog reconhece paragem intencional (`exitCode 0`) e termina normalmente, libertando `CS2Servers.Worker.exe` e `clrjit.dll`.
   - Mesmo se o `Worker` filho terminar com código diferente de zero enquanto existe uma lease ativa em `WatchdogSuspensionStore`, `WorkerWatchdogSupervisor` regista log informativo e retorna `0` em vez de reiniciar o `Worker` durante a troca dos ficheiros.
4. **Concorrência no Updater:** `UpdaterSingleInstanceGuard` mantém `Mutex` nomeado por perfil/instalação + ficheiro `updater.lock`, impedindo dois processos `Updater` em simultâneo.

## Verificação periódica no Worker

- `WorkerRuntimeEngine` subscreve `AutomationSchedulerService.PeriodicTickAsync` para invocar `SelfUpdateCoordinatorService.OnSchedulerTickAsync` sem criar temporizadores adicionais por módulo.
- Quando existe mudança de estado relevante (`CheckNow`, `Download`, `SaveSettings`, `Cancel`, `ClearQuarantine`), o `Worker` emite `IpcEventKind.SelfUpdateChanged` para todas as sessões `Desktop` ligadas.
