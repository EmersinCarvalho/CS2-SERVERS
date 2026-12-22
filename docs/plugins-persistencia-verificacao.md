# Persistência do Resultado de Verificação — “Plugins e Extensões”

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Reformulação da lista](plugins-extensoes-reformulacao-lista.md)

## Causa raiz encontrada

1. **Frameworks (`Metamod:Source`, `CounterStrikeSharp`, `CS2Fixes`):**
   - `ExtensionsView` mantinha `latestReleases` apenas num campo privado em memória (`Dictionary<FrameworkKind, FrameworkReleaseInfo>`).
   - Ao sair da página **Plugins e Extensões**, `MainWindow.ReleaseModuleSection(NavSection.Extensions)` destruía e libertava a vista (`Dispose()`), descartando `latestReleases`.
   - Ao regressar, uma nova `ExtensionsView` arrancava com `latestReleases` vazio, fazendo `InspectAsync` devolver `AvailableVersion = null` e a interface voltar a **`Não verificado`**.
   - `FrameworkManagerService` persistia apenas os frameworks instalados (`extensions-state.json`), sem guardar o resultado, a data/hora, a identidade da base ou eventuais falhas de verificação.
   - `ExtensionComponentItem` mostrava o texto fixo `"Verificado nesta sessão"` em vez da data/hora real.

2. **Plugins (`PluginManagerService` / `plugins-metadata.json`):**
   - Verificações bem-sucedidas já eram gravadas em `plugins-metadata.json`, mas sem registar `CheckedBaseRoot` nem `CheckedInstalledVersion` (permitindo reutilizar resultados antigos após mudança de base ou versão).
   - Falhas de verificação lançavam exceção antes de atualizar o registo persistido, deixando um **`Atualizado`** antigo visível como se fosse atual.

## Solução e regra de validade do resultado

### Modelos (`ExtensionModels.cs`)
- Novo enum `ExtensionCheckOutcome` (`NotChecked`, `UpToDate`, `UpdateAvailable`, `Failed`).
- Novo registo `FrameworkVerificationRecord` com `Kind`, `BaseRoot`, `WasInstalled`, `InstalledVersionAtCheck`, `AvailableVersion`, `AvailablePluginApi`, `Outcome`, `CheckedAtUtc`, `ErrorMessage` e `ReleaseInfo`.
- Campos opcionais em `FrameworkStatus` (`LastCheckedAtUtc`, `CheckOutcome`, `CheckErrorMessage`) e `InstalledPluginInfo` (`CheckOutcome`, `CheckErrorMessage`).

### Persistência e invalidação (`FrameworkManagerService` e `PluginManagerService`)
- **Frameworks:** persistidos atomicamente em `<BaseRoot>\extensions-verification-state.json` (incluído na lista segura `RecognizedV2RootEntries` de `BasePathSafetyValidator`).
- **Plugins:** `StoredPluginMetadata` em `<BaseRoot>\plugins-metadata.json` passa a incluir `CheckedBaseRoot`, `CheckedInstalledVersion`, `CheckOutcome` e `CheckErrorMessage`.
- **Regra de validade:** um resultado persistido só é reutilizado quando:
  - o `BaseRoot` normalizado coincide com a base CS2 atual (sem fuga entre bases);
  - o estado de instalação (`WasInstalled == IsInstalled`) coincide;
  - se instalado, a versão instalada coincide com `InstalledVersionAtCheck` / `CheckedInstalledVersion`.
- **Invalidação explícita:** executada em `InstallOrUpdateAsync`, `UninstallAsync`, `RestoreSnapshotAsync`, `RepairGameInfoAsync` (Metamod), alteração de `IncludePrereleases` e restauro de versão anterior. Em `RollbackMetadataAsync`, `CheckedInstalledVersion` é atualizado para a versão restaurada preservando o mapeamento de quarentena.
- **Falhas nunca reaproveitam “Atualizado” antigo:** `CheckAndPersistReleasesAsync` consulta cada framework individualmente e `CheckPluginUpdateAsync` persiste `ExtensionCheckOutcome.Failed`, `AvailableVersion/LatestAvailableVersion = null`, `CheckedAtUtc` e `ErrorMessage`, sobrescrevendo imediatamente qualquer `UpToDate` anterior.
- **Sem pedidos HTTP ao navegar:** `ExtensionsView.RefreshAllAsync()` passa `available: null` para `InspectAsync(...)`, reutilizando diretamente o estado persistido e validado sem repetir consultas ao GitHub ao entrar na página.

### Coerência visual (faixa, lista e painel de detalhes)
- `ExtensionComponentItem` mapeia `CheckOutcome == Failed` para **`Falha na verificação`** (com data/hora seguida de `(falhou)` e ação principal **`Verificar`**) e apresenta a data/hora real de `LastCheckedAtUtc` / `LastCheckedUtc` no painel de detalhes e no tooltip da faixa superior.
- `ExtensionsView` atualiza faixa (`FrameworkStripMetamodBtn`, `FrameworkStripCssBtn`), lista (`ComponentsList`) e painel de detalhes (`InlineDetailPanel`) em conjunto após cada verificação/atualização.

## Ficheiros alterados

- [`src/CS2Servers.Core/Extensions/ExtensionModels.cs`](../src/CS2Servers.Core/Extensions/ExtensionModels.cs)
- [`src/CS2Servers.Core/Operations/BasePathSafetyValidator.cs`](../src/CS2Servers.Core/Operations/BasePathSafetyValidator.cs)
- [`src/CS2Servers.Core/Extensions/FrameworkManagerService.cs`](../src/CS2Servers.Core/Extensions/FrameworkManagerService.cs)
- [`src/CS2Servers.Core/Extensions/PluginManagerService.cs`](../src/CS2Servers.Core/Extensions/PluginManagerService.cs)
- [`src/CS2Servers.Desktop/ViewModels/ExtensionComponentItem.cs`](../src/CS2Servers.Desktop/ViewModels/ExtensionComponentItem.cs)
- [`src/CS2Servers.Desktop/Views/ExtensionsView.xaml.cs`](../src/CS2Servers.Desktop/Views/ExtensionsView.xaml.cs)
- [`tests/CS2Servers.Core.Tests/ExtensionVerificationPersistenceTests.cs`](../tests/CS2Servers.Core.Tests/ExtensionVerificationPersistenceTests.cs)
- [`tests/CS2Servers.Desktop.Tests/ExtensionsVerificationPersistenceUiTests.cs`](../tests/CS2Servers.Desktop.Tests/ExtensionsVerificationPersistenceUiTests.cs)

## Testes e resultados

- **Compilação Release (`-warnaserror`):** `0` avisos, `0` erros.
- **Testes automatizados:**
  - `CS2Servers.Core.Tests`: **`199/199` aprovados** (inclui `ExtensionVerificationPersistenceTests` e `Stage162AutoUpdateTests` após correção em `RollbackMetadataAsync`).
  - `CS2Servers.Desktop.Tests`: **`91/91` aprovados** (inclui `ExtensionsVerificationPersistenceUiTests` cobrindo verificar → sair/destruir vista → voltar com `0` pedidos HTTP extra → reinício simulado → troca de base → falha sobrescrevendo `Atualizado` nos 3 locais).
- **Verificação real na interface Windows (executável publicado `artifacts\CS2Servers-v2.2.4-win-x64\CS2Servers.Desktop.exe`, perfil e base descartáveis via UIAutomation):**
  - `1_FIRST_OPEN`: `Metamod:Source` e `CounterStrikeSharp` como **`Atualizado`** (`ATUALIZADO_NODES=5`, `NAO_VERIFICADO_NODES=0`, `TIMESTAMP_NODES=1`).
  - `2_AFTER_LEAVE_AND_RETURN` (navegar para Dashboard destruindo `ExtensionsView` e regressar): **`Atualizado`** preservado nos 3 locais (`ATUALIZADO_NODES=5`, `NAO_VERIFICADO_NODES=0`, `TIMESTAMP_NODES=1`).
  - `3_AFTER_APP_RESTART` (fechar processo e reabrir com o mesmo perfil/base): **`Atualizado`** preservado nos 3 locais (`ATUALIZADO_NODES=5`, `NAO_VERIFICADO_NODES=0`, `TIMESTAMP_NODES=1`).
  - `CRASH_LOG_EXISTS=False`, `TMP_REMOVED=True`.

## Executável entregue

- `artifacts\CS2Servers-v2.2.4-win-x64\CS2Servers.Desktop.exe` (`2.2.4.0`, `134 789 820` bytes, SHA-256 `47cd9ee570f747f18b85af383554f519a1320550cca7c14cc5e4eeca415dd2cb`, `0` PDBs).
- `CS2Servers.Worker.exe`: `2.2.4.0` (`77 649 590` bytes, SHA-256 `9db24da4b4c0a7f8970e47bf7cc6c0ac8258ef8dad862f0b947687613c062183`).
- `CS2Servers.Updater.exe`: `2.2.4.0` (`75 365 063` bytes, SHA-256 `086e83082234f30524141cdb3dfd2ff617c373a7f0a4293b837d678ebc4aa4e8`).

O resultado **persiste tanto ao navegar entre páginas como após fechar e reabrir a aplicação**, desde que a base CS2, o estado de instalação e a versão instalada se mantenham inalterados.
