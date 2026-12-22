# Reinstalação, Reparação e Segurança da Base CS2 (`v2.2.2`)

> **Estado:** Concluída em `21/12/2026` — **`316/316`** testes automatizados aprovados (`0` avisos, `0` erros Release) e **`7/7`** cenários reais executados no Windows com o instalador [CS2Servers-v2.2.2-win-x64-setup.exe](../artifacts/releases/v2.2.2/CS2Servers-v2.2.2-win-x64-setup.exe).

---

## 1. Causas concretas encontradas

1. **Pasta de instalação da aplicação (`{app}`):**
   - O instalador [CS2ServersV2.iss](../installer/CS2ServersV2.iss) utilizava `DirExistsWarning=auto` sem classificar os ficheiros existentes, não gravava um manifesto de identidade V2 (`.cs2servers-v2-install.json`) nem incluía `[UninstallDelete]` para artefactos criados em execução pelo Updater dentro de `{app}` (`current-version.json`, `.updater\`, `logs\`, `staging\`, `Demo\`).
   - Também não havia snapshot/verificação de paridade entre `CS2Servers.Desktop.exe`, `CS2Servers.Worker.exe` e `CS2Servers.Updater.exe` pós-instalação nem reconciliação da entrada `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\CS2ServersV2_Worker_Autostart`.
2. **Pasta da base CS2 e `installation-path.txt`:**
   - `Installation.PrepareRoot()` recusava **qualquer** pasta não vazia sem `.cs2servers-v2`, mesmo quando só continha ficheiros residuais reconhecidos da V2 (como `%LOCALAPPDATA%\CS2Servers\V2\Laboratory`, que continha apenas `plugin-updates.json` e `plugin-updates.json.bak`).
   - Além disso, o ficheiro `installation-path.txt` do perfil real foi encontrado a apontar para `C:\CS2Manager\servidor` (instalação V1), e os coordenadores automáticos (`MaintenanceOrchestratorService`, `CentralUpdateCoordinatorService`, `PluginAutoUpdateService`, `AutomationSchedulerService`) e o `WorkerSingleInstanceGuard` não validavam estritamente a propriedade V2 antes de escrever.
3. **Arranque automático com o Windows:**
   - `WindowsAutostartManager` verificava apenas se a chave `CS2ServersV2_Worker_Autostart` existia, sem confirmar se o executável referenciado ainda correspondia à instalação atual nem remover entradas duplicadas `CS2ServersV2*`.
4. **Bug descoberto no ensaio real do instalador (`2.2.2`):**
   - Na primeira execução silenciosa de reinstalação (`S2`), `NextButtonClick(wpSelectDir)` exibiu `MsgBox` sem guarda `if not WizardSilent`, ficando à espera de interação. Corrigido no script Inno Setup e revalidado com os 7 cenários reais.

---

## 2. Novo comportamento implementado

### Instalador e Updater (`{app}`)

Classificação automática da pasta destino em [CS2ServersV2.iss](../installer/CS2ServersV2.iss) e [AppInstallationValidator.cs](../src/CS2Servers.Core/SelfUpdate/AppInstallationValidator.cs):

| Estado detetado | Comportamento |
| --- | --- |
| **Pasta vazia / nova** | Instalação limpa com geração de `.cs2servers-v2-install.json`. |
| **Instalação V2 válida (outra versão)** | Oferece **Atualizar** na mesma pasta, preservando dados. |
| **Instalação V2 válida (mesma versão)** | Oferece **Reparar** na mesma pasta (repõe os 3 executáveis e manifesto). |
| **Instalação incompleta / versões incompatíveis** | Oferece **Reparar instalação incompleta**, alinhando Desktop, Worker e Updater. |
| **Apenas ficheiros residuais reconhecidos da V2** | Permite **Reinstalar na mesma pasta** tratando resíduos transitórios com segurança (`.updater\staging`, `*.tmp`). |
| **Ficheiros desconhecidos** | **Bloqueia sempre** (interativo e silencioso), lista os nomes exatos dos ficheiros que impedem a operação e permite escolher outra pasta. Nada é apagado. |
| **Pasta V1 (`C:\CS2Manager` ou subpasta)** | **Bloqueia sempre** sem tocar em nenhum ficheiro. |

- **Preparação, paridade e recuperação:**
  - `scripts/build-release.ps1` verifica que `CS2Servers.Desktop.exe`, `CS2Servers.Worker.exe` e `CS2Servers.Updater.exe` têm todos `FileVersion == 2.2.2.0` e grava `.cs2servers-v2-install.json`.
  - Durante a substituição no instalador, é criado snapshot em `{tmp}\cs2v2-rollback\`; no `ssPostInstall`, se a paridade falhar ou faltar o manifesto, os executáveis anteriores são restaurados.
  - No `SelfUpdateApplier`, o pacote em `staging` é validado via `VerifyExecutableSuiteParity` **antes** da cópia e novamente após a cópia, acionando rollback automático em caso de falha.
- **Reconciliação de arranque automático (`HKCU\...\Run`):**
  - Após instalação, reparação, mudança de pasta ou atualização pelo Updater, a entrada canónica `CS2ServersV2_Worker_Autostart` é atualizada para apontar para o `CS2Servers.Worker.exe` atual e quaisquer entradas duplicadas `CS2ServersV2*` que apontem para `CS2Servers.Worker.exe` são removidas.

### Separação de executáveis e dados preservados

- **Executáveis da aplicação:** `%LOCALAPPDATA%\Programs\CS2 Servers V2` (ou pasta escolhida pelo utilizador).
- **Dados do utilizador preservados:** `%LOCALAPPDATA%\CS2Servers\V2` (ou `CS2SERVERS_V2_DATA_DIR`):
  - `instances.json` e credenciais protegidas por Windows DPAPI (`CurrentUser`).
  - Backups e pontos de recuperação.
  - Automatizações, rotações, mapas, plugins, notificações, históricos e preferências de interface.
  - Base CS2 exclusiva da V2 (por omissão em `%LOCALAPPDATA%\CS2Servers\V2\Laboratory`).
- **Na desinstalação:** são removidos apenas executáveis, atalhos, a entrada `HKCU\...\Run` e resíduos conhecidos do gestor/Updater dentro de `{app}` (`current-version.json`, `.cs2servers-v2-install.json`, `*.tmp`, `.updater`, `logs`, `staging`, `Demo`). O assistente informa explicitamente quais dados serão preservados; nada em `%LOCALAPPDATA%\CS2Servers\V2` é removido automaticamente (nem em pastas com ficheiros desconhecidos).

### Proteção da base CS2 (`BasePathSafetyValidator`)

Criado [BasePathSafetyValidator.cs](../src/CS2Servers.Core/Operations/BasePathSafetyValidator.cs), integrado em `Installation.PrepareRoot()`, `MaintenanceOrchestratorService`, `CentralUpdateCoordinatorService`, `PluginAutoUpdateService`, `AutomationSchedulerService`, `WorkerSingleInstanceGuard`, `WorkerRuntimeEngine` e `Cs2BaseView`:

- `BlockedV1Path` (`C:\CS2Manager` e subpastas ou assinaturas V1): bloqueia operações automáticas e manuais de escrita, impede criação/remoção de `worker-base.lock` na V1, preserva os dados existentes, emite alerta crítico `base-path-unsafe` no Worker e exibe banner com botão rápido **Usar pasta padrão V2** em **Base CS2**.
- `UncertainOwnership` (ficheiros desconhecidos sem `.cs2servers-v2`): bloqueia escrita e lista exatamente os ficheiros desconhecidos sem apagar nada.
- `RecognizedV2Residual` (apenas ficheiros reconhecidos da V2 como `plugin-updates.json`, `worker-base.lock`, etc.): bloqueia escrita automática até preparação, mas permite preparar a pasta com consentimento sem perder ficheiros.
- `ConfirmedV2` (contém `.cs2servers-v2` e não é V1): autorizada para operações automáticas e manuais.

---

## 3. Resultados da validação

### Validado de forma REAL no Windows (`CS2Servers-v2.2.2-win-x64-setup.exe`)

Executado em diretórios descartáveis com `CS2SERVERS_V2_DATA_DIR` isolado e snapshot/restauro das chaves HKCU (`Uninstall` e `Run`), mantendo `C:\CS2Manager`, `%LOCALAPPDATA%\CS2Servers\V2` e `%LOCALAPPDATA%\Programs\CS2 Servers V2` intactos:

| Cenário | Resultado real |
| --- | --- |
| **S1 — Instalação limpa (`app1`)** | **PASS** (`ExitCode=0`, 3 executáveis em `2.2.2.0`, `.cs2servers-v2-install.json` presente). |
| **S2 — Desinstalação + Reinstalação na mesma pasta com resíduos V2 (`app1`)** | **PASS** (`LeftAfterUninst=0` após limpeza `[UninstallDelete]`; após plantar resíduos V2 `.updater\leftover.txt` e `current-version.json`, reinstalação na mesma pasta concluiu com `ExitCode=0`, 3 executáveis em `2.2.2.0` e `instances.json`/`backups` 100% preservados). |
| **S3 — Atualização `2.2.1 → 2.2.2` na mesma pasta (`app2`)** | **PASS** (`2.2.1.0 → 2.2.2.0`, `ExitCode=0`, dados preservados). |
| **S4 — Reparação de instalação incompleta (`app2`, sem `CS2Servers.Worker.exe`)** | **PASS** (`ExitCode=0`, `CS2Servers.Worker.exe` reposto e paridade `2.2.2.0` nos 3 executáveis). |
| **S5 — Bloqueio de pasta com ficheiros desconhecidos (`app3`)** | **PASS** (`ExitCode=1`, `arquivo-utilizador.txt` intacto, zero executáveis escritos). |
| **S6 — Bloqueio do caminho V1 (`C:\CS2Manager`)** | **PASS** (`ExitCode=1`, `LastWriteTimeUtc` da V1 inalterado). |
| **S7 — Reconciliação de `HKCU\...\Run` ao mudar pasta (`app4`)** | **PASS** (`CS2ServersV2_Worker_Autostart` atualizado para `app4\CS2Servers.Worker.exe` e entrada duplicada `CS2ServersV2_Worker_Duplicate` removida). |

### Validado por testes automatizados simulados (`316/316`, Release `-warnaserror`)

- **Core (`196/196`):** [InstallReinstallAndBaseSafetyTests.cs](../tests/CS2Servers.Core.Tests/InstallReinstallAndBaseSafetyTests.cs) (6 estados de `BasePathSafetyValidator`, preservação de resíduos V2 em `PrepareRoot`, recusa de ficheiros desconhecidos, classificação de `AppInstallationValidator`, limpeza segura de resíduos e reconciliação/deduplicação em `WindowsAutostartManager`).
- **Updater (`13/13`):** [InstallParityAndRepairTests.cs](../tests/CS2Servers.Updater.Tests/InstallParityAndRepairTests.cs) (rollback automático quando `staging` tem paridade incompleta e recuperação de atualização interrompida em `Applying`), mais todos os testes `Stage166*`.
- **Worker (`22/22`):** [BasePathProtectionWorkerTests.cs](../tests/CS2Servers.Worker.Tests/BasePathProtectionWorkerTests.cs) (perfil **Automático** com `installation-path.txt` apontado para `C:\CS2Manager\servidor`: emite alerta crítico, preserva `lab-01`, bloqueia/adia escrita automática na base e regista decisão no histórico unificado).
- **Desktop (`85/85`):** [Cs2BaseSafetyUiTests.cs](../tests/CS2Servers.Desktop.Tests/Cs2BaseSafetyUiTests.cs) (banner de alerta e bloqueio do botão de instalação para `C:\CS2Manager\servidor` e pasta com ficheiro desconhecido).

### Nota sobre o instalador `v2.2.2`

- Caminho: [CS2Servers-v2.2.2-win-x64-setup.exe](../artifacts/releases/v2.2.2/CS2Servers-v2.2.2-win-x64-setup.exe) (`93 858 496` bytes)
- SHA-256: `51a35c25d741a039587091e950e54edf2decf39007565c3e0dbeb2417b7f590a` ([SHA256SUMS.txt](../artifacts/releases/v2.2.2/SHA256SUMS.txt))
- Publicação autónoma: [artifacts/CS2Servers-v2.2.2-win-x64/](../artifacts/CS2Servers-v2.2.2-win-x64/) (`0` PDBs, `0` fugas de caminhos locais, paridade `2.2.2.0` nos 3 executáveis).
