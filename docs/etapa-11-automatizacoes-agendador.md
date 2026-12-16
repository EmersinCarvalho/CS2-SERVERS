# Etapa 11 — Automatizações e agendador

[Voltar ao índice](README.md) · [Voltar ao projeto](../README.md)

## Resumo

Implementação do motor central de automatizações (`AutomationSchedulerService`) e recuperação automática (`AutoRecoveryCoordinator`) no `CS2Servers.Core`, integrados na janela independente `AutomationsWindow` em WPF (`CS2Servers.Desktop`) com abas **Tarefas**, **Monitorização** e **Histórico**, persistência atómica em `%LOCALAPPDATA%/CS2Servers/V2/automations.json`, correção da retenção de memória observada na Etapa 10 e validação de estabilidade prolongada (10 minutos com tarefas simuladas).

## Arquitetura e ficheiros relevantes

### Core (`src/CS2Servers.Core/Automation/`)

- [AutomationModels.cs](../src/CS2Servers.Core/Automation/AutomationModels.cs): define os 13 tipos (`AutomationKind`: `ServerStart`, `ServerStop`, `ServerRestart`, `ServerRestartIfEmpty`, `CheckCs2Updates`, `UpdateCs2Base`, `CheckExtensionsUpdates`, `CheckWorkshopUpdates`, `CleanOldLogs`, `RconCommand`, `RconSayMessage`, `RconChangeMap`, `RconExecCfg`), modos de agendamento (`ScheduleMode`: `DailyTime`, `Interval`), políticas de falhas perdidas (`MissedTaskPolicy`: `Ignore`, `RunOnceOnStartup`), escopos (`AutomationTargetScope`: `SharedBase`, `SpecificInstances`), histórico (`AutomationHistoryEntry`) e políticas/estados de recuperação (`AutoRecoveryPolicy`, `AutoRecoveryRuntimeState`).
- [ScheduleCalculator.cs](../src/CS2Servers.Core/Automation/ScheduleCalculator.cs): cálculo puro da próxima execução (`ComputeNextRunUtc`) e avaliação de vencimento (`EvaluateDue`) usando `TimeProvider` e `TimeZoneInfo`, tratando intervalos, dias da semana, transição DST de primavera (horas inexistentes avançam em blocos de 15 min), transição DST de outono (prevenção de duplicação no mesmo dia civil), saltos atrasados no relógio do sistema e política de tarefas perdidas com janela de graça de 2 minutos.
- [AutomationStore.cs](../src/CS2Servers.Core/Automation/AutomationStore.cs): persistência atómica de `automations.json` (com `.lock`, escrita temporária + `File.Replace` com `.bak`), recuperação automática a partir de `.bak` em caso de JSON corrompido e limite máximo de `300` entradas no histórico (`MaxHistoryEntries = 300`).
- [AutoRecoveryCoordinator.cs](../src/CS2Servers.Core/Automation/AutoRecoveryCoordinator.cs): monitoriza `InstanceLifecycleManager.SnapshotChanged` apenas quando o perfil V2 está ativo (`isProfileModeActive`). Distingue falhas inesperadas de paragens intencionais (`MarkIntentionalStop` ou `Stopping`), ignora processos externos/não confirmados (`ExternalConflict`, `!IsIdentityConfirmed`), aplica atraso inicial com backoff progressivo configurável (`RestartDelaySeconds * attempts`), reinicia janelas expiradas (`FailureWindowMinutes`), ativa bloqueio automático (`IsCircuitBroken`) ao exceder `MaxAttempts` e permite rearmar manualmente (`ResetCircuitBreaker`).
- [AutomationSchedulerService.cs](../src/CS2Servers.Core/Automation/AutomationSchedulerService.cs): motor central único baseado em `TimeProvider.CreateTimer` com ciclo padrão de `15s` (`DefaultTickInterval`, sem um temporizador por tarefa), prevenção de execuções duplicadas (`ConcurrentDictionary<string, CancellationTokenSource>`), porta de exclusão mútua de manutenção (`maintenanceGate`), cancelamento por tarefa (`CancelTaskExecution`), encerramento coordenado (`DisposeAsync` aguarda tarefas em voo após cancelamento), validação RCON via `RconCommandBuilder` + `RconService.ContainsBlockedCredentialMutation` e bloqueio explícito em modo de demonstração.
- [RconService.cs](../src/CS2Servers.Core/Operations/RconService.cs): exposto `ContainsBlockedCredentialMutation` como `public` para reutilização na validação de comandos RCON agendados.

### Desktop (`src/CS2Servers.Desktop/`)

- [AutomationsWindow.xaml](../src/CS2Servers.Desktop/AutomationsWindow.xaml) e [AutomationsWindow.xaml.cs](../src/CS2Servers.Desktop/AutomationsWindow.xaml.cs): janela independente com três abas (**Tarefas**, **Monitorização** e **Histórico**), cards de resumo, pesquisa e filtros com listas virtualizadas, gestão da política de recuperação automática por instância, visualização de alertas/conflitos e limpeza explícita de referências em `Closed`.
- [AutomationTaskDialog.cs](../src/CS2Servers.Desktop/AutomationTaskDialog.cs): modal de criação/edição que apresenta apenas os campos aplicáveis ao `AutomationKind` selecionado.
- [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml) e [ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs): botão `Automatizações` (`OpenAutomationsBtn`), inicialização/encerramento do `AutomationSchedulerService` e `AutoRecoveryCoordinator`, ligação a `SystemEvents.TimeChanged` e `SystemEvents.PowerModeChanged` (com desregisto em `DisposeLifecycle`) e chamada a `MarkIntentionalStop` em paragens, reinícios, arquivo de instâncias e fecho do gestor.

## Funcionamento, políticas e segurança

1. **Âmbito de execução do agendador (limitação documentada):** o agendador central funciona exclusivamente enquanto o gestor V2 (`CS2Servers.Desktop.exe`) está aberto; não foi criado um serviço Windows separado nesta etapa. Ao reabrir o gestor, as tarefas vencidas durante a indisponibilidade seguem `MissedTaskPolicy` (`Ignore` regista `SkippedOrDeferred` sem executar; `RunOnceOnStartup` executa uma única vez).
2. **Reinício sem jogadores e atualização segura da base CS2:**
   - `ServerRestartIfEmpty` só reinicia após confirmar `0` jogadores via `RconService.QueryPlayersAsync`; se houver jogadores ou a consulta RCON falhar/for inconclusiva, adia com `SkippedOrDeferred`.
   - `CheckCs2Updates` apenas consulta (`steamcmd +app_info_update 1 +app_info_print 730 +quit` ou função injetada), sem instalar.
   - `UpdateCs2Base` exige `AllowAutomaticInstall = true` explícito; verifica conflitos externos; valida via RCON ausência de jogadores nas instâncias ativas quando `DelayIfPlayersConnected = true` (adiando se houver jogadores ou estado não confirmado); envia avisos `say` via RCON quando `WarnBeforeRestartSeconds > 0`; marca paragem intencional antes de parar instâncias ativas; executa `Installation.InstallAsync` sob bloqueio de manutenção; confirma `InspectAsync().IsBaseVerified`; e reinicia apenas as instâncias previamente ativas e autorizadas.
   - `CheckExtensionsUpdates` e `CheckWorkshopUpdates` limitam-se à verificação sem instalar automaticamente sem autorização.
   - `CleanOldLogs` apaga apenas ficheiros rodados `server.log.*` mais antigos que o período configurado (por omissão 14 dias), preservando sempre `server.log`.
3. **Segurança e credenciais:**
   - Comandos `RconCommand` bloqueiam mutações de `rcon_password` e `sv_password`, caracteres de controlo e excesso de 512 caracteres; mensagens no histórico aplicam `SanitizeMessage` para ocultar eventuais segredos.
   - Modo de demonstração (`!isProfileModeActive`) bloqueia execuções automáticas reais e desativa execuções manuais.

## Correções investigadas durante a etapa

### 1. Diagnóstico do bloqueio nos testes unitários e endurecimento do `DisposeAsync`

- **Problema identificado:** durante a primeira execução completa da suíte, o processo `testhost` ficou bloqueado por `9m17s` (~0% CPU) no teste `SchedulerPreventsDuplicatesCancelsSlowRunsAndRespectsDemoAndRestartIfEmpty`.
- **Causa raiz:** o mock `ScriptedRconClient` em [AutomationTests.cs](../tests/CS2Servers.Core.Tests/AutomationTests.cs) ignorava o `CancellationToken` ao aguardar `await slowGate.Task`, impedindo que `scheduler.CancelTaskExecution(slowTask.Id)` libertasse a tarefa lenta. Adicionalmente, `AutomationsWindow` disparava `SelectionChanged` durante `InitializeComponent()` (`SelectedIndex="0"` em `TaskFilterBox` e `HistoryFilterBox` antes de `TaskSearchBox`/`HistorySearchBox` serem instanciados).
- **Correções aplicadas:**
  - `ScriptedRconClient` passou a propagar `CancellationToken` (`slowGate.Task.WaitAsync(ct)`).
  - `AutomationSchedulerService` passou a rastrear execuções ativas (`runningExecutions`), proteger `CancelTaskExecution` contra `ObjectDisposedException`, aguardar tarefas em voo com timeout em `DisposeAsync()` e ignorar `RecordResultAsync` após eliminação.
  - `AutomationsWindow.xaml.cs` adicionou guardas de nulidade em `ApplyTaskFilter()` e `ApplyHistoryFilter()`.

### 2. Investigação da retenção de memória da Etapa 10 (sem `GC.Collect`)

- **Causa raiz identificada:**
  1. [App.xaml](../src/CS2Servers.Desktop/App.xaml) não possuía `Application.Resources`, fazendo com que `MainWindow.xaml`, `DiagnosticsWindow.xaml`, `MapsWorkshopWindow.xaml` e `ExtensionsWindow.xaml` carregassem e clonassem independentemente `PanelStyles.xaml` em cada janela aberta.
  2. [ExtensionsWindow.xaml.cs](../src/CS2Servers.Desktop/ExtensionsWindow.xaml.cs) criava duas instâncias novas de `HttpClient` por abertura (sem eliminação nem partilha) e mantinha listas/`ItemsSource` após fechar (padrão semelhante em [MapsWorkshopWindow.xaml.cs](../src/CS2Servers.Desktop/MapsWorkshopWindow.xaml.cs)).
- **Correção aplicada (sem chamadas artificiais a `GC.Collect`):**
  - Centralização de `PanelStyles.xaml` uma única vez em `Application.Resources` em [App.xaml](../src/CS2Servers.Desktop/App.xaml), removendo os `MergedDictionaries` por janela.
  - Partilha de `static readonly HttpClient` (`SharedExtensionsHttp` e `ThumbnailHttp`) e limpeza de `ItemsSource`, caches em memória e estado ao disparar `Closed`.

## Testes automatizados

Suite em [AutomationTests.cs](../tests/CS2Servers.Core.Tests/AutomationTests.cs) com `TestTimeProvider` customizado (`TimeProvider`), `FakeLauncher`, `FakeSteamCmdRunner` e `ScriptedRconClient`:

- Cálculo de próximas execuções (`DailyTime`, `Interval`, dias da semana, salto de hora inválida em DST de primavera, salto atrasado do relógio e políticas `Ignore` vs `RunOnceOnStartup`).
- Persistência atómica, recuperação de `.bak` após JSON corrompido e limite de `300` entradas no histórico.
- Recuperação automática distinguindo paragem intencional de falha inesperada, backoff progressivo, janela de falhas, disparo do bloqueio automático (`IsCircuitBroken`), rearmamento manual e isolamento entre instâncias.
- Prevenção de execuções duplicadas, cancelamento em voo, bloqueio em modo de demonstração e `ServerRestartIfEmpty` com e sem jogadores.
- Fluxo seguro de `UpdateCs2Base` (exigência de `AllowAutomaticInstall`, adiamento com jogadores ligados, paragem apenas de instâncias ativas, verificação pós-instalação e reinício seletivo das anteriormente ativas).
- Limpeza de logs rodados `server.log.*` preservando `server.log` ativo, isolamento por instância e rejeição de mutações RCON sensíveis.

## Resultados de validação (simulação e interface publicada)

- **Compilação Release:** `.\.dotnet\dotnet.exe build CS2Servers.sln -c Release` -> **0 avisos, 0 erros**.
- **Testes automatizados (`CS2Servers.Core.Tests` + `CS2Servers.Desktop.Tests`):** **91/91 aprovados** (`75` Core + `16` Desktop) com `--blame-hang-timeout 15s`.
- **Validação UI (`artifacts/CS2Servers-win-x64/CS2Servers.Desktop.exe` via UIAutomation):**
  - `800×600` e `1366×768`: `MainWindow` (`OpenAutomationsBtn` `IsOffscreen=False`) e `AutomationsWindow` (`NewAutomationBtn`, `AutomationsTasksList`, `AutomationsHistoryList` `IsOffscreen=False`; todas as 3 abas acessíveis).

### Medições de CPU, RAM e ciclos de abertura/fecho (processo publicado)

| Cenário medido | CPU (%) | RAM Privada (MiB) | Working Set (MiB) |
| --- | ---: | ---: | ---: |
| Em repouso, sem tarefas (`automations.json` vazio) | 2,76% | 95,95 | 139,18 |
| Em repouso, com 6 tarefas agendadas | 0,73% | 75,43 | 127,59 |
| Com janela **Automatizações** aberta | 5,19% | 118,21 | 151,34 |
| Durante execução simulada (`Limpeza de logs 14d` em Perfil V2) | 5,78% | 97,61 | 152,85 |

Ciclos consecutivos de abertura/fecho (sem `GC.Collect` explícito):
- **Plugins e Extensões (Etapa 10 corrigida, 5 ciclos):** Ciclo 1 `121,91 -> 122,50 MiB`, Ciclo 2 `125,71 -> 125,95 MiB`, Ciclo 3 `125,99 -> 126,57 MiB`, Ciclo 4 `122,97 -> 123,03 MiB`, Ciclo 5 `123,05 -> 123,05 MiB` (estabilizado; +0,55 MiB após 5 ciclos completos).
- **Automatizações (5 ciclos):** Ciclo 1 `123,05 -> 123,05 MiB`, Ciclo 2 `125,50 -> 126,12 MiB`, Ciclo 3 `127,23 -> 127,23 MiB`, Ciclo 4 `127,26 -> 127,21 MiB`, Ciclo 5 `127,22 -> 127,22 MiB` (estabilizado no 3.º ciclo).

### Teste prolongado de 10 minutos (600 s com relógio real e tarefas periódicas simuladas)

Executado com 4 tarefas periódicas a cada 1 minuto (`CleanOldLogs`, `RconSayMessage`, `ServerRestartIfEmpty`, `CheckCs2Updates`), 1 falha simulada com recuperação automática e 4 falhas rápidas consecutivas com disparo e rearmamento de bloqueio:

| Instante | Histórico acumulado | Duplicações | RAM Privada (MiB) | Working Set (MiB) | Heap gerido (MiB) | CPU acumulada (s) | Procs simulados ativos |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 0 s | 0 | 0 | 11,71 | 39,59 | 1,47 | 0,328 | 1 |
| 120 s | 4 | 0 | 11,73 | 42,59 | 1,73 | 0,891 | 0 |
| 240 s | 12 | 0 | 12,09 | 44,16 | 2,18 | 1,500 | 0 |
| 360 s | 16 | 0 | 13,73 | 44,95 | 2,49 | 1,766 | 1 |
| 480 s | 24 | 0 | 13,07 | 46,07 | 2,97 | 2,047 | 1 |
| 600 s | 29 (final 32) | 0 | 13,75 | 46,85 | 3,45 | 2,281 | 1 (0 residuais após stop) |

Resultado do soak test: `TotalHistory=32`, `Duplicates=0`, `ResidualProcs=0`, `ActiveLogExists=True`, consumo de CPU ao longo de 10 min inferior a 0,03%.

## Pendências explícitas e validação integrada com CS2 real

Os fluxos agendados, RCON real, políticas de recuperação automática com `cs2.exe` real, manutenção coordenada (`UpdateCs2Base`), limpeza de logs e soak real de `10 minutos` foram validados na [Etapa 13.6](etapa-13-validacao-integrada/13.6-automatizacoes-real.md). A concorrência RCON foi corrigida e revalidada na [Etapa 13.7](etapa-13-validacao-integrada/13.7-backups-recuperacao-real.md) e, na [Etapa 13.8](etapa-13-validacao-integrada/13.8-estabilidade-otimizacao.md), a janela `AutomationsWindow` recebeu brushes congelados, coalescência de eventos de refresh e validação contínua de `31 minutos` com `3` servidores (`42/42` execuções sem falhas nem duplicados, `AutoRecovery` em `11 s`). Permanecem apenas as limitações/pendências externas consolidadas em [limitacoes-conhecidas.md](limitacoes-conhecidas.md).
