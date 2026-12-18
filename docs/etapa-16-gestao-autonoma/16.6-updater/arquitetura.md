# Arquitetura do Atualizador Seguro (`16.6`)

[Voltar ao índice](README.md)

## Separação de projetos e responsabilidades

1. **`CS2Servers.Contracts` (`SelfUpdateContracts.cs`, `IpcContracts.cs`)**
   - Define os modelos imutáveis partilhados entre `Worker`, `Updater` e `Desktop`: `UpdateChannel`, `SelfUpdatePolicy`, `SelfUpdateOperationState` (16 estados), `SignatureStatus` (6 estados), `SelfUpdateSignatureInfo`, `SelfUpdateManifest` (17 campos), `SelfUpdateHistoryEntryDto`, `SelfUpdateSettingsDto`, `SelfUpdateStatusDto` e `SelfUpdateActionRequest`.
   - Expõe os comandos IPC `IpcCommands.GetSelfUpdateStatus` e `IpcCommands.SelfUpdateAction`, além do evento assíncrono `IpcEventKind.SelfUpdateChanged`.
2. **`CS2Servers.Core` (`src/CS2Servers.Core/SelfUpdate/`)**
   - Reúne a lógica partilhada sem dependências WPF:
     - `ManifestSignatureService` — verificação criptográfica e utilitários efémeros para testes.
     - `SelfUpdateManifestValidator` — validação semântica, SemVer, plataforma, origem, esquemas IPC/dados e quarentena.
     - `SelfUpdateSettingsStore` — persistência atómica `.tmp`/`.bak` de preferências, `CachedETag`, quarentena e histórico (`<= 40` entradas).
     - `SelfUpdateStateStore` — persistência atómica de `self-update-state.json`, marcador `current-version.json` na diretoria de instalação e `logs/updater.log`.
     - `SelfUpdatePackagePreparer` — consulta HTTP condicional (`If-None-Match`), verificação de espaço em disco, transferência em streaming e extração segura.
     - `WatchdogSuspensionStore` — lease atómica `watchdog-suspend.json` com PID do detentor e expiração.
     - `UpdaterSingleInstanceGuard` — Mutex (`Local\CS2ServersV2_Updater_<hash>`) + `updater.lock`.
     - `SelfUpdateCoordinatorService` — coordenação periódica no Worker (`OnSchedulerTickAsync`, sem timers extras), preparação e despacho de operações ao `Updater`.
3. **`CS2Servers.Updater` (`src/CS2Servers.Updater/`)**
   - Processo independente (`Exe` sem WPF) com `Program.cs` (CLI `status`, `check`, `prepare`, `apply`, `rollback`, `recover`) e `SelfUpdateApplier.cs`.
   - Executa fora do processo ativo do `Worker` e da interface gráfica para substituir todos os binários da instalação de forma transacional.
4. **`CS2Servers.Worker`**
   - Integra `SelfUpdateCoordinatorService` em `WorkerRuntimeEngine` (`OnSchedulerTickAsync` ligando ao `AutomationSchedulerService`, proteção via `MaintenanceOrchestratorService`, difusão IPC via `NamedPipeIpcServer`).
   - `WorkerWatchdogSupervisor` respeita `WatchdogSuspensionStore` antes de relançar o Worker e cede saída limpa se o Worker filho sair durante uma suspensão ativa.
5. **`CS2Servers.Desktop`**
   - `ManagerUpdateView` (`src/CS2Servers.Desktop/Views/ManagerUpdateView.xaml` e `.xaml.cs`) em `Definições` e indicador `Gestor` (`RightUpdManager`) na secção `ATUALIZAÇÕES` do painel direito.
   - `PanelViewModel` (`ApplySelfUpdateStatus`, `ManagerUpdateSummaryText`, `LatestSelfUpdateStatus`, reset ao desconectar) e `ProfileActions` (`WireManagerUpdateControl`, sincronização inicial e subscrição de `IpcEventKind.SelfUpdateChanged`).
   - Comunicação exclusiva com o Worker através de `WorkerBridgeService`; sem implementação paralela de transferência/aplicação na UI.
