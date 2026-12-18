# Ciclo de Vida da Interface, do Worker e das Instâncias

## 1. Matriz de intenções operacionais (`OperationalIntentStore`)

Cada instância mantém em `operational-intent.json` (+ `.bak`) a última intenção autorizada (`ServerOperationalIntent`):

| Intenção (`ServerOperationalIntent`) | `AuthorizedForRestore` | Comportamento no arranque do Worker |
|---|---|---|
| `ShouldRun` | `true` | Se não for reconciliada como ativa e `RestorePreviouslyActiveServers=true`, é arrancada pelo Worker. |
| `ManuallyStopped` | `false` | Permanece `Stopped`; nunca é arrancada automaticamente após reinício ou recuperação. |
| `InMaintenance` | `true`/`false` | Aguarda coordenação do `MaintenanceOrchestratorService`. |
| `TemporarilySuspended` | `false` | Mantida em suspensão até libertação explícita. |
| `Failed` | conforme último estado | Sujeita à política do `AutoRecoveryCoordinator` / restauro autorizado. |
| `RecoveryBlocked` | `false` | Bloqueada pelo circuit breaker até intervenção manual (`ResetCircuitBreaker`). |

## 2. Fluxo explícito ao fechar a janela Desktop (`CloseActionDialog`)

Quando a janela principal (`MainWindow`) está ligada ao Worker autónomo (`workerModeActive && panel.IsWorkerConnected`), o evento `OnWindowClosing` apresenta `CloseActionDialog` com quatro opções claras:

1. **Fechar apenas a interface** (`WorkerCloseChoice.CloseUiOnly` — destacada quando `ContinueAfterUiClose = true`): encerra apenas o processo `CS2Servers.Desktop.exe`. O Worker, os servidores CS2, o agendador, as atualizações e os backups permanecem ativos 24/7.
2. **Parar o Worker (manter servidores CS2 ativos)** (`WorkerCloseChoice.StopWorkerKeepServers`): envia `ShutdownWorker(StopServers: false)`. Os `cs2.exe` continuam em execução (os respetivos `runtime-runs/<id>.json` e intenções `ShouldRun` são preservados para futura reconciliação), enquanto o agendador e a monitorização ficam em pausa.
3. **Parar servidores e Worker** (`WorkerCloseChoice.StopServersAndWorker`): apresenta o número de servidores ativos e um aviso amarelo explícito caso exista manutenção não-interruptível em curso (`HasActiveNonInterruptibleMaintenance`), pedindo confirmação antes de enviar `ShutdownWorker(StopServers: true)`.
4. **Cancelar** (`WorkerCloseChoice.Cancel`): mantém o gestor e os servidores inalterados.

## 3. Continuidade de logs e limite técnico do Windows

- Enquanto o Worker que lançou o `cs2.exe` permanece vivo, `InstanceObservationService` captura `stdout`/`stderr` em tempo real e persiste continuamente em disco (`<base>\instances\<id>\logs\server.log` com rotação em `.1`..`.5`).
- A aba de logs/consola e o comando IPC `GetInstanceLogs` suportam leitura do histórico em disco (incluindo deteção de histórico rotacionado), mesmo quando o Worker foi reiniciado.
- **Limite explícito documentado do Windows**: se o processo Worker morrer ou parar mantendo `cs2.exe` ativo (`StopServers: false`), os pipes anónimos de `stdout`/`stderr` ligados à instância anterior do Worker fecham-se. Após reconciliação pelo novo Worker, a continuidade de controlo (PID, métricas CPU/RAM, RCON, estado e detecção de saída inesperada) mantém-se 100%, mas os novos bytes de `stdout`/`stderr` brutos desse processo já aberto não podem ser reanexados no Windows até ao próximo arranque controlado da instância.
