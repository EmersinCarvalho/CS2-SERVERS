# Etapa 12 — Backups e recuperação

[Voltar ao índice](README.md) · [Voltar ao projeto](../README.md)

## Resumo

Implementação do módulo central de backups, verificação de integridade, portabilidade segura e restauro transacional (`BackupService`, `BackupCrypto`, `BackupMetadataStore`, `BackupModels`) em `CS2Servers.Core`, integrado com o agendador da Etapa 11 (`AutomationKind.CreateBackup` e pontos pré-atualização), com os pontos de recuperação de extensões/edição de instâncias e com a janela independente `BackupsWindow` e assistentes (`CreateBackupDialog`, `RestoreBackupDialog`) no `CS2Servers.Desktop`.

## Arquitetura e formato dos backups

### Core (`src/CS2Servers.Core/Backups/`)

- [BackupModels.cs](../src/CS2Servers.Core/Backups/BackupModels.cs): define `BackupComponents` (`ManagerSettings`, `Instances`, `ServerCfgs`, `Extensions`, `MapsAndRotations`, `Automations`, `LogsAndHistory`, `DefaultFull`), `BackupMode` (`Full`, `SingleInstance`, `Custom`), `BackupPortabilityMode` (`LocalProtected`, `PortableNoCredentials`, `PortableEncryptedCredentials`), `BackupIntegrityState` (`Unverified`, `Verified`, `Corrupted`, `IncompatibleVersion`), `BackupManifest`, `BackupCatalogEntry`, `BackupRetentionPolicy`, `BackupSettings`, `BackupHistoryEntry`, `RestorePreview`, `RestoreOptions` e `RestoreResult`.
- [BackupCrypto.cs](../src/CS2Servers.Core/Backups/BackupCrypto.cs): cofre autenticado para exportação portátil opcional (`CS2V2-ENC-1` + salt 16 B + nonce 12 B + tag GCM 16 B + AES-256-GCM com PBKDF2-SHA256 `600 000` iterações), limpeza de `sv_password`/`rcon_password` em ficheiros `.cfg` (`SanitizeCfgForPortableExport`) e remoção de passwords em `instances.json` (`StripPasswordsFromInstancesDocument`).
- [BackupMetadataStore.cs](../src/CS2Servers.Core/Backups/BackupMetadataStore.cs): persistência atómica em `%LOCALAPPDATA%/CS2Servers/V2/` para `backup-settings.json`, `backup-index.json` e `backup-history.json` (com `.lock`, `.tmp`, `.bak` e limite de `300` entradas no histórico).
- [BackupService.cs](../src/CS2Servers.Core/Backups/BackupService.cs): motor central independente de WPF com porta de exclusão mútua (`operationGate`) para impedir operações concorrentes incompatíveis, cálculo SHA-256 entrada a entrada, verificação completa de arquivo, exportação portátil, pré-visualização com deteção de conflitos e processos ativos, restauro transacional com rollback automático em caso de erro/cancelamento, pontos de recuperação automáticos e política de retenção.

### Estrutura do arquivo ZIP (`FormatVersion = 1`)

- `manifest.json`: identificador único, nome, descrição, data UTC, versão do gestor (`2.12.0`), `FormatVersion`, modalidade, portabilidade, componentes incluídos, instâncias associadas, flag/motivo de ponto de recuperação, tamanho descomprimido, lista de `BackupFileEntry` (`ArchivePath`, `Component`, `SizeBytes`, `Sha256`) e `CredentialsRequiringReconfiguration`.
- `files/profile/...`: dados V2 (`installation-path.txt`, `backup-settings.json`, `instances.json`, `rotations.json`, `automations.json`, `backup-history.json`).
- `files/install/...`: CFGs dos servidores, `addons/**`, `gameinfo.gi`, `extensions-state.json`, `plugins-metadata.json`, `workshop-library.json`, `.rcon.protected` (apenas em `LocalProtected`), histórico e logs opcionais.
- **Exclusão da base oficial CS2 (~70 GiB):** os coletores leem apenas diretórios V2 declarados e excluem ficheiros oficiais recuperáveis pelo SteamCMD (`cs2.exe`, `*.vpk`, `steamapps`, `steamcmd`).
- `credentials.enc`: presente apenas no modo `PortableEncryptedCredentials`, protegido por AES-256-GCM.

### Desktop (`src/CS2Servers.Desktop/`) e integrações

- [BackupsWindow.xaml](../src/CS2Servers.Desktop/BackupsWindow.xaml) e [BackupsWindow.xaml.cs](../src/CS2Servers.Desktop/BackupsWindow.xaml.cs): janela independente em três abas (**Backups**, **Agendamento**, **Histórico**), cards de armazenamento/total/último backup, barra de progresso com cancelamento e limpeza em `Closed`. Reutiliza `PanelStyles.xaml` centralizado em `App.xaml`.
- [BackupWizardDialog.cs](../src/CS2Servers.Desktop/BackupWizardDialog.cs): assistentes modais `CreateBackupDialog` e `RestoreBackupDialog` (pré-visualização de ficheiros, conflitos de ID/porta/caminho, instâncias ativas bloqueantes e confirmação explícita).
- [AutomationModels.cs](../src/CS2Servers.Core/Automation/AutomationModels.cs) e [AutomationSchedulerService.cs](../src/CS2Servers.Core/Automation/AutomationSchedulerService.cs): adicionado `AutomationKind.CreateBackup` com aplicação automática de retenção e criação de ponto de recuperação `"Pré-atualização CS2"` antes de `UpdateCs2Base`.
- [ExtensionsWindow.xaml.cs](../src/CS2Servers.Desktop/ExtensionsWindow.xaml.cs), [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml) e [ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs): botão `Backups e Recuperação` (`OpenBackupsBtn`) e pontos de recuperação automáticos antes de instalar/atualizar frameworks, importar plugins e guardar alterações em instâncias existentes.

## Segurança, restauro, retenção e limitações

1. **DPAPI e portabilidade:** backups locais (`LocalProtected`) preservam os blobs DPAPI `CurrentUser` (`CS2V2-DPAPI-1`). Exportações portáteis removem por padrão todas as passwords e registam quais instâncias requerem reconfiguração (`PortableNoCredentials`); opcionalmente cifram credenciais com AES-256-GCM (`PortableEncryptedCredentials`), re-encriptando em DPAPI local no restauro em nova máquina/utilizador. Nunca são guardadas palavras-passe em texto simples.
2. **Proteções de arquivo:** validação contra Zip Slip (`..`, caminhos absolutos, `\0`), links simbólicos UNIX (`0xA000`), reparse points NTFS (`ArchiveSecurity.EnsureNoReparsePoints`), limite de `10 000` entradas e `512 MiB` descomprimidos (`MaxBackupExtractedBytes`), além da recusa explícita de diretórios dentro de `C:\CS2Manager`.
3. **Restauro transacional e segurança operacional:**
   - Bloqueado em modo de demonstração (`!isProfileModeActive`) e sempre que existam processos afetados em execução (`StartRequested`, `ProcessCreated`, `Ready`, `Stopping`, `ExternalConflict`).
   - Cria ponto de recuperação pré-restauro por omissão, realiza snapshot prévio de rollback em `%TEMP%` e repõe integralmente o estado anterior se ocorrer erro ou cancelamento a meio.
   - Nunca inicia servidores automaticamente após restaurar e desativa todas as tarefas em `automations.json` importado (`IsEnabled = false`, `NextRunUtc = null`) até revisão manual.
4. **Retenção automática:** avalia limites por quantidade (`MaxCount`), idade (`MaxAgeDays`) e armazenamento (`MaxTotalBytes`), protegendo sempre backups com `IsProtected = true` e garantindo que **o último backup íntegro nunca é apagado** pela política de retenção.
5. **Limitação dos backups agendados:** tal como o restante motor da Etapa 11, backups automáticos agendados executam apenas enquanto o gestor `CS2Servers.Desktop.exe` estiver aberto (não existe serviço Windows separado nesta fase).

## Testes automatizados

Suite em [BackupTests.cs](../tests/CS2Servers.Core.Tests/BackupTests.cs) com diretórios temporários isolados, relógio simulado e `--blame-hang-timeout 15s`:

- Criação de backups `Full`, `SingleInstance` e `Custom`, confirmando exclusão de `cs2.exe`/`.vpk` e validação SHA-256.
- Deteção de ficheiro adulterado (`Corrupted`), entrada não declarada e versão de manifesto incompatível (`IncompatibleVersion`).
- Restauro completo e parcial com fidelidade de hashes, desativação de tarefas automáticas importadas e rollback transacional após falha simulada a meio do commit.
- Bloqueio durante operações concorrentes incompatíveis (`operationGate`), cancelamento com remoção de `.tmp` e falha por espaço insuficiente em disco.
- Bloqueio com instâncias ativas, deteção de conflitos de ID/porta na pré-visualização e importação como nova instância.
- Portabilidade (`PortableNoCredentials` sem segredos em texto simples; `PortableEncryptedCredentials` AES-256-GCM rejeitando palavra-passe errada e restaurando em segunda instalação V2).
- Rejeição de arquivos Zip Slip, retenção automática preservando backups protegidos e o último backup íntegro, integração `AutomationKind.CreateBackup` e ponto de recuperação antes de `UpdateCs2Base`.

## Resultados de validação, ciclo completo e métricas

- **Compilação Release:** `.\.dotnet\dotnet.exe build CS2Servers.sln -c Release` -> **0 erros, 0 avisos**.
- **Suíte completa (`--blame-hang-timeout 15s`):** **98/98 aprovados** (`82` em `CS2Servers.Core.Tests` + `16` em `CS2Servers.Desktop.Tests`).
- **UI publicada em `800×600` e `1366×768` (`artifacts/CS2Servers-win-x64/CS2Servers.Desktop.exe`):** `OpenBackupsBtn`, `CreateBackupBtn`, `BackupsList`, `BackupHistoryList` e todas as 3 abas (`Backups`, `Agendamento`, `Histórico`) confirmados visíveis (`IsOffscreen=False`).

### Métricas de CPU e RAM (UI publicada e ciclo completo isolado ~12 MiB)

| Cenário medido | Duração | CPU (%) | RAM Privada (MiB) | Working Set (MiB) |
| --- | ---: | ---: | ---: | ---: |
| UI em repouso (`CS2Servers.Desktop.exe`) | — | 3,42% | 109,14 | 154,01 |
| UI com módulo **Backups e Recuperação** aberto | — | 5,09% | 128,22 | 161,08 |
| Criação de backup completo simulado (12,0 MiB comprimidos) | 716 ms | 6,41% | 27,79 | 58,11 |
| Verificação de integridade SHA-256 | 67 ms | 7,23% | 28,52 | 59,29 |
| Restauro transacional (incl. ponto de recuperação pré-restauro) | 626 ms | 7,33% | 39,98 | 72,07 |

- **5 ciclos abertura/fecho de `BackupsWindow` (sem `GC.Collect`):** `125,46` -> `130,40` -> `132,43` -> `130,08` -> `130,59 MiB` privados (estabilizado, sem crescimento descontrolado).
- **Ciclo real de backup -> verificação -> mutação/eliminação -> restauro em ambiente isolado:**
  - **7/7 ficheiros verificados com correspondência exata SHA-256 antes vs depois do restauro** (`installation-path.txt`, `rotations.json`, `servermaster-lab-1.cfg`, `core.json`, `sample-a.bin`, `sample-b.bin`, `sample-c.bin`).
  - Tarefas de automatização importadas confirmadas desativadas (`ImportedTasksDisabled=True`).
  - `LeftoverTempDirs=0`, `LeftoverTmps=0` e zero processos residuais após conclusão.

## Estado de validação com CS2 real

Validado integralmente com base CS2 real, SteamCMD, `Metamod:Source`, `CounterStrikeSharp`, `LabStatusPlugin`, `4` mapas Workshop e arranque simultâneo de `cs2.exe` na [Etapa 13.7](etapa-13-validacao-integrada/13.7-backups-recuperacao-real.md) (`117/117` testes aprovados após correções de streaming até `4 GiB`, scrubbing estendido portátil e preservação do backup íntegro mais recente na retenção). Na [Etapa 13.8](etapa-13-validacao-integrada/13.8-estabilidade-otimizacao.md), adicionou-se redação inline de `rcon_password`/`sv_password`/`sv_setsteamaccount` em `BackupCrypto.SanitizeLogOrHistoryForPortableExport`, brushes congelados em `BackupsWindow` e backup em vivo (`Soak138-LiveTriple`, `68 004,1 KiB`) durante `3` servidores ativos (`122/122` testes aprovados).

- **Permanece pendente:** validação da portabilidade entre contas ou computadores Windows distintos ([limitacoes-conhecidas.md](limitacoes-conhecidas.md)).
