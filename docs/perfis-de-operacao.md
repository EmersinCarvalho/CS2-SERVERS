# Perfis de Operação — Manual, Semiautomático e Automático

> **Estado:** Implementado e validado por testes automatizados (`309/309`, 0 erros, 0 avisos) e ensaio ponta a ponta com o Worker publicado isolado. A validação com `cs2.exe` real em laboratório e a captura visual real de **Definições** aguardam instalação da base CS2 no laboratório e sessão gráfica ativa (ver [Limitações desta validação](#limitações-desta-validação)).

O CS2 Servers V2 disponibiliza três perfis de operação centrais em **Definições → 3. Perfis de operação**, partilhados entre a interface WPF e o Worker independente (`CS2Servers.Worker.exe`), mantendo a mesma autonomia quando a janela principal está fechada.

---

## Tabela de comportamento dos três perfis

| Funcionalidade / Ação | Manual (`Manual`) | Semiautomático (`Assisted`) | Automático (`ConservativeAutonomous`) |
| --- | --- | --- | --- |
| **Iniciar / parar / reiniciar servidores** | Apenas manualmente pela interface. | Arranque automático apenas das instâncias selecionadas; controlo manual pela interface. | Arranque e recuperação automática das instâncias selecionadas (com backoff e circuit breaker). |
| **Iniciar com o Windows (`HKCU Run`)** | Desativado. | Opcional (selecionável antes de guardar; sessão atual sem admin). | Opcional / ativo quando autorizado (sessão atual sem admin). |
| **Manter servidores ao fechar a janela** | Não (salvo escolha explícita no diálogo de fecho). | Sim (`ContinueAfterUiClose = true`). | Sim (`ContinueAfterUiClose = true`). |
| **Verificação de atualizações (Base CS2, SteamCMD, frameworks, plugins, Workshop)** | Apenas manual. | Periódica e automática (prepara fila). | Periódica e automática. |
| **Instalação de atualizações e reinícios** | Apenas manual. | **Requer confirmação explícita do utilizador** (`WaitingForMaintenance` / botão **Confirmar pendentes**). | Automática na janela configurada, respeitando a política de jogadores ligados. |
| **Plugins em política `Manual` / `Pinned`** | Permanecem manuais / fixos. | Permanecem manuais / fixos. | Permanecem manuais / fixos até autorização explícita. |
| **Atualização do próprio gestor (`CS2Servers.Updater`)** | `Manual`. | `CheckAndNotify`. | Bloqueada em `CheckAndNotify` sem canal oficial autenticado. |
| **Backups / pontos de recuperação** | Apenas manual. | Configurável manualmente. | Pontos automáticos de recuperação ativados (`AutoRecoveryPointsEnabled = true`). |
| **Pausa temporária de automações** | Disponível (pausa tarefas e atualizações). | Disponível (adia automáticas; manuais continuam pela mesma fila). | Disponível (adia automáticas; manuais continuam pela mesma fila). |

> **Nota de compatibilidade:** Os valores internos do enum `AutonomousOperationProfile` (`Manual`, `Assisted`, `ConservativeAutonomous`, `Custom`) foram preservados para compatibilidade retroativa com ficheiros existentes.

---

## Migração segura (sem inferência)

Quando o ficheiro `governance-settings.json` não existe ou provém da `SchemaVersion 1` com valor implícito `Custom` e sem escolha explícita do utilizador (`HasExplicitProfileChoice = false`):

- O perfil assume **`Manual`**.
- Todas as preferências existentes noutros ficheiros (`ExternalAlerts`, `autonomous-settings.json`, `automations.json`, `component-updates.json`, `instances.json`) são preservadas.
- **Nenhuma automação é ativada por inferência** (nem arranque com o Windows, nem `AutoStartWithManager`, nem atualizações automáticas da base/plugins).
- Uma intenção `ShouldRun` explicitamente autorizada anteriormente continua protegida até o utilizador escolher explicitamente o perfil **Manual**.

---

## Configuração por instância

Na área **Configuração por instância** de **Definições → 3. Perfis de operação**, cada servidor ativo permite definir:

| Opção | Descrição |
| --- | --- |
| **Arranque automático** (`AutoStartWithManager`) | Autoriza o arranque automático desta instância ao iniciar o Worker (nos perfis **Semiautomático** e **Automático**). |
| **Janela de manutenção própria** (`HH:mm` – `HH:mm`) | Substitui a janela horária global quando preenchida (vazio = usa a janela global). |
| **Política de jogadores ligados** | *Usar global*, *Aguardar esvaziar* (`DeferUntilEmpty`), *Avisar e adiar* (`WarnAndDefer`), *Executar no horário* (`ExecuteOnSchedule`), *Avisar e avançar* (`WarnAndProceedWhenUrgent`) ou *Bloquear sempre* (`BlockAlways`). Entre instâncias ativas afetadas pela mesma base, prevalece a política mais restritiva. |
| **Notificar falhas** (`NotifyOnFailure`) | Controla se falhas e alertas de recuperação desta instância disparam notificações/webhook externo (o histórico e os logs continuam sempre registados). |

---

## Fila única, pausa e decisões de recuperação

- **Coordenação única (`MaintenanceOrchestratorService`):** Arranques, paragens e reinícios (`InstanceStart`, `InstanceStop`, `InstanceRestart`) passam pela mesma fila/locks de operações incompatíveis que SteamCMD, atualizações de plugins/frameworks, backups e manutenção — evitando processos duplicados e escrita sobre ficheiros em uso.
- **Identidade de processos CS2:** No arranque do Worker, a reconciliação em duas fases confirma a identidade V2 antes de gerir qualquer processo ativo. Processos cuja identidade não esteja confirmada ficam como `ExternalConflict` (nunca adotados nem encerrados).
- **Contagem desconhecida de jogadores:** Quando RCON falha ou não devolve contagem legível, o gestor **nunca assume 0 jogadores** e adia a manutenção com o motivo explícito.
- **Pausa temporária e retoma:** O botão **Pausar automações** / **Retomar automações** persiste o estado no `governance-settings.json` e é imediatamente respeitado pelo Worker (`AutomationSchedulerService`, `CentralUpdateCoordinatorService`, `PluginAutoUpdateService`, `MaintenanceOrchestratorService`). Ações manuais continuam a funcionar pela mesma fila.
- **Falhas e recuperação:**
  - Falhas de transferência/execução aplicam **retries limitados (`MaxAttempts`) com backoff exponencial crescente** até `MaxBackoffMinutes`.
  - Operações interrompidas durante `Preparing` / `BackingUp` regressam a `Pending`; operações interrompidas durante `Applying` / `StoppingServers` / `RestartingServers` / `Validating` bloqueiam a base em `RecoveryRequired` até resolução manual.
  - Todas as decisões (ação, instância, motivo, início, fim, duração e resultado) ficam registadas em `operation-decisions.json` e projetadas no **Histórico Unificado**.

---

## Resultados dos testes

### Validado por simulação determinística (Core, Worker e Desktop)

Execução completa em Release (`-warnaserror`, 0 avisos, 0 erros): **`309/309`** testes aprovados (`193` Core, `84` Desktop, `21` Worker, `11` Updater).

Cobertura específica adicionada:

- **`OperationProfilesCoreTests` (`5` testes):**
  - Migração v1 implícito (`Custom`) → `Manual` sem ativar automações por inferência, preservando `ExternalAlerts`.
  - Pré-visualização com listas `AutomaticActionsSummary` e `ManualActionsSummary` para os 3 perfis e bloqueio do Updater automático sem canal autenticado.
  - Políticas `WarnAndDefer` (envia `say` RCON e adia), `ExecuteOnSchedule` (avisa e executa na janela) e override por instância (`BlockAlways` prevalece sobre global).
  - Pausa/retoma (adiamento de automáticas; manuais continuam na fila) e retries limitados com backoff exponencial crescente (`5 min → 10 min → limite 3`).
  - Recuperação de operação interrompida (`Preparing → Pending`; `Applying → RecoveryRequired` com desbloqueio manual).
  - Registo em `operation-decisions.json` e projeção em `UnifiedHistoryService` com `StartedAtUtc` e `CompletedAtUtc`.
- **`OperationProfilesWorkerTests` (`3` testes):**
  - Perfil `Manual` explícito não arranca instâncias automaticamente mesmo com `ShouldRun` ou `AutoStartWithManager`.
  - Perfil `Semiautomático` com `FakeAutostartRunner` (`WindowsAutostartManager`), arranque seletivo (`lab-01` sim / `lab-02` não), persistência da pausa ao reabrir o Worker, retenção de atualização em `WaitingForMaintenance` e execução após `ConfirmPendingMaintenanceAsync`.
  - Perfil `Automático`: reconciliação de processo próprio sem duplicado, classificação de processo externo como `ExternalConflict` sem adoção nem encerramento, e bloqueio/coordenação de `StartInstanceAsync` concorrente durante `Cs2BaseUpdate` ativa na mesma base.
- **`OperationProfilesUiTests` (`1` teste STA):**
  - `SettingsGovernanceView`: seleção dos 3 cartões de perfil, pré-visualização antes de guardar, badge de pausa, botão **Retomar automações**, botão **Confirmar pendentes**, motivo de adiamento, round-trip completo de `InstancePolicies` e eventos de pausa/confirmação.

### Limitações desta validação

- **Execução com `cs2.exe` real em laboratório:** A pasta `%LOCALAPPDATA%\CS2Servers\V2\Laboratory` contém atualmente apenas `plugin-updates.json` (sem a base CS2 de ~67 GiB em `cs2-base\game\bin\win64\cs2.exe`). A instalação V1 em `C:\CS2Manager` foi mantida completamente intocada; por isso, os cenários com processos, SteamCMD e plugins foram validados via simulação e o fluxo IPC/Worker real foi validado com perfil isolado.
- **Captura visual real de Definições:** A sonda gráfica na sessão Windows atual devolveu `NonBlackSamples: 0` (ecrã/sessão gráfica inativa). Não foi gerada nenhuma captura simulada; assim que a sessão estiver desbloqueada, poderá ser capturada diretamente a página **Definições → 3. Perfis de operação**.

---

## Ficheiros principais

- Contratos: [`GovernanceContracts.cs`](../src/CS2Servers.Contracts/GovernanceContracts.cs) · [`IpcContracts.cs`](../src/CS2Servers.Contracts/IpcContracts.cs)
- Core: [`OperationDecisionStore.cs`](../src/CS2Servers.Core/Governance/OperationDecisionStore.cs) · [`AutonomousProfileService.cs`](../src/CS2Servers.Core/Governance/AutonomousProfileService.cs) · [`GovernanceManagerService.cs`](../src/CS2Servers.Core/Governance/GovernanceManagerService.cs) · [`MaintenanceOrchestratorService.cs`](../src/CS2Servers.Core/Maintenance/MaintenanceOrchestratorService.cs) · [`UnifiedHistoryService.cs`](../src/CS2Servers.Core/Notifications/UnifiedHistoryService.cs)
- Worker e Desktop: [`WorkerRuntimeEngine.cs`](../src/CS2Servers.Worker/WorkerRuntimeEngine.cs) · [`NamedPipeIpcServer.cs`](../src/CS2Servers.Worker/Ipc/NamedPipeIpcServer.cs) · [`WorkerBridgeService.cs`](../src/CS2Servers.Desktop/Services/WorkerBridgeService.cs) · [`SettingsGovernanceView.xaml`](../src/CS2Servers.Desktop/Views/SettingsGovernanceView.xaml) · [`SettingsGovernanceView.xaml.cs`](../src/CS2Servers.Desktop/Views/SettingsGovernanceView.xaml.cs) · [`ProfileActions.cs`](../src/CS2Servers.Desktop/ProfileActions.cs)
- Testes: [`OperationProfilesCoreTests.cs`](../tests/CS2Servers.Core.Tests/OperationProfilesCoreTests.cs) · [`OperationProfilesWorkerTests.cs`](../tests/CS2Servers.Worker.Tests/OperationProfilesWorkerTests.cs) · [`OperationProfilesUiTests.cs`](../tests/CS2Servers.Desktop.Tests/OperationProfilesUiTests.cs)
