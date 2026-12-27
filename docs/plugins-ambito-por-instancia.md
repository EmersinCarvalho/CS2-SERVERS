# Âmbito de plugins — Global e por instância

Data: `27/12/2026` · Versão de referência: `2.2.8.0` (publicação dedicada em `artifacts/CS2Servers-v2.2.8-scope-win-x64/`, sem alterar `artifacts/releases/v2.0.0`–`v2.2.8`).

## 1. Objetivo

Permitir que cada plugin CounterStrikeSharp seja:

- **Global (`Global`)** — disponível para todas as instâncias que partilham a base CS2;
- **Por instância (`PerInstance`)** — atribuído a uma ou mais instâncias específicas, com isolamento real dentro do processo `cs2.exe` (um plugin atribuído a A não é carregado em B);
- **Legado (`LegacyShared`)** — plugins pré-existentes detetados antes da existência do campo `Scope`, preservados na base partilhada com etiqueta explícita **`Legado (por migrar)`** até o utilizador decidir migrá-los.

Os frameworks da base partilhada (**Metamod:Source** e **CounterStrikeSharp**, bem como **CS2Fixes**) ficam explicitamente fora desta escolha (`CanManageScope = false`).

---

## 2. Mecanismo de isolamento real no CS2

No `CounterStrikeSharp v1.0.381` (`net10.0`) instalado no laboratório, `src/mm_plugin.cpp` lê o argumento `+css_basepath` da linha de comando do `cs2.exe` e resolve `plugins/`, `configs/`, `gamedata/`, `shared/`, `lang/`, `logs/`, `api/` e `dotnet/` sob `GameDirectory() + RelativeDirectory(basePath)`.

A V2 materializa uma raiz CSS isolada por instância em cada arranque (`InstancePluginRuntimeMaterializer`):

```text
<baseDir>/game/csgo/addons/cs2servers-instances/<safeId>/counterstrikesharp/
  ├─ api/       → NTFS Junction para o CSS partilhado
  ├─ bin/       → NTFS Junction para o CSS partilhado
  ├─ dotnet/    → NTFS Junction para o CSS partilhado
  ├─ lang/      → NTFS Junction para o CSS partilhado
  ├─ configs/
  │   ├─ admins.json / core.json / ... → NTFS Junction ou cópia de suporte
  │   └─ plugins/<NomePlugin>/         → NTFS Junction para o store canónico (Global ou instância)
  ├─ gamedata/  → overlay (base partilhada + plugins da instância)
  ├─ shared/    → overlay (base partilhada + plugins da instância)
  ├─ logs/      → diretório real independente por instância
  └─ plugins/
      ├─ <GlobalOuLegado>/ → NTFS Junction para <baseDir>/game/csgo/addons/counterstrikesharp/plugins/<Nome>/
      └─ <Exclusivo>/      → NTFS Junction para <root>/instances/<id>/plugins-store/plugins/<Nome>/
```

### Armazenamento canónico

| Âmbito | Diretório canónico de ficheiros | Diretório canónico de configurações | ID interno |
| --- | --- | --- | --- |
| `LegacyShared` / `Global` | `<baseDir>\game\csgo\addons\counterstrikesharp\plugins\<Nome>\` | `<baseDir>\game\csgo\addons\counterstrikesharp\configs\plugins\<Nome>\` | `css:<nome>` |
| `PerInstance` | `<root>\instances\<id>\plugins-store\plugins\<Nome>\` | `<root>\instances\<id>\plugins-store\configs\plugins\<Nome>\` | `css:<nome>@<id>` |

### Argumentos e segurança

- `ServerConfigGenerator.BuildLaunchArguments(...)` passou a aceitar `cssBasePathRelative` e adicionou `css_basepath` a `ReservedOptionRegex()` para impedir que argumentos manuais do utilizador substituam o caminho isolado.
- `DirectoryJunctionHelper` cria Directory Junctions NTFS via Win32 P/Invoke (`FSCTL_SET_REPARSE_POINT` / `IO_REPARSE_TAG_MOUNT_POINT`), sem privilégios de administrador e sem `cmd.exe`.
- **Regra de segurança crítica:** nunca usar `Directory.Delete(dir, true)` nem `Directory.EnumerateFiles(..., AllDirectories)` sobre `addons/`. A remoção segura usa `DirectoryJunctionHelper.SafeDeleteDirectoryPreservingJunctionTargets`, preservando integralmente os alvos canónicos; a enumeração de backups usa `EnumerateRealFilesSkippingReparseAndRuntime`.
- `InstanceLifecycleManager` adquire um `InstanceRuntimeLease` ao iniciar e ao reconciliar instâncias, libertando-o em saída, detach, timeout, cancelamento ou erro.

> **Nota sobre plugins de terceiros com caminhos fixos:** o isolamento real abrange os diretórios geridos pelo `CounterStrikeSharp` via `+css_basepath`. Se um plugin codificar internamente um caminho absoluto/relativo fixo (por exemplo, o `Brics` no ensaio real procurou `addons\counterstrikesharp\data\Brics\server-selection-<porta>.json`), esse comportamento interno do plugin mantém-se inalterado.

---

## 3. Regras funcionais, migração e coordenação

- **Plugins legados:** registos sem `Scope` (como o `Brics` pré-existente) são carregados explicitamente como `LegacyShared` (`Legado` / `Legado (por migrar)`). Nenhum plugin é promovido silenciosamente para `Global`. A migração para `Global` ou `PerInstance` exige ação explícita (**Migrar âmbito…**), faz backup prévio e executa rollback atómico em caso de falha.
- **Versões e configurações independentes:** instalar o mesmo plugin em A e B com âmbito `PerInstance` mantém diretórios, versões, ficheiros de configuração, políticas de atualização automática, histórico e estado de quarentena independentes. Um erro em A não marca B como falhado.
- **Conflitos e dependências:** `PluginManagerService.EvaluateScopeImpact` e os métodos `ImportFromZipForScopeAsync` / `InstallFromInspectionForScopeAsync` / `MigrateOrChangeScopeAsync` validam conflitos de nome, dependências e indicam quais servidores ativos precisam de reinício antes de aplicar a mudança.
- **Fila de manutenção:** `MaintenanceOperationKind.PluginScopeChange` e `IsInstanceScopedOnly` no `MaintenanceOrchestratorService` permitem bloqueios por instância (`AcquireInstanceMaintenance` / `AcquireInstanceRuntime`) e execução concorrente não sobreposta quando duas operações afetam instâncias distintas.
- **Atualizações automáticas e quarentena:** `PluginAutoUpdateService` regista `Scope`, `TargetInstanceId` e `ScopeLabel` na fila, histórico, quarentena e recuperação (`InitializeAndRecoverAsync`). `ApplyBatchAsync` agrupa por âmbito para que uma atualização `PerInstance(A)` nunca pare nem afete B, e valida via RCON todas as instâncias ativas afetadas.
- **Backups e restauro:** `BackupService` ignora reparse points e `addons/cs2servers-instances`, inclui `instances/<id>/plugins-store/**`, filtra `plugins-metadata.json` em backups `SingleInstance`, refina `affectsShared` no restauro e faz merge/remap de IDs (`@oldId` → `@newId`) em `ImportAsNewInstance`.
- **Interface WPF:**
  - `ExtensionsView`: seletor `ExtInstanceSwitcher` em vista efetiva do servidor (`Todas as instâncias` + cada instância), filtro `ScopeFilterBox` (`Todos os âmbitos`, `Global`, `Por instância`, `Legado (por migrar)`) e pill de âmbito em cada linha.
  - `PluginImportDialog`: cartão **Âmbito de instalação** (`Global` vs `Por instância` com checkboxes e resumo de impacto).
  - `PluginScopeDialog`: modal dedicado para migração de legado ou alteração de âmbito/atribuições com impacto e reinícios necessários.
  - `ExtensionDetailPanel`: exibe badge de âmbito, caminho runtime CS2 e botão **Migrar âmbito…** / **Alterar âmbito…** (oculto para frameworks).
  - `PluginUpdateQueueDialog` e `PluginVersionHistoryDialog`: mostram etiqueta de âmbito na fila, quarentena, histórico e detalhes técnicos.

---

## 4. Ficheiros criados e modificados

### Criados

- `src/CS2Servers.Core/Extensions/DirectoryJunctionHelper.cs`
- `src/CS2Servers.Core/Extensions/InstancePluginRuntimeMaterializer.cs`
- `src/CS2Servers.Desktop/PluginScopeDialog.cs`
- `tests/CS2Servers.Core.Tests/PluginScopeIsolationTests.cs`
- `tests/CS2Servers.Desktop.Tests/PluginScopeUiTests.cs`

### Modificados

- **Core:** `Backups/BackupService.cs`, `Extensions/ExtensionModels.cs`, `Extensions/PluginAutoUpdateService.cs`, `Extensions/PluginConfigService.cs`, `Extensions/PluginManagerService.cs`, `Extensions/PluginUpdateModels.cs`, `Maintenance/MaintenanceCompatibilityMatrix.cs`, `Maintenance/MaintenanceModels.cs`, `Maintenance/MaintenanceOrchestratorService.cs`, `Maintenance/MaintenanceStateMachine.cs`, `Operations/Installation.cs`, `Operations/InstanceLifecycleManager.cs`, `Operations/ServerConfigGenerator.cs`, `Updates/CentralUpdateCoordinatorService.cs`
- **Desktop:** `Controls/ExtensionDetailPanel.xaml`, `Controls/ExtensionDetailPanel.xaml.cs`, `MainWindow.xaml.cs`, `PluginImportDialog.cs`, `PluginUpdateQueueDialog.cs`, `PluginVersionHistoryDialog.cs`, `ViewModels/ExtensionComponentItem.cs`, `Views/ExtensionsView.xaml`, `Views/ExtensionsView.xaml.cs`

---

## 5. Resultados de validação

| Camada | Tipo | Resultado |
| --- | --- | --- |
| Compilação Release (`-warnaserror`) | Real | **`0` erros, `0` avisos** (`4,81 s`) |
| Suíte automatizada completa (`dotnet test --no-build --no-restore --blame-hang-timeout 60s`) | Automatizado / simulado | **`376/376` aprovados** (`Core 213/213`, `Desktop 124/124`, `Worker 26/26`, `Updater 13/13`), incluindo 9 novos testes em `PluginScopeIsolationTests` e 2 testes STA em `PluginScopeUiTests` |
| Validação real com duas instâncias `cs2.exe` simultâneas | **CS2 real + RCON real** | **`ASSERT A: True`, `ASSERT B: True`** (ver detalhe abaixo) |
| Interface publicada no Windows (`artifacts/CS2Servers-v2.2.8-scope-win-x64/CS2Servers.Desktop.exe`) | UIAutomation real em perfil isolado | **Aprovado** (ver detalhe abaixo) |
| Higiene pós-ensaio | Inspeção real de disco e processos | **`cs2servers-instances` ausente, zero `cs2.exe`, `Brics` + `plugins-metadata.json` preservados, Workers `6444`/`7324` intocados** |

### 5.1. Validação real com duas instâncias `cs2.exe` simultâneas

Foram compilados 3 plugins reais `.NET 10` contra a `CounterStrikeSharp.API.dll` (`v1.0.381`) do laboratório (`0` avisos, `0` erros): `LabGlobalScope` (`Global`), `LabOnlyA` (`PerInstance` em `lab-scope-a`) e `LabOnlyB` (`PerInstance` em `lab-scope-b`). O plugin pré-existente `Brics` foi detetado como `Scope=LegacyShared | Label=Legado (por migrar)`.

- **`lab-scope-a`** (`PID 33592`, porta `27115`, `de_mirage`):
  - Argumento injetado: `+css_basepath /addons/cs2servers-instances/lab-scope-a/counterstrikesharp`
  - Plugins materializados em disco: `Brics, LabGlobalScope, LabOnlyA`
  - RCON `css_plugins list`:
    - `[#1:LOADED]: "Brics" (2.4.8)`
    - `[#2:LOADED]: "LabGlobalScope" (1.0.0)`
    - `[#3:LOADED]: "LabOnlyA" (1.0.0)`
  - `ASSERT A (Global+OnlyA, NO OnlyB): True`

- **`lab-scope-b`** (`PID 34228`, porta `27125`, `de_dust2`):
  - Argumento injetado: `+css_basepath /addons/cs2servers-instances/lab-scope-b/counterstrikesharp`
  - Plugins materializados em disco: `Brics, LabGlobalScope, LabOnlyB`
  - RCON `css_plugins list`:
    - `[#1:LOADED]: "Brics" (2.4.8)`
    - `[#2:LOADED]: "LabGlobalScope" (1.0.0)`
    - `[#3:LOADED]: "LabOnlyB" (1.0.0)`
  - `ASSERT B (Global+OnlyB, NO OnlyA): True`

> **Nota transparente sobre o runner temporário:** após ambas as asserções RCON passarem, a leitura de verificação do ficheiro `addons\cs2servers-instances\lab-scope-a\counterstrikesharp\logs\log-all20261227.txt` via `File.ReadAllLinesAsync` (sem `FileShare.ReadWrite`) lançou `IOException` porque o `cs2.exe` ainda mantinha o log aberto. O bloco `finally` executou integralmente a limpeza (`Cleanup complete. Lab Brics preserved.`). A inspeção posterior confirmou zero `cs2.exe` ativos, ausência de `addons\cs2servers-instances`, ausência dos plugins/instâncias de teste e preservação integral de `Brics` e `plugins-metadata.json`.

### 5.2. Validação da interface publicada no Windows

Executada em perfil totalmente isolado (`CS2SERVERS_V2_DATA_DIR=%TEMP%\cs2v2-scope-ui-ec0772f7`, `CS2SERVERS_V2_DISABLE_WORKER=1`, `installation-path.txt` a apontar em leitura para o laboratório):

- `ExtInstanceSwitcher`: presente;
- `ScopeFilterBox`: presente com `Todos os âmbitos | Global | Por instância | Legado (por migrar)`;
- `ComponentsList`:
  - `CounterStrikeSharp | Framework | v1.0.381 | Atualizado | Em dia` (sem badge de âmbito);
  - `Metamod:Source | Framework | 2.0.0.1494 | Atualizado | Em dia` (sem badge de âmbito);
  - `Brics | Plugin | Legado | v2.4.8 | Atualizado | Em dia` (badge explícito `Legado`);
- Painel de detalhes de `Brics`: `Âmbito: Legado · base partilhada (por migrar)`, `Runtime CS2: /addons/counterstrikesharp/plugins/Brics`, botão **`Migrar âmbito…`** (`ExtDetailManageScopeBtn`) visível;
- Painel de detalhes de `Metamod:Source` e `CounterStrikeSharp`: `ExtDetailManageScopeBtn` ausente/oculto;
- Perfil temporário removido no fim e Workers do utilizador (`6444`, `7324`) intactos.

---

## 6. Artefactos publicados (`artifacts/CS2Servers-v2.2.8-scope-win-x64/`)

`0` ficheiros `.pdb` presentes na pasta. As releases anteriores (`artifacts/releases/v2.0.0`–`v2.2.8`) permaneceram intactas.

| Executável | Versão | Tamanho (bytes) | SHA-256 |
| --- | --- | ---: | --- |
| `CS2Servers.Desktop.exe` | `2.2.8.0` | `134 962 876` | `d1cdc89491f5865be46272cca527a1bb1bc542688a74463925daef4d2609fedc` |
| `CS2Servers.Worker.exe` | `2.2.8.0` | `77 728 438` | `a842a2d696b703ed6f6b16a2314db7c72980eca40539310209ada5f950b22010` |
| `CS2Servers.Updater.exe` | `2.2.8.0` | `75 439 815` | `09fe23cad21c05dad854731e292118bccc4e888451a76c47090873cda8f012e8` |
