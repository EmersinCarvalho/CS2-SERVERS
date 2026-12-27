# Refinamento visual — Configurações → Geral

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Menu lateral direito](configuracoes-menu-lateral-direito.md) · [DPI e janela inicial](janela-startup-dpi-multimonitor.md)

## Objetivo

Refinar visualmente a secção **Configurações → Geral** conforme a maquete aprovada, preservando a arquitetura existente, o menu lateral direito recolhível (`☰`), a renderização nativa por hardware WPF (sem `SoftwareOnly` em produção) e os artefactos publicados em `artifacts/releases/v2.2.7/` (SHA-256 intacto: `065d8b5b678275f81bd30dd5be39a92c7ce4a4324ff8c78a1ed2d3537c6f9959`).

## Alterações implementadas

### 1. Grelha 2 colunas + cartão horizontal em largura total
- **`SettingsGeneralPanel`:** agrupa a secção **Geral** mantendo a barra lateral direita recolhível inalterada.
- **`SettingsCardsGrid` (`Columns="2"` em `centralWidth ≥ 760`, `1` em larguras menores):** contém exclusivamente os dois cartões principais (**Perfil e catálogo** e **Base CS2, SteamCMD e diretórios**). Ambos usam `<Grid>` de 3 linhas (`Auto` / `*` / `Auto`) garantindo altura uniforme e alinhamento das ações na base. Margens simétricas (`0,0,6,0` / `6,0,0,0` em 2 colunas; `0,0,0,12` / `0` em 1 coluna).
- **`SettingsCardAboutInfo` (largura total, fora de `SettingsCardsGrid`):**
  - Texto curto e direto (`Identidade da aplicação`, `AppVersionDisplayText` = `CS2 Servers V2 · v2.2.7 (Windows x64)` e resumo `DPAPI CurrentUser` / `.NET 10`).
  - Botões **Sobre a aplicação** e **Assistente inicial** alinhados à direita (`Dock.Right`, passando para `Dock.Bottom` em larguras `< 600 DIP`).
  - Faixa inferior de chips/badges compactos com estado real: **`v2.2.7`**, **`Windows x64`**, **`.NET 10 LTS`**, **`DPAPI CurrentUser`** e **`Worker IPC Ativo` / `Worker IPC Offline` / `Modo local (sem Worker)`** (`SettingsWorkerIpcChip`, sem telemetria fictícia).

### 2. Caminhos monoespaçados, ações rápidas e badges
- **Caminhos em `Consolas` com `TextTrimming="CharacterEllipsis"` e `ToolTip` completo:**
  - `Origem atual` (`Origin`): botões inline **Copiar** (`SettingsCopySourceBtn`) e **Abrir pasta** (`SettingsOpenSourceFolderBtn`, desativado quando não é um caminho absoluto válido).
  - `Base CS2 configurada`: botões inline **Copiar** (`SettingsCopyBaseBtn`) e **Abrir pasta** (`SettingsOpenBaseFolderBtn`, validado por `CanOpenCs2BaseFolder`).
  - `Diretório de perfis e credenciais DPAPI` (`SettingsProfileDirText`): botões inline **Copiar** (`SettingsCopyProfileDirBtn`) e **Abrir pasta** (`SettingsOpenProfileDirBtn`).
- **Segurança ao abrir pastas (`MainWindow.TryResolveSafeDirectoryToOpen`):** rejeita caminhos vazios, texto de demonstração, caminhos relativos, UNC (`\\...`), inexistentes ou com reparse points em ancestrais; aceita o diretório pai de ficheiro existente apenas quando `allowParentOfFile = true` (para `instances.json` / catálogos JSON).
- **Badges de estado reais:**
  - **Origem atual (`SettingsAccessModeBadge`):** **`Editável`** (turquesa) em perfil V2 editável, **`Demonstração`** (aviso) em modo demo, **`Só de leitura`** em catálogo externo.
  - **Base CS2 (`SettingsCs2BaseStatusBadge` / `SettingsCs2BaseBuildBadge`):** exibe **`Base verificada`** + badge **`Build <id>`** apenas quando `inspection.IsBaseVerified` é verdadeiro e `BuildId` está presente (ex.: `Build 27459479`). Exibe **`Caminho protegido`** para caminhos V1 bloqueados e oculta o badge de build quando não verificada.
- **Estado ativo nos botões de modo:** **Perfil V2** (`SettingsOpenProfileBtn`) apresenta ícone de check (`&#xE73E;`) e destaque turquesa quando `IsProfileModeActive == true`, diferenciando-se claramente de **Abrir catálogo** e **Usar demonstração**.

### 3. Atalho `Ctrl+F` e limpeza da sidebar esquerda
- **Caixa de pesquisa de Configurações:** exibe o chip discreto **`Ctrl+F`** (`SettingsSearchShortcutBadge`) alinhado à direita enquanto a pesquisa está vazia, ocultando-se automaticamente ao escrever (dando lugar ao botão limpar).
- **Rodapé da sidebar esquerda:** adicionado `ToolTipService.IsEnabled="{Binding IsSidebarCollapsed}"` aos **10 botões** de navegação (`NavSettingsBtn`, `OpenAboutBtn`, `NavDashboardBtn`, `NavServersBtn`, `NavBaseCs2Btn`, `OpenMapsBtn`, `OpenExtensionsBtn`, `OpenAutomationsBtn`, `OpenBackupsBtn`, `OpenHistoryBtn`) e `Background="{StaticResource BgSidebar}"` + `ClipToBounds="True"` no rodapé e no `ScrollViewer` superior, evitando tooltip/rótulo duplicado `"Configurações"` sobreposto ao rodapé com a sidebar aberta, mantendo tooltips quando recolhida.

## Ficheiros criados e modificados

- **Criado:** `tests/CS2Servers.Desktop.Tests/SettingsGeneralRedesignTests.cs` (`3` testes cobrindo badges/chip Worker IPC, validação de segurança `TryResolveSafeDirectoryToOpen`, estrutura 2 colunas + cartão horizontal, visibilidade de `Ctrl+F`, bindings dos 10 tooltips da sidebar e matriz responsiva `800×600`–`1440p`).
- **Modificados:**
  - `src/CS2Servers.Desktop/ViewModels/PanelViewModel.cs`
  - `src/CS2Servers.Desktop/ProfileActions.cs`
  - `src/CS2Servers.Desktop/MainWindow.xaml`
  - `src/CS2Servers.Desktop/MainWindow.xaml.cs`

## Compilação e testes

- `dotnet build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros** (`6,25 s`).
- **`365/365` testes aprovados**, `0` falhas, `0` ignorados:
  - `CS2Servers.Core.Tests`: **`204/204`** (`18 s`)
  - `CS2Servers.Desktop.Tests`: **`122/122`** (`3 s`, incluindo `SettingsGeneralRedesignTests`)
  - `CS2Servers.Worker.Tests`: **`26/26`** (`8 s`)
  - `CS2Servers.Updater.Tests`: **`13/13`** (`3 s`)
- Integridade preservada: `artifacts\releases\v2.2.7\CS2Servers-v2.2.7-win-x64-setup.exe` SHA-256 = `065d8b5b678275f81bd30dd5be39a92c7ce4a4324ff8c78a1ed2d3537c6f9959`.

## Como validar em ambiente isolado (`CS2SERVERS_V2_DATA_DIR`)

Sem alterar processos ou dados reais:

```powershell
$env:CS2SERVERS_V2_DATA_DIR = Join-Path $env:TEMP 'cs2v2-geral-check'
dotnet run --project src\CS2Servers.Desktop\CS2Servers.Desktop.csproj -c Release
```

1. Abrir **Configurações → Geral**:
   - Confirmar os dois cartões superiores lado a lado com mesma altura e botões alinhados na base em `1366×768`, `1080p`, `1440p` e `4K`, e empilhados simetricamente em `800×600`.
   - Confirmar o cartão horizontal **Identidade da aplicação** abaixo com botões à direita e os 5 chips na base (com estado real do Worker).
   - Confirmar **`Ctrl+F`** dentro da pesquisa (oculta ao escrever e regressa ao limpar).
   - Passar o rato sobre **Configurações** no rodapé da sidebar esquerda aberta (sem tooltip duplicado) e recolhida (tooltip visível).
2. Testar os botões inline **Copiar** e **Abrir pasta** nos três caminhos (`Origem atual`, `Base CS2 configurada`, `Diretório DPAPI`) e alternar entre **Perfil V2**, **Abrir catálogo** e **Usar demonstração** observando o destaque turquesa + ícone de check em **Perfil V2**.
3. Em escalas **`100%`**, **`125%`** e **`150%`**, confirmar truncagem com reticências e `ToolTip` com o caminho completo, sem cortes nos botões ou chips.
