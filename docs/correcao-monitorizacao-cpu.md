# Correção da Monitorização da CPU (`v2.2.7`)

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Entrega `v2.2.7`](entrega-v2.2.7.md) · [Notas `v2.2.7`](release/v2.2.7.md)

## Sintoma reportado

No painel lateral direito do Dashboard, no cartão **Sistema**, a utilização da **CPU** exibia `—` permanentemente, mesmo com o **Worker online** e servidores CS2 em execução. As métricas de **RAM** e **Latência** continuavam a ser apresentadas.

## Causa raiz

Comparando o comportamento anterior em modo local (`v2.1.0`) com a arquitetura autónoma por IPC (`v2.2.0`–`v2.2.6`):

1. **Modo local (`v2.1.0`):** `ProfileActions.cs` executava `metricsTimer` a cada `2,5–5 s`, chamando `observation.SampleActiveInstancesAndManager(...)` e atualizando `panel.ManagerCpuText` / `panel.ShellCpuPercent` através do evento `observation.ManagerMetricsUpdated`.
2. **Modo Worker IPC (`v2.2.0`–`v2.2.6`):**
   - No arranque, `WorkerRuntimeEngine.StartAsync()` invocava `observation.SampleActiveInstancesAndManager(...)` **uma única vez**. Como ainda não existia amostra anterior (`prevManagerSample == null`), o `CpuPercent` inicial era legitimamente `null` (apresentado como `—`), enquanto `PrivateMemorySize64` e a latência IPC (`LastRoundTripMs`) já tinham valor disponível.
   - `WorkerRuntimeEngine.SubscribeCoreEvents()` subscrevia apenas `observation.ObservationUpdated` (métricas individuais das instâncias CS2), mas **nunca subscrevia `observation.ManagerMetricsUpdated`** nem emitia `IpcEventKind.WorkerStatusChanged` nos ciclos periódicos de `5 s` do `observationTimer`.
   - Assim, o Desktop recebia `CpuPercent = null` na sincronização inicial e nunca mais recebia atualizações periódicas de estado do Worker, deixando a CPU permanentemente em `—` (e congelando também RAM e tempo ativo do Worker).
3. **Sobrecarga evitável detetada:** `WorkerRuntimeEngine.GetWorkerStatus()` executava `autonomousSettingsStore.LoadAsync().GetAwaiter().GetResult()` e `WorkerSingleInstanceGuard.ResolveCurrentWindowsIdentity()` de forma síncrona em cada chamada.

## Âmbito real de cada métrica

| Área / Rótulo | Processo medido | Não representa |
| --- | --- | --- |
| **Sistema → CPU (Worker) / RAM (Worker) / Latência IPC** (modo autónomo) | Processo **`CS2Servers.Worker.exe`** (PID indicado no subtítulo) e latência round-trip IPC Named Pipe. | Não é a CPU/RAM global do Windows nem o consumo dos servidores `cs2.exe`. |
| **Sistema → CPU (Gestor) / RAM (Gestor) / Latência UI** (modo local) | Processo **`CS2Servers.Desktop.exe`** e tempo de resposta do Dispatcher WPF. | Não é a CPU/RAM global do Windows nem o consumo dos servidores `cs2.exe`. |
| **Sistema → Servidores CS2** (linha condicional quando há servidores ativos) | Soma confirmada de CPU% e RAM privada das instâncias CS2 ativas (`ProcessCreated`/`Ready`). Mostra `—` quando ainda sem amostra confirmada e `+` se parte das instâncias não tiver amostra confirmada. | Não inventa `0%` quando uma instância ainda está a medir. |
| **Página do servidor → CPU do servidor / RAM do servidor** | Processo **`cs2.exe`** individual da instância selecionada. | Não inclui Worker nem Desktop. |

A diferença entre `0,0%` real e métrica indisponível é preservada rigorosamente:
- **`null` (indisponível / primeira amostra sem delta):** texto `—` e barra de progresso oculta (`Collapsed`).
- **`0.0` (amostra válida com 0 ms de CPU num intervalo `> 10 ms`):** texto `0,0%` e barra de progresso visível a `0`.
- **Worker offline / desconectado:** texto `Offline`, subtítulo `Gestor · Worker offline` e barra oculta.

## Solução implementada

- **`src/CS2Servers.Core/Observation/InstanceObservationService.cs`:**
  - Quando não é injetado um relógio personalizado (`clock is null`), o intervalo `wallMs` em `SampleManager` passa a usar `Stopwatch.GetTimestamp()` / `Stopwatch.GetElapsedTime(...)` (relógio monotónico imune a saltos NTP).
  - Mantém o uso do relógio injetado nos testes unitários determinísticos.
- **`src/CS2Servers.Worker/WorkerRuntimeEngine.cs` e `src/CS2Servers.Worker/Ipc/NamedPipeIpcServer.cs`:**
  - Subscrição de `observation.ManagerMetricsUpdated` em `SubscribeCoreEvents()` para emitir `IpcEventKind.WorkerStatusChanged` com o estado atualizado do Worker (`CpuPercent`, `PrivateMemoryMb`, `WorkingSetMb`, `UptimeSeconds`).
  - **Baixo consumo em execução 24/7:** quando o servidor IPC está anexado (`ipcServerAttached != 0`) e **não existe UI subscrita** (`activeEventSubscribers <= 0`), o Worker salta completamente a serialização e emissão periódica de `WorkerStatusChanged`.
  - Primeiro tick do `observationTimer` reduzido para **`1 s`** (para obter uma primeira percentagem real logo após o arranque do Worker), mantendo período estacionário de **`5 s`**.
  - Cache em memória de `cachedAutonomousSettings`, `cachedUserSid` e `cachedWindowsAccount` (eliminando leitura de disco síncrona e `.GetAwaiter().GetResult()` em `GetWorkerStatus()`).
- **`src/CS2Servers.Desktop/ViewModels/InstanceViewModel.cs`, `DashboardPresentation.cs`, `PanelViewModel.cs`, `ProfileActions.cs` e `MainWindow.xaml`:**
  - Adicionado subtítulo discreto de âmbito (`RightSysScope`: `Gestor · Worker (PID ...)`, `Gestor · Worker offline`, `Gestor · Modo local` ou `Gestor · A aguardar`).
  - Rótulos dinâmicos (`CPU (Worker)` / `RAM (Worker)` / `Latência IPC` ou `CPU (Gestor)` / `RAM (Gestor)` / `Latência UI`) e tooltip detalhando explicitamente que a métrica pertence ao processo do gestor e não à CPU global do Windows.
  - Linha condicional compacta **Servidores CS2** (`RightSysServers`) quando existem instâncias ativas.
  - Em **ServerDetailView**, uniformizado o título `Memória RAM` para **`RAM do servidor`**.

## Testes de regressão e resultados

Foram adicionados 3 ficheiros de testes cobrindo Core, Worker e Desktop:

- `tests/CS2Servers.Core.Tests/CpuMonitoringRegressionTests.cs` (`2` testes): primeira amostra `null` (indisponível), intervalo `<= 10 ms` ainda `null`, segunda amostra real em `[0, 100]` com relógio injetado e com relógio monotónico.
- `tests/CS2Servers.Worker.Tests/WorkerCpuTelemetryRegressionTests.cs` (`4` testes): emissão de `WorkerStatusChanged` com `CpuPercent` real nos 3 perfis (**Manual**, **Semiautomático (`Assisted`)**, **Automático (`ConservativeAutonomous`)**) e supressão de emissões quando IPC está anexado sem subscritores.
- `tests/CS2Servers.Desktop.Tests/CpuMonitoringPresentationTests.cs` (`3` testes): distinção entre `null` (`—`), `0.0` (`0,0%`), valor real e `Offline`; rótulos de âmbito em Worker/local; agregação e limpeza de **Servidores CS2**.

Execução completa (`scripts/build-release.ps1 -Version "2.2.7" -NumericVersion "2.2.7.0"`):
- `dotnet build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros** (`11,22 s`).
- `CS2Servers.Core.Tests`: **`204/204` aprovados** (`18 s`).
- `CS2Servers.Desktop.Tests`: **`106/106` aprovados** (`3 s`).
- `CS2Servers.Worker.Tests`: **`26/26` aprovados** (`8 s`).
- `CS2Servers.Updater.Tests`: **`13/13` aprovados** (`3 s`).
- **Total: `349/349` aprovados**, `0` falhas, `0` ignorados.

## Validação real no Windows (comparação com fórmula do Gestor de Tarefas)

Executada contra os binários publicados **`artifacts\CS2Servers-v2.2.7-win-x64\`** em perfis temporários isolados (`CS2SERVERS_V2_DATA_DIR`), comparando os valores exibidos via UIAutomation com medição independente via `Get-Process` (`ΔTotalProcessorTime / (ΔWallTime × ProcessorCount) × 100` e `PrivateMemorySize64`):

| Cenário | Âmbito exibido (`RightSysScope`) | Primeira amostra CPU | CPU estacionária | RAM exibida | Latência | Windows `Get-Process` (CPU / RAM) |
| --- | --- | :---: | :---: | :---: | :---: | :---: |
| **Manual** | `Gestor · Worker (PID 13032)` | `1,0%` | `0,0%` | `23,8 MiB` | `7,4 ms` | `0,05%` / `23,8 MiB` |
| **Reinício do Desktop** (Worker ativo) | `Gestor · Worker (PID 13032)` | `0,0%` (`0,0 s`) | `0,0%` | — | — | (reconexão imediata) |
| **Paragem do Worker** | `Gestor · Worker offline` | `Offline` | `Offline` | — | — | (processo encerrado) |
| **Semiautomático (`Assisted`)** | `Gestor · Worker (PID 14092)` | `1,1%` | `0,0%` | `23,7 MiB` | `6,7 ms` | `0,08%` / `23,8 MiB` |
| **Automático (`ConservativeAutonomous`)** | `Gestor · Worker (PID 8328)` | `1,0%` | `0,0%` | `23,6 MiB` | `7,0 ms` | `0,02%` / `23,6 MiB` |
| **Modo local** (`Worker` desativado) | `Gestor · Modo local` | `0,8%` | `0,8%` | `93,8 MiB` | — | `0,19%` / `93,8 MiB` |

> **Nota sobre consumo e precisão:** em repouso, o Worker consome apenas `0,02–0,08%` da CPU total, que arredonda corretamente para **`0,0%`** (com uma casa decimal), enquanto no arranque capta o pico real de **`1,0–1,1%`**. A memória privada coincide com `Get-Process` com diferença de **`0,0–0,1 MiB`**. A agregação com servidores `cs2.exe` ativos foi validada nos testes automatizados (`CpuMonitoringPresentationTests`) sem interferir na instalação de produção ou em `%LOCALAPPDATA%\CS2Servers\V2`.
