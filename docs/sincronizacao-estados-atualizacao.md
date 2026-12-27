# Sincronização dos estados de atualização (Dashboard ↔ Plugins e Extensões)

**Data:** 22/12/2026  
**Versão:** `2.2.4` (`2.2.4.0` nos três executáveis publicados)

## 1. Problema reproduzido e evidência real

Na utilização real em `%LOCALAPPDATA%\CS2Servers\V2`:

- Em **Plugins e Extensões**, `Metamod:Source` (`2.0.0.1494`), `CounterStrikeSharp` (`v1.0.381`) e `Brics` (`2.4.7`) estavam todos **Atualizados**.
- No **Dashboard**, **Frameworks** apresentava `?` (`Não verificado`), **Plugins** apresentava `⚠` amarelo (`Atualização disponível`) e o contador indicava `1 atualização pendente`.

A leitura em modo só de leitura dos ficheiros reais confirmou a divergência:

- `Laboratory\extensions-verification-state.json` (`2026-12-22T12:04:18Z`):
  - `MetamodSource`: instalado `2.0.0.1494`, disponível `2.0.0.1494`, `Outcome = UpToDate`.
  - `CounterStrikeSharp`: instalado `v1.0.381`, disponível `v1.0.381`, `Outcome = UpToDate`.
  - `Cs2Fixes`: não instalado, disponível `v2.2.1`, `Outcome = UpToDate`.
- `Laboratory\plugins-metadata.json` (`2026-12-22T13:59:55Z`):
  - `css:brics`: `2.4.7` instalado e disponível, `CheckOutcome = UpToDate`.
- `component-updates.json` (`2026-12-22T13:58:55Z` — 1 min **antes** de `Brics` atualizar):
  - `Cs2Fixes`: `State = Unknown`, `InstalledVersion = null` ← contaminava **Frameworks** para `?`.
  - `Plugins`: `State = UpdateAvailable`, `UpdatePending = true`, `LatestAvailableVersion = "+1 pendente(s)"` ← registo obsoleto.

## 2. Causas raiz identificadas

1. **Framework opcional não instalado contaminava o resumo (`Frameworks = ?`):**  
   `FrameworkAutoUpdateService` grava `Cs2Fixes` não instalado como `Unknown` e `CentralUpdateCoordinatorService.GetVerifiedFrameworksState()` exigia que todos os 3 frameworks (incluindo `Cs2Fixes` opcional e não instalado) tivessem `State == UpToDate`.
2. **Persistência partida e ausência de sincronização reativa (`Plugins = ⚠`, `+1 pendente`):**  
   **Plugins e Extensões** escreve em `<BaseRoot>\extensions-verification-state.json` e `plugins-metadata.json`, enquanto o **Dashboard** / **Worker** lê `<ProfileDir>\component-updates.json`. Os callbacks `onExtensionsChanged`, `onBaseChanged` e `onWorkshopChanged` em `MainWindow.xaml.cs` não acionavam o `CentralUpdateCoordinatorService` nem notificavam o `Worker`. Além disso, `FrameworkAutoUpdateService.CheckAllFrameworksAsync()` chamava `FetchLatestReleasesAsync` em vez de `CheckAndPersistReleasesAsync`.
3. **Falhas de verificação guardadas como `Unknown` (`?`) sem limpar pendências:**  
   `Cs2AndSteamCmdUpdateService.PersistCheckFailureAsync`, `FrameworkAutoUpdateService.PersistCheckErrorAsync` / `StandardFrameworkAdapter.CheckAsync` e `WorkshopAutoUpdateService.CheckWorkshopAsync` gravavam `ComponentUpdateState.Unknown` e mantinham `UpdatePending` antigo em falhas de consulta. Em paralelo, `SyncPluginsSummaryRecordAsync` ignorava `ExtensionCheckOutcome.Failed`, quarentena, incompatibilidade e plugins GitHub ainda não verificados.
4. **Pendência fantasma no Gestor e ícone estático de progresso:**  
   `DashboardPresentation.IsManagerUpdatePending` não verificava se `AvailableVersion` coincidia com `InstalledVersion`. E `ShellStatus.Busy` usava um relógio amarelo estático (`GlyphClock`) em vez de um indicador de progresso animado.
5. **Corrida de subscrição de eventos detetada nos testes (`InstanceLifecycleManager.StartAsync`):**  
   Ao executar as suítes `Core.Tests`, identificou-se que `StartAsync` aguardava `WriteRunRecordAsync` antes de subscrever `OutputLineReceived` e `Exited`, o que podia perder linhas iniciais de prontidão (`ProcessCreated` em vez de `Ready`) sob carga de disco.

## 3. Auditoria dos restantes módulos

| Módulo | Verificação efetuada | Resultado / correção aplicada |
| --- | --- | --- |
| **Frameworks** | `Metamod:Source`, `CounterStrikeSharp`, `CS2Fixes` | `CheckAllFrameworksAsync` passa a usar `CheckAndPersistReleasesAsync` (sem HTTP duplicado). Frameworks não instalados deixam de contaminar o resumo para `?`, mas falhas reais (`Failed`) e incompatibilidades continuam a ser reportadas. Cache de `extensions-verification-state.json` invalida por `LastWriteTimeUtc`. |
| **Plugins** | `plugins-metadata.json` + `PluginAutoUpdateService` | Classificação unificada em `BuildPluginsSummaryRecordAsync`, ignorando completamente `ServerLoadState` (servidor offline ou RCON não consultado). Itens antigos na fila com `TargetVersion <= DisplayVersion` deixam de forçar `AwaitingMaintenance`. |
| **Base CS2 e SteamCMD** | `Cs2AndSteamCmdUpdateService` + `SyncFromPersistedVerificationCoreAsync` | Falhas de verificação passam a `Failed` (`UpdatePending = false`). Registos legados `Unknown` com `FailureCount > 0` são normalizados para `Failed`. Divergência local entre `cs2.exe`/`appmanifest_730.acf` e `InstalledVersion` invalida `UpToDate` sem exigir `operation.json` quando o executável e o manifesto coincidem. |
| **Workshop** | `WorkshopAutoUpdateService` + `SyncFromPersistedVerificationCoreAsync` | Falhas na Steam Web API passam a `Failed` (`UpdatePending = false`). Pendências fantasma com `"0 itens"` e sem `pendingWorkshopIds` são normalizadas para `UpToDate`. |
| **Gestor** | `DashboardPresentation` | `IsManagerUpdatePending` e `ManagerUpdateRow` ignoram igualdade entre `AvailableVersion` e `InstalledVersion` (ignorando prefixo `v`). |

## 4. Arquitetura unificada e indicadores padronizados

- **`CentralUpdateCoordinatorService.SyncFromPersistedVerificationAsync()`** reconcilia `component-updates.json` diretamente a partir dos ficheiros canónicos persistidos (`extensions-verification-state.json`, `plugins-metadata.json`, `extensions-state.json`, estado local de `cs2.exe`/`steamcmd.exe`/manifesto), com **zero chamadas de rede**, idempotente e protegido por `syncGate`. É executado em `InitializeAsync()`, ao navegar para o **Dashboard** e via callbacks reativos após verificações, instalações, atualizações e desinstalações (incluindo falhas no `catch` de `ExtensionsView.RunBusyAsync`).
- **Desktop ↔ Worker:** adicionados `SyncUpdatesFromDiskAsync()` e `GetUpdatesWithFreshSyncAsync()` em `WorkerRuntimeEngine`, ação `SyncFromDisk` em `IpcCommands.ComponentUpdateAction` e leitura fresca em `IpcCommands.GetUpdates` (`NamedPipeIpcServer`). A emissão de `StateChanged` transmite automaticamente `IpcEventKind.UpdatesChanged` para a interface.
- **Contadores:** `PendingUpdatesCount` e `CountPendingItems` contam apenas registos com `UpdatePending && State == ComponentUpdateState.UpdateAvailable`.

| Indicador visual | Estado (`ShellStatus` / `ComponentUpdateState`) | Significado |
| --- | --- | --- |
| Verde `✓` | `Healthy` / `UpToDate` | Atualizado (verificação válida persistida) |
| Amarelo `⚠` | `Attention` / `UpdateAvailable` / `Restored` | Atualização disponível ou aviso Workshop |
| Cinzento `?` | `Unknown` | Ainda não verificado |
| Vermelho `✕` | `Failure` / `Failed` / `Incompatible` | Falha na verificação ou incompatibilidade |
| Progresso rotativo (`GlyphUpdate` + `AccentPrimary`) | `Busy` / `Checking` / `Downloading` / `Updating` / `Validating` / `IsCheckingUpdates` | Verificação ou operação em andamento |

## 5. Validação automatizada

Compilação Release com `-warnaserror`: **0 avisos, 0 erros**.  
Execução sequencial das 4 suítes de testes: **330/330 aprovados**.

| Projeto | Resultado | Duração |
| --- | --- | --- |
| `CS2Servers.Core.Tests` | **202/202** aprovados | 25 s |
| `CS2Servers.Desktop.Tests` | **93/93** aprovados | 7 s |
| `CS2Servers.Worker.Tests` | **22/22** aprovados | 11 s |
| `CS2Servers.Updater.Tests` | **13/13** aprovados | 4 s |

Novos testes e atualizações incluídos:
- [UnifiedUpdateTruthSyncTests.cs](../tests/CS2Servers.Core.Tests/UnifiedUpdateTruthSyncTests.cs): cenário real (`Metamod` + `CSS` + `Brics` atualizados, `CS2Fixes` opcional não instalado, `+1 pendente` obsoleto, zero chamadas de rede e persistência após reinício), falhas propagadas para `Failed`, plugin GitHub não verificado como `Unknown` e normalização de registos legados / fantasma Workshop.
- [DashboardExtensionsConsistencyTests.cs](../tests/CS2Servers.Desktop.Tests/DashboardExtensionsConsistencyTests.cs): os 5 estados padronizados, indicador `Busy` durante `IsCheckingUpdates` e guarda de mesma versão do `Gestor`.
- Atualização dos 3 testes de falha de verificação em `Stage164ACs2SteamCmdTests.cs`, `Stage164BFrameworkUpdateTests.cs` e `Stage164CWorkshopUpdateTests.cs` (`Unknown → Failed` com `UpdatePending = false`).

## 6. Validação ao vivo no Windows (perfil descartável isolado)

Executada contra o executável publicado com `CS2SERVERS_V2_DATA_DIR` apontado para uma pasta temporária semeada com o mesmo cenário obsoleto (`Cs2Fixes = Unknown`, `Plugins = UpdateAvailable (+1 pendente)`), sem tocar em `%LOCALAPPDATA%\CS2Servers\V2`, `C:\CS2Manager` ou processos do utilizador:

- **Arranque inicial + Worker real:** `component-updates.json` foi reconciliado automaticamente sem chamadas de rede:
  - `Cs2Base`: `State=UpToDate`, `Pending=False`, `27459479`
  - `SteamCmd`: `State=UpToDate`, `Pending=False`, `20261216`
  - `MetamodSource`: `State=UpToDate`, `Pending=False`, `2.0.0.1494`
  - `CounterStrikeSharp`: `State=UpToDate`, `Pending=False`, `v1.0.381`
  - `Cs2Fixes`: `State=Unknown`, `Pending=False`, `Inst=`, `Latest=v2.2.1` (não contamina `Frameworks`)
  - `Plugins`: `State=UpToDate`, `Pending=False`, `1 instalado(s)` / `1 instalado(s)`
  - `Workshop`: `State=UpToDate`, `Pending=False`, `0 itens`
- **Dashboard (`UIAutomation`):** `RightUpdPending = "0 atualizações pendentes"`, zero ocorrências de `"1 atualização pendente"`.
- **Navegação (`Dashboard → Plugins e Extensões → Dashboard`) e reinício:** estado persistido corretamente e `crash.log` ausente (`CRASH_LOG_EXISTS=False`).
- **Limitação observada na automação UI:** os `ContentControl`/`DockPanel` decorativos das linhas `RightUpdCs2`, `RightUpdFrameworks`, `RightUpdPlugins`, `RightUpdWorkshop` e `RightUpdManager` não são expostos pela árvore padrão `ControlView` do UIAutomation WPF (embora sejam renderizados visualmente e `RightUpdPending` + `component-updates.json` confirmem a atualização real). Os diretórios temporários de teste foram removidos no final.

## 7. Executáveis publicados (`artifacts\CS2Servers-v2.2.4-win-x64\`)

Publicação autónoma (`win-x64`, `Release`, `PublishSingleFile=true`, `DebugType=none`, `DebugSymbols=false`, **`PDB_COUNT=0`**):

| Executável | Tamanho (bytes) | `FileVersion` | SHA-256 |
| --- | --- | --- | --- |
| `CS2Servers.Desktop.exe` | `143015843` | `2.2.4.0` | `5ee20fa9a34e34a7a158d3d3417826933316de067c32bd379da46f6792d29ef4` |
| `CS2Servers.Worker.exe` | `77666998` | `2.2.4.0` | `d42c209c6885f95de53dab56308c738d44206c725e4f6e95a98cf12dcaead61a` |
| `CS2Servers.Updater.exe` | `75378375` | `2.2.4.0` | `af4f25ebbb45a98ece435b7633be985d26c7f872264068152d7cdbf3e0fd2857` |
