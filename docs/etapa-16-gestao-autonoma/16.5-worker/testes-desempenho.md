# Testes Automatizados, Cenários Reais A–H e Desempenho

## 1. Suíte automatizada (`238/238`)

Compilação `Release` (`CS2Servers.sln`, .NET `10.0.203`) com **0 avisos** e **0 erros**, executada com `--blame-hang-timeout 15s`:

- `CS2Servers.Core.Tests`: **161/161** aprovados (`Stage165AFoundationTests`: 6 novos testes).
- `CS2Servers.Worker.Tests`: **12/12** aprovados (`Stage165BWorkerFoundationTests`: 2; `Stage165CIpcTests`: 4; `Stage165DAutonomyTests`: 6).
- `CS2Servers.Desktop.Tests`: **65/65** aprovados (`Stage165CBridgeTests`: 2; `Stage165EAutonomousUiTests`: 3 STA).

## 2. Ensaios reais em laboratório permanente (`A`–`H`)

Ambiente isolado (`CS2SERVERS_V2_DATA_DIR`) apontado para a base permanente `%LOCALAPPDATA%\CS2Servers\V2\Laboratory` (AppID `730`, Build `27459479`), com `lab-01` (porta `27115`) e `lab-02` (porta `27125`), binários autónomos publicados em `artifacts/dev/v2.2-autonomous-preview-win-x64/` (`0` ficheiros `.pdb`):

| Cenário | Descrição | Resultado real observado |
|---|---|---|
| **A** | Arranque real de 2 `cs2.exe` via IPC + segurança CLI + RCON via CFG + instância única | **Aprovado.** `lab-01` (`PID 2964`) e `lab-02` (`PID 31564`) atingiram `Ready` com identidade confirmada. `Win32_Process.CommandLine` sem `+rcon_password` (`False`) e com `+servercfgfile servermaster-lab-0x.cfg` (`True`). RCON `status` OK em ambos (`22` e `24` linhas). Segundo Worker rejeitado com código `2`. |
| **B** | Ligar/fechar interface `CS2Servers.Desktop.exe` mantendo servidores e Worker | **Aprovado.** UI ligada (`PID 29044`, `Subscribers=1`) e encerrada sem afetar `PID 2964` nem `PID 31564`. |
| **C** | Paragem manual de `lab-02`, morte forçada do Worker (`PID 2104`) e retoma com `--watchdog` | **Aprovado.** `lab-01` permaneceu vivo (`HasExited=False`); novo Worker sob `--watchdog` (`PID 14816`) reconciliou `PID 2964` sem arranque duplicado e preservou `lab-02` em `Stopped` (`ManuallyStopped`). |
| **D** | Queda forçada do `cs2.exe` reconciliado (`PID 2964`) com a UI fechada | **Aprovado após correção.** A primeira execução (`task-6912`) expôs falta de monitorização de saída em processos reconciliados; após adicionar `MonitorReconciledProcessExitAsync`, o `AutoRecoveryCoordinator` recuperou automaticamente sem UI (`RecoveredPID=14700`). |
| **E** | Automatização agendada, verificação de atualizações e backup completo sem interface | **Aprovado.** Tarefa `CleanOldLogs` executada (`Succeeded=True`), verificação de atualizações executada e backup completo criado no perfil isolado (`Lab 16.5 Headless Backup`). |
| **F** | Auditoria de ACL dos Named Pipes, envelopes hostis e redação de segredos | **Aprovado.** `GetAccessControl()` confirmou `AUTORIDADE NT\REDE Deny`, `AUTORIDADE NT\LOGON ANÔNIMO Deny` e `Emerson\EmersonPc Allow FullControl`. Rejeição de `ProtocolMismatch` e `Unauthorized`. Pesquisa em `worker.log` e `ipc-diagnostics.log`: `RCON secret leaked = False`. |
| **G** | Ensaio contínuo prolongado (`30,1 min`) com 2 `cs2.exe` reais (`22 min` headless + `8 min` com UI) | **Aprovado.** PIDs estáveis durante 30 min (`3548` e `1220`), encerramento final controlado com `Shutdown(StopServers=true)`. |
| **H** | Entrada temporária isolada de arranque automático `WindowsAutostartManager` | **Aprovado após correção.** `schtasks /SC ONLOGON` falhou sem admin no Windows 11 (`Acesso negado`); após migrar para `HKCU\...\Run` (`reg.exe`), o registo e limpeza da entrada `CS2ServersV2_Lab165_TempAutostart` funcionaram sem privilégios administrativos (`AfterEnable=True`, `AfterDisable=False`). |

## 3. Métricas comparativas nos 4 estados (medição real, sem `GC.Collect`)

| Estado operacional | Processo | CPU observada | RAM privada | Working Set | Latência IPC RTT |
|---|---|---|---|---|---|
| **Desktop apenas** (`CS2SERVERS_V2_DISABLE_WORKER=1`) | `CS2Servers.Desktop.exe` (`PID 8356`) | `0,55%` | `95,7 MiB` | `151,9 MiB` | — |
| **Worker inativo** (sem servidores ativos) | `CS2Servers.Worker.exe` (`PID 2104`) | — | `18,5 MiB` | `57,9 MiB` | `5,5 ms` |
| **Worker + 2 CS2 sem UI** | `CS2Servers.Worker.exe` (`PID 2104`) | `0,80%` | `30,4 MiB` | `75,3 MiB` | `8,8 ms` |
| **Worker + 2 CS2 com UI** (`Cenário B`) | `Worker` (`2104`) + `Desktop` (`29044`) | `0,27%` (Worker) | `36,8 MiB` (W) + `39,3 MiB` (UI) | `—` | `—` |

## 4. Evolução durante o ensaio contínuo de 30 minutos (Cenário G)

Amostragem de 1 em 1 minuto registada em `soak-metrics.csv` (`Worker PID 1724`, `lab-01 PID 3548`, `lab-02 PID 1220`, `Desktop UI PID 31540` a partir do minuto `22`):

| Minuto | Fase | CPU Worker | RAM Priv. Worker | WS Worker | RAM Priv. UI | RAM Priv. `lab-01` / `lab-02` | Latência IPC RTT |
|---|---|---|---|---|---|---|---|
| `0` | Headless | `0,78%` | `29,5 MiB` | `70,9 MiB` | — | `715,2 / 784,3 MiB` | `7,5 ms` |
| `5` | Headless | `0,06%` | `40,7 MiB` | `84,6 MiB` | — | `988,3 / 1039,3 MiB` | `10,2 ms` |
| `10` | Headless | `0,00%` | `43,0 MiB` | `86,1 MiB` | — | `989,3 / 1036,5 MiB` | `7,9 ms` |
| `15` | Headless | `0,02%` | `45,6 MiB` | `96,2 MiB` | — | `987,4 / 1034,7 MiB` | `8,9 ms` |
| `20` | Headless | `0,02%` | `44,7 MiB` | `94,9 MiB` | — | `986,9 / 1034,1 MiB` | `7,7 ms` |
| `22` | WithUI (início) | `0,02%` | `53,5 MiB` | `104,4 MiB` | `43,0 MiB` | `986,9 / 1034,1 MiB` | `10,4 ms` |
| `25` | WithUI | `0,04%` | `44,8 MiB` | `96,6 MiB` | `45,7 MiB` | `986,9 / 1034,2 MiB` | `9,0 ms` |
| `30` | WithUI | `0,02%` | `44,9 MiB` | `97,4 MiB` | `49,1 MiB` | `980,5 / 1034,8 MiB` | `7,7 ms` |

- Estabilização completa da memória do Worker em torno de `44,7–45,6 MiB` entre os minutos `14` e `30`, sem crescimento contínuo nem fugas de handles/memória.
- Consumo de CPU em regime de espera muito reduzido (`0,00%–0,06%` entre amostras de manutenção).
- **Limitação explícita sobre capturas de ecrã**: a renderização visual foi validada através de testes WPF STA (`800×600`, badges, manutenção, `CloseActionDialog`), mas não foram produzidas capturas PNG visuais do desktop durante o soak em segundo plano; também não foi efetuado reinício real completo do sistema operativo anfitrião.
