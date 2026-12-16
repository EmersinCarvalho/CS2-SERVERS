# Etapa 07 — Observação, registos e ligação

[Índice das etapas](README.md) · Concluída (validada por simulação, processo filho Windows real com rajada UTF-8 e medição na UI; observação com `cs2.exe` real pendente da base de laboratório) · 13/12/2026

## O que foi implementado

1. **Observação e métricas com nível de confiança (`InstanceObservationService`)**
   - [InstanceObservationService.cs](../src/CS2Servers.Core/Observation/InstanceObservationService.cs) distingue explicitamente dados **confirmados**, **estimados** e **desconhecidos** (`ObservationConfidence`):
     - **Tempo ativo:** calculado a partir do `StartedAtUtc` confirmado (`confirmado`) ou `Desconhecido` quando inativo ou em conflito externo.
     - **CPU % e RAM (MiB):** medidos por amostragem periódica (`2,5 s` com janela ativa; `10 s` minimizada) exclusivamente nas instâncias ativas com identidade confirmada. O primeiro ciclo reporta `A medir…` para CPU até existirem duas amostras; RAM usa `PrivateMemorySize64`.
     - **Jogadores:** `players : X humans` (saída de `status`) marca `(confirmado)`; eventos de entrada/saída nos logs marcam `(estimado)`; sem evidência marca `Desconhecido (0–Max)`.
   - Apenas as instâncias afetadas por eventos ou cujos valores mudam recebem notificação (`ObservationUpdated`, `LogBatchReady`).
   - Mede igualmente o próprio gestor (`ManagerHealthMetrics`: CPU %, RAM privada e latência de despacho na UI em ms).

2. **Registos limitados, pausa, pesquisa, rajadas e rotação (`InstanceLogStore`, `RotatingLogWriter`)**
   - [InstanceLogStore.cs](../src/CS2Servers.Core/Observation/InstanceLogStore.cs) recebe stdout/stderr de forma assíncrona e não bloqueante, trunca linhas acima de 4096 caracteres e limita a memória a 200 linhas por instância.
   - Em rajadas que ultrapassem o buffer não consumido ou a fila limitada de disco (`BoundedChannelFullMode.DropOldest`, 1000 linhas), contabiliza `DroppedCount` e apresenta o contador de mensagens descartadas.
   - Suporta **pesquisa** por texto por instância, **pausa/retoma** da apresentação (mantendo a gravação contínua em disco e indicando `+N novas` acumuladas) e **Limpar** apenas da vista.
   - [RotatingLogWriter.cs](../src/CS2Servers.Core/Observation/RotatingLogWriter.cs) escreve em segundo plano para `<Root>\instances\<id>\logs\server.log` com rotação automática (até 5 ficheiros de 10 MiB por omissão).
   - A interface atualiza em lotes de `100 ms` via `DispatcherTimer` e usa `ListBox` virtualizada (`Recycling`).

3. **Ligação local e diagnóstico externo separado (`ConnectionDiagnosticsService`)**
   - [ConnectionDiagnosticsService.cs](../src/CS2Servers.Core/Observation/ConnectionDiagnosticsService.cs) calcula a ligação local (`connect <ip_local>:<porta>`, com recurso a `127.0.0.1` offline) e o botão **Copiar ligação local** copia o comando diretamente para a área de transferência sem depender da Internet.
   - **Verificar ligação externa** corre de forma assíncrona e separada, consultando IP público (com cache de 5 min e timeout curto) e IP WAN do router via SSDP/UPnP. Quando faltam dados (sem rede ou sem resposta UPnP), apresenta **Dados insuficientes**; quando há IP público e WAN, distingue **CGNAT / duplo NAT provável (inferido)** de **IP público direto (acesso externo não validado)**.

## Decisões tomadas

- **Despacho em lotes (100 ms) + fila limitada:** evita que rajadas no stdout bloqueiem o processo filho ou congelem a thread WPF.
- **Honestidade no diagnóstico externo:** na ausência de IP WAN via UPnP ou de sonda externa independente, o painel recusa declarar acessibilidade externa confirmada.
- **Adaptação de cadência:** reduz a frequência de amostragem de métricas de `2,5 s` para `10 s` quando a janela está minimizada.

## Ficheiros relevantes

- [RotatingLogWriter.cs](../src/CS2Servers.Core/Observation/RotatingLogWriter.cs)
- [InstanceLogStore.cs](../src/CS2Servers.Core/Observation/InstanceLogStore.cs)
- [ConnectionDiagnosticsService.cs](../src/CS2Servers.Core/Observation/ConnectionDiagnosticsService.cs)
- [InstanceObservationService.cs](../src/CS2Servers.Core/Observation/InstanceObservationService.cs)
- [InstanceViewModel.cs](../src/CS2Servers.Desktop/ViewModels/InstanceViewModel.cs) e [PanelViewModel.cs](../src/CS2Servers.Desktop/ViewModels/PanelViewModel.cs)
- [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml), [MainWindow.xaml.cs](../src/CS2Servers.Desktop/MainWindow.xaml.cs), [ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs)
- [ObservationTests.cs](../tests/CS2Servers.Core.Tests/ObservationTests.cs) e [PanelViewModelTests.cs](../tests/CS2Servers.Desktop.Tests/PanelViewModelTests.cs)

## Comandos executados e resultados reais

```powershell
.\.dotnet\dotnet.exe build CS2Servers.sln -c Release
.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build --no-restore
```

| Verificação | Tipo | Resultado observado |
| --- | --- | --- |
| Compilação Release (`CS2Servers.sln`) | Build | 0 erros, 0 avisos (SDK 10.0.405). |
| Testes automatizados (`Core.Tests` + `Desktop.Tests`) | Simulação + processo Windows real | 71 aprovados (56 Core, 15 Desktop), 0 falhas. `ObservationTests` validou rotação de ficheiros (`server.log` + `.1`..`.3`), limites de memória e rajada com contagem de descartes, pausa, pesquisa, limpeza, confiança de jogadores (`Desconhecido` → `Estimado` → `Confirmado`), ligação local/externa (`InsufficientData`, `CgnatLikely`, `DirectNatUnverified`), e processo filho real `powershell.exe` com rajada de 220 linhas + UTF-8 (`Ação UTF-8 confirmada`), métricas CPU/RAM confirmadas e atualização isolada apenas à instância afetada. |
| Interface Windows (`MainWindow` em Perfil V2, 6 s de observação) | UI real | Métricas iniciais exibidas como `Desconhecido`; **Copiar ligação local** copiou `connect 192.168.1.214:27015`; **Pausar/Retomar** alternou estado sem falhas; **Verificar ligação externa** obteve IP público mas sem resposta UPnP reportou `Dados insuficientes (IP WAN desconhecido)` separadamente. Disposição acessível a `800×600` e `1366×768`. |
| Recursos e resposta do gestor na UI real | Medição real (6 s) | CPU média do gestor: **0,146%** (leitura UI: `0,0%`); RAM privada: **92,81 MiB** (UI: `93,3 MiB`); latência de despacho UI: **0,1 ms**; fecho com código `0`. |

## Pendências

- **Observação de `cs2.exe` real (Etapa 13.3 — 13/12/2026):** validada em [13.3 — Monitorização, consola e RCON real](etapa-13-validacao-integrada/13.3-monitorizacao-rcon-real.md). Confirmada coincidência exata entre UI e `Get-Process` (`PID`, `RAM privada`, `Working Set`, tempo ativo e `Mapa atual`), distinção de campos indisponíveis como `Desconhecido`, captura UTF-8, filtragem de ruído sem perda de `[ERR]`, pesquisa, pausa com contagem de descartes, cópia, limpeza visual, otimização do `logFlushTimer` (`100 ms` -> `250 ms`, baixando CPU média do gestor de `~2,75%` para `0,39–1,08%`) e ensaio real de `10 min` com dois servidores.
- **Otimização e ensaio `31 min` (Etapa 13.8 — 16/12/2026):** `FlushLogNotifications` passou a processar apenas a instância selecionada quando indicada, `ConnectionDiagnosticsService` passou a reutilizar `HttpClient` com `SocketsHttpHandler`, `PlayersList` foi virtualizada e `ProfileActions` adicionou telemetria interna opt-in `CS2SERVERS_METRICS_LOG` confirmando `0,166–0,306 ms` méd de `Dispatcher` e `0,14%` CPU durante `31 min` com `3` servidores ativos ([13.8](etapa-13-validacao-integrada/13.8-estabilidade-otimizacao.md)). Permanece como limitação do Windows a indisponibilidade de `stdout`/`stderr` anteriores após reabertura do gestor ([limitacoes-conhecidas.md](limitacoes-conhecidas.md)).
