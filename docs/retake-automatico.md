# Retake Automático (Worker 24/7 + Isolamento de Plugins)

> **Estado:** Implementado, integrado com o endpoint autenticado `GET /api/integrations/cs2-servers/reservations` publicado no **Dotrak** (commit `5647852`) e empacotado no instalável **CS2 Servers V2.2.15**. A automação vem **desativada por padrão** (`Enabled = false`) em todas as instâncias até ativação explícita pelo administrador.

---

## 1. Objetivo e Princípios Fundamentais

O **Retake automático** aproveita servidores CS2 associados ao Dotrak (IDs de 4 dígitos `1000–9999`) enquanto não existe uma partida pronta:

- **Servidor livre / sala incompleta / `10/10` sem capitães / apenas `1/2` capitão:** executa **Retake nativo do CS2** (`+game_alias retakes`, `game_type=0`, `game_mode=5`) com **`BricsPlugin` desativado** por isolamento físico em runtime.
- **Gatilho estrito para entrar em Casual / MIX:** **apenas** quando os **dois capitães distintos** estiverem confirmados numa sala associada ao ID Dotrak daquela instância. Nunca reiniciar apenas porque `playerCount == 10`.
- **Proteção absoluta de partidas:** partidas ativas, pausadas, em intervalo/overtime ou em recuperação têm prioridade máxima e nunca são interrompidas automaticamente.
- **Regresso seguro ao Retake:** após encerramento/cancelamento/libertação, exige `StatsProcessingComplete == true`, `ServerReleased == true`, espera configurável (`PostCloseWaitSeconds`, padrão `30s`), confirmações consecutivas (`RequiredReleaseConfirmations`, padrão `2`) e reconfirmação final imediatamente antes de parar o servidor.
- **Sem modificação de terceiros:** `BricsPlugin` e `dotrak` não foram alterados. O `instances.json` nunca é mutado nas trocas de perfil (é usado um **overlay efémero em memória**).

---

## 2. Arquitetura e Ficheiros Criados/Alterados

| Camada | Ficheiro | Responsabilidade |
| --- | --- | --- |
| **Contracts** | [AutomaticRetakeContracts.cs](../src/CS2Servers.Contracts/AutomaticRetakeContracts.cs) | Enums (`AutomaticRetakeAutomationState`, `RetakeRuntimeProfileKind`, `RetakeModeEngineKind`, `RetakeManualActionKind`, `RetakeBadgeTone`) e DTOs de configuração, estado, histórico e validação. |
| **Contracts** | [IpcContracts.cs](../src/CS2Servers.Contracts/IpcContracts.cs) | Evento `IpcEventKind.AutomaticRetakeChanged` e comandos `GetAutomaticRetakeSnapshot`, `SaveAutomaticRetakeConfig`, `ExecuteAutomaticRetakeAction` e `ValidateAutomaticRetakeConfig`. |
| **Core (Isolamento)** | [InstancePluginRuntimeMaterializer.cs](../src/CS2Servers.Core/Extensions/InstancePluginRuntimeMaterializer.cs) | `PluginMaterializationFilter`, `PluginIsolationCheckResult`, sobrecarga `MaterializeForInstance(..., filter)` e `InspectPluginIsolation(...)` — omite junções NTFS de plugins excluídos sem mover ficheiros reais. |
| **Core (Overlay)** | [ServerConfigGenerator.cs](../src/CS2Servers.Core/Operations/ServerConfigGenerator.cs) | `InstanceRuntimeLaunchOverlay`, `ApplyOverlay(...)`, `gameAliasOverride` (`+game_alias retakes`) e `preferInstanceMapOverRotation`. |
| **Core (Lifecycle)** | [InstanceLifecycleManager.cs](../src/CS2Servers.Core/Operations/InstanceLifecycleManager.cs) | `SetLaunchOverlayResolver(...)` integrado no `StartAsync`. |
| **Core (Retake)** | [AutomaticRetakeSettings.cs](../src/CS2Servers.Core/Retake/AutomaticRetakeSettings.cs) | Normalização e polling adaptativo (`15s` sem sala · `10s` sala ativa · `5s` quase cheia · `3s` cheia). |
| **Core (Retake)** | [AutomaticRetakeState.cs](../src/CS2Servers.Core/Retake/AutomaticRetakeState.cs) | Persistência atómica (`automatic-retake.json`, `.bak`, `.lock`, `WriteThrough`) com remoção de `RetakePassword` antes de gravar em disco. |
| **Core (Retake)** | [DotrakReservationProvider.cs](../src/CS2Servers.Core/Retake/DotrakReservationProvider.cs) | Cliente HTTPS estrito (`Bearer` + `X-CS2-Installation-Id`) com validação de frescura (`<= 120s`), campos obrigatórios de capitães e `SimulatedDotrakReservationProvider` para testes/lab. |
| **Core (Retake)** | [RetakeProfileService.cs](../src/CS2Servers.Core/Retake/RetakeProfileService.cs) | Construção dos overlays `Original` / `Retake` / `CasualMix` e validação pré-ativação (ID Dotrak, base CS2, `RedirectionGuard`, `gamemode_retakecasual.cfg`). |
| **Core (Retake)** | [RetakeTransitionManager.cs](../src/CS2Servers.Core/Retake/RetakeTransitionManager.cs) | Lock por instância, avisos RCON (`say`) com contagem regressiva `10/5/3/2/1s`, reconfirmação pré-paragem, suspensão/retoma de `AutoRecoveryCoordinator`, arranque controlado e verificação real via `meta list` + `css_plugins list`. |
| **Core (Retake)** | [AutomaticRetakeService.cs](../src/CS2Servers.Core/Retake/AutomaticRetakeService.cs) | Máquina de 16 estados, idempotência por `ActiveRoomId`/`LastHandledRoomId`, backoff exponencial (`10/20/40/80/160s`), recuperação de transições interrompidas, teto de tentativas (`MaxRecoveryAttempts` em 15 min) e apresentação visual (`FormatPresentation`). |
| **Core (Histórico)** | [UnifiedHistoryService.cs](../src/CS2Servers.Core/Notifications/UnifiedHistoryService.cs) | Projeção dos eventos de `automatic-retake.json` na componente `"Retake automático"`. |
| **Worker** | [WorkerRuntimeEngine.cs](../src/CS2Servers.Worker/WorkerRuntimeEngine.cs) · [NamedPipeIpcServer.cs](../src/CS2Servers.Worker/Ipc/NamedPipeIpcServer.cs) | Execução autónoma 24/7 sem Desktop, despacho dos 4 comandos IPC e emissão de `AutomaticRetakeChanged`. |
| **Desktop** | [Controls.xaml](../src/CS2Servers.Desktop/Themes/Controls.xaml) · [SiteIntegrationDialog.cs](../src/CS2Servers.Desktop/SiteIntegrationDialog.cs) · [RetakeInstanceConfigDialog.cs](../src/CS2Servers.Desktop/RetakeInstanceConfigDialog.cs) · [RetakeHistoryDialog.cs](../src/CS2Servers.Desktop/RetakeHistoryDialog.cs) · [IntegrationsView.xaml](../src/CS2Servers.Desktop/Views/IntegrationsView.xaml) · [IntegrationsView.xaml.cs](../src/CS2Servers.Desktop/Views/IntegrationsView.xaml.cs) · [WorkerBridgeService.cs](../src/CS2Servers.Desktop/Services/WorkerBridgeService.cs) · [ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs) | Switch moderno `ToggleSwitchStyle`, modal Dotrak em 3 colunas (`INSTÂNCIA | ID DOTRAK | RETAKE AUTOMÁTICO`), janela de configuração com secção avançada recolhível, modal de histórico virtualizado, badges por estado e menu contextual `⋮` com 8 ações. |

---

## 3. Correções Realizadas Durante a Validação

1. **`AutomaticRetakeService.ToMinimalSiteDto`:** passava `[]` em `Mappings`, impedindo a validação do ID Dotrak de 4 dígitos em `ValidateConfigWithStoreAsync` e `SaveConfigAsync`. Corrigido para projetar todos os `Mappings` reais de `PersistedSiteIntegrationRecord`.
2. **`AutomaticRetakeService.ExecuteManagedTransitionAsync`:** ao concluir a transição para `CasualMix` quando já existia uma partida ativa (`st.MatchActive == true`), o estado era temporariamente sobrescrito para `CasualRunning` até ao poll seguinte. Corrigido para preservar `MatchActive` imediatamente.
3. **`ProfileActions.cs`:** substituídas referências a `ResolveActiveInstallation()` e `MapCatalogService.Scan(...)` por `Installation.TryCreate(InstallationPathStore.SelectedRoot, out _)` e `MapCatalogService.ScanMaps(inst)`.

---

## 4. Contrato API no Dotrak (Publicado — commit `5647852`)

Endpoint autenticado (apenas HTTPS, headers `Authorization: Bearer <token>` e `X-CS2-Installation-Id`):

```http
GET /api/integrations/cs2-servers/reservations?integration_ids=1177,4976
```

Formato de resposta esperado:

```json
{
  "success": true,
  "server_time_utc": "2027-01-02T18:40:00Z",
  "servers": [
    {
      "integration_id": 1177,
      "server_id": 10,
      "room_id": 741,
      "has_active_room": true,
      "player_count": 10,
      "max_players": 10,
      "captain_count": 2,
      "captains_selected": true,
      "phase": "banindo_mapas",
      "match_active": false,
      "match_paused": false,
      "match_in_intermission_or_overtime": false,
      "match_in_recovery": false,
      "stats_processing_complete": false,
      "server_released": false,
      "updated_at": "2027-01-02T18:40:00Z"
    }
  ]
}
```

Regras de segurança do cliente no gestor:
- Rejeita HTTP não encriptado, credenciais na URL, IDs fora de `1000–9999`, `404` (`EndpointUnsupported`), `401/403/5xx`, timeouts, JSON inválido, ausência de campos de capitães/sala e payloads com mais de `120s`.
- Nenhuma falha de API é tratada como "servidor livre" (nunca interrompe partidas nem regressa ao Retake em erro).

---

## 5. Resultados dos Testes Automatizados (Release, `-warnaserror`)

Compilação: **`0 Aviso(s), 0 Erro(s)`** em todos os 9 projetos da solução.

| Suíte | Resultado | Cobertura relevante de Retake automático |
| --- | --- | --- |
| `CS2Servers.Core.Tests` | **271/271 aprovados** (`269/271` em paralelo + `2/2` reexecutados isoladamente sem alterações: `ObservationTests` e `InstanceLifecycleManagerTests`) | **14/14** em [AutomaticRetakeTests.cs](../tests/CS2Servers.Core.Tests/AutomaticRetakeTests.cs) cobrindo os 40 cenários obrigatórios (01–18 salas, 19–31 servidor/persistência/histórico, 32–40 comunicação/segurança/backoff/polling). |
| `CS2Servers.Worker.Tests` | **28/28 aprovados** | [AutomaticRetakeWorkerTests.cs](../tests/CS2Servers.Worker.Tests/AutomaticRetakeWorkerTests.cs): loop autónomo no `WorkerRuntimeEngine`, overlay, comandos IPC e emissão de `AutomaticRetakeChanged`. |
| `CS2Servers.Desktop.Tests` | **152/152 aprovados** | [AutomaticRetakeUiTests.cs](../tests/CS2Servers.Desktop.Tests/AutomaticRetakeUiTests.cs): modais, badges, 7 resoluções (`1920×1080` a `800×600`) e geração das 12 capturas PNG. |
| `CS2Servers.Updater.Tests` | **13/13 aprovados** | Sem regressões. |
| **Total** | **464/464 aprovados** | **Zero regressões.** |

---

## 6. Ensaio Real Isolado com `cs2.exe` (Porta `27135`)

Ensaio executado com `cs2.exe` real (`version 1.42.0.2/14202`) em ambiente temporário (`%TEMP%\cs2-retake-e2e-...`) com junção NTFS para `Laboratory\cs2-base` e cópia isolada de `Brics.dll` (`v2.4.10`, sem tocar nos repositórios `BricsPlugin`/`dotrak` nem nas instâncias existentes):

- **`RedirectionGuard`:** `False` (`0x00000000`).
- **Validação pré-ativação:** `IsValid=True` (`Configuração válida e pronta para isolamento seguro por instância.`).

| Cenário | Resultado real | Duração | Evidência RCON |
| --- | --- | --- | --- |
| **Test A:** Servidor livre → Retake nativo | `State=RetakeRunning`, `Profile=Retake`, `BricsLoaded=False`, PID `13640` | **`13,8 s`** | `hostname=[LAB] Retake Isolado`, `game_type=0`, `game_mode=5`, `sv_skirmish_id=0`, `mp_maxrounds=15`, `meta list: CounterStrikeSharp v1.0.381`, `css_plugins list: 0 plugins loaded.` |
| **Test B1:** `10/10` jogadores, `0` capitães | `State=WaitingForCaptains`, `Profile=Retake`, PID `13640` (inalterado) | `0 s` (sem reinício) | Processo preservado sem interrupção. |
| **Test B2:** `2` capitães confirmados → Casual / MIX | `State=CasualRunning`, `Profile=CasualMix`, `BricsLoaded=True`, PID `30560` | **`10,2 s`** | `hostname=[LAB] MIX Casual`, `game_type=0`, `game_mode=0`, `css_plugins list: [#1:LOADED]: "Brics" (2.4.10)`, `css_demostatus: [Brics] [Demo] Nao esta gravando demo.` |
| **Test B3a:** Confirmação de libertação #1 | `State=WaitingRetake`, `Profile=CasualMix`, `Confirmations=1` | — | Manteve Casual a aguardar espera + confirmação #2. |
| **Test B3b:** Confirmação #2 após `2,5 s` → Retake | `State=RetakeRunning`, `Profile=Retake`, `BricsLoaded=False`, PID `20392` | **`8,7 s`** | `hostname=[LAB] Retake Isolado`, `game_type=0`, `game_mode=5`, `css_plugins list: 0 plugins loaded.` |

Limpeza pós-ensaio confirmada: `0` processos `cs2.exe` ativos, `lab-retake-e2e` runtime e `servermaster-lab-retake-e2e.cfg` removidos com segurança, `server-2b67eb61538f` e `server-71070503d9d8` intactos.

> **Nota (separação real vs simulado):** no ensaio com `cs2.exe` real, o ciclo de arranque/paragem/isolamento/`Brics`/`Retake` foi 100% real; a resposta de reservas da API Dotrak foi fornecida por `SimulatedDotrakReservationProvider`, pois o endpoint `/reservations` ainda não existe no Dotrak.

---

## 7. Classificação de Prontidão

| Componente | Estado |
| --- | --- |
| Contratos, IPC e persistência atómica | **Pronto** |
| Isolamento físico de `BricsPlugin` por instância (`+css_basepath`) | **Validado com `cs2.exe` real** |
| Retake nativo do CS2 (`+game_alias retakes`, `game_mode=5`) | **Validado com `cs2.exe` real** |
| Ciclo completo `Retake → Casual (Brics) → Retake` | **Validado com `cs2.exe` real (reserva simulada)** |
| Máquina de estados e proteção de partidas/erros de API | **Validado em testes automatizados (40 cenários)** |
| Execução autónoma no Worker 24/7 | **Validado em testes automatizados** |
| Interface WPF (Integrações, modal 3 colunas, configuração, histórico) | **Validado em testes + 12 capturas (7 resoluções)** |
| Integração real end-to-end com reservas do Dotrak | **Aguarda endpoint `/reservations` no Dotrak** |

---

## 8. Capturas de Interface (`docs/assets/retake-automatico/`)

- [01 — Retake ativo](assets/retake-automatico/01-integracoes-retake-ativo.png)
- [02 — Aguardando jogadores](assets/retake-automatico/02-integracoes-aguardando-jogadores.png)
- [03 — Aguardando capitães (10/10, 1/2)](assets/retake-automatico/03-integracoes-aguardando-capitaes.png)
- [04 — A preparar MIX](assets/retake-automatico/04-integracoes-a-preparar-mix.png)
- [05 — Casual ativo (Brics)](assets/retake-automatico/05-integracoes-casual-ativo.png)
- [06 — Partida em andamento](assets/retake-automatico/06-integracoes-partida-em-andamento.png)
- [07 — A restaurar Retake](assets/retake-automatico/07-integracoes-a-restaurar-retake.png)
- [08 — Erro de comunicação API](assets/retake-automatico/08-integracoes-erro-api.png)
- [09 — Modal Dotrak em 3 colunas](assets/retake-automatico/09-modal-dotrak-3-colunas.png)
- [10 — Modal de configuração Retake](assets/retake-automatico/10-modal-config-retake.png)
- [11 — Modal de configuração Retake (avançado)](assets/retake-automatico/11-modal-config-retake-avancado.png)
- [12 — Modal de histórico Retake](assets/retake-automatico/12-modal-historico-retake.png)
