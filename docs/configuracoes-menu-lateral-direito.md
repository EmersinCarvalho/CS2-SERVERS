# Reformulação da página Configurações — Menu lateral direito recolhível

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Entrega v2.2.5](entrega-v2.2.5.md)

## Objetivo

Reorganizar a página **Configurações** mantendo o menu principal da aplicação à esquerda e substituindo os antigos 11 separadores numerados no topo por uma **barra lateral direita recolhível** (`☰`), com área central dedicada à pesquisa, ao título dinâmico e ao conteúdo da secção selecionada. O painel global direito (CPU/RAM/atualizações/atividade) fica oculto nesta vista (`PanelViewModel.HideGlobalRightPanel`).

> **Nota de versão:** estas alterações foram inicialmente validadas sobre `2.2.5.0` e encontram-se oficialmente publicadas na versão **`2.2.6` (`2.2.6.0`)** — ver [Entrega `v2.2.6`](entrega-v2.2.6.md) e [Notas de lançamento `v2.2.6`](release/v2.2.6.md).

## Mapeamento antigo → novo

| Antigos separadores numerados (topo) | Nova secção (barra lateral direita) | `AutomationId` | Conteúdo principal |
| --- | --- | --- | --- |
| `1. Geral` | **Geral** | `SettingsNavGeneral` | Perfil V2, catálogo JSON externo, modo demonstração, Base CS2, diretórios DPAPI e identidade / Sobre. |
| `3. Perfis` | **Perfis de operação** | `SettingsNavProfiles` | Três cartões selecionáveis (**Manual**, **Semiautomático**, **Automático**), pré-visualização antes de guardar, pausa/retoma e regras por instância. |
| `2. Arranque` | **Arranque e Worker** | `SettingsNavStartup` | Estado do Worker, ações de arranque/paragem, preferência HKCU Run, preferências persistentes e botão **Detalhes técnicos**. |
| `4. Atualizações` + atualizador | **Atualizações** | `SettingsNavUpdates` | Atualizador seguro do próprio gestor (`ManagerUpdateView`) e matriz central dos 8 componentes. |
| `5. Manutenção` | **Manutenção** | `SettingsNavMaintenance` | Janela horária global, dias permitidos, fuso horário, adiamento máximo, avisos RCON e política de jogadores. |
| `6. Backups` | **Backups** | `SettingsNavBackups` | Armazenamento, retenção, importação de cópias JSON e recuperação de perfis V2. |
| `7. Alertas` | **Alertas** | `SettingsNavAlerts` | Retenção de notificações, contador no cabeçalho e alertas externos Discord Webhook (DPAPI). |
| `8. Segurança` | **Segurança** | `SettingsNavSecurity` | Proteção DPAPI `CurrentUser`, HTTPS/anti-SSRF, anti-path traversal e integridade SHA-256. |
| `10. Interface` | **Interface** | `SettingsNavInterface` | Alternância dos painéis laterais e reposição do layout predefinido. |
| `9. Avançado` / `11. Diagnóstico` | **Diagnóstico** | `SettingsNavDiagnostics` | Detalhes técnicos do Worker (versão, PID, conta Windows, tempo ativo, CPU/RAM, latência IPC, serviços internos) e relatório central sanitizado. |

## Decisões de interface e arquitetura

- **Barra lateral direita recolhível (`☰`)**: aberta (`220 DIP`), apresenta ícones e nomes; recolhida (`54 DIP`), apresenta ícones com `ToolTip`, `IsTabStop="True"` e `AutomationProperties.Name` (`10/10` acessíveis), mantendo o destaque da secção ativa e preservando a seleção ao recolher/expandir.
- **Colapso responsivo automático**: em larguras reduzidas (`< 860 DIP`, incluindo `800×600` e `1366×768` a `150%`), a barra direita inicia recolhida automaticamente sem sobrepor a sidebar esquerda.
- **Pesquisa real no topo da área central**: `SettingsSearchCatalog` indexa as 10 secções e 21 opções reais (normalização insensível a acentos e maiúsculas); clicar num resultado abre diretamente a secção correspondente. Atalhos `Ctrl+F` (focar pesquisa) e `Escape` (limpar) ligados na janela.
- **Perfis de operação**: três cartões selecionáveis (**Manual**, **Semiautomático**, **Automático**) seguidos das regras reais de agendamento, pausa/retoma, pré-visualização e configuração por instância (sem interruptores fictícios).
- **Separação Arranque vs Diagnóstico**: `AutonomousModeView` recebeu `DisplayMode` (`All`, `StartupOnly`, `TechnicalDiagnosticsOnly`). A vista **Arranque e Worker** mostra apenas estado operacional e preferências de arranque; o botão **Detalhes técnicos** navega para **Diagnóstico**, que reúne PID, IPC, métricas, estado dos serviços internos e `DiagnosticsView`.
- **Barra contextual de alterações por guardar**: `SettingsUnsavedBar` (**Guardar alterações** / **Descartar**) surge apenas quando existem alterações pendentes em `AutonomousModeView`, `ManagerUpdateView` ou `SettingsGovernanceView`. O rascunho mantém-se ao mudar de secção. Sair de **Configurações** ou fechar a janela com rascunho pede confirmação (`ConfirmLeaveSettingsIfDirty`).

## Ficheiros criados e modificados

- **Criado:** `src/CS2Servers.Desktop/Navigation/SettingsSectionCatalog.cs`
- **Criado:** `tests/CS2Servers.Desktop.Tests/SettingsRightMenuRedesignTests.cs`
- **Modificados:**
  - `src/CS2Servers.Desktop/ViewModels/PanelViewModel.cs`
  - `src/CS2Servers.Desktop/MainWindow.xaml` e `src/CS2Servers.Desktop/MainWindow.xaml.cs`
  - `src/CS2Servers.Desktop/ProfileActions.cs`
  - `src/CS2Servers.Desktop/Views/AutonomousModeView.xaml` e `.xaml.cs`
  - `src/CS2Servers.Desktop/Views/ManagerUpdateView.xaml.cs`
  - `src/CS2Servers.Desktop/Views/SettingsGovernanceView.xaml` e `.xaml.cs`
  - `src/CS2Servers.Desktop/Views/DiagnosticsView.xaml` e `.xaml.cs`

## Problemas reais detetados e corrigidos durante a inspeção visual

1. **Cartão de serviços invisível em Diagnóstico (`AutonomousModeView.xaml.cs`)**: no modo `TechnicalDiagnosticsOnly`, `ServicesHealthCard` era colocado na coluna `0` mas `PrefsCol.Width` ficava em `0` (e `HealthCol.Width` em `1*`), ocultando o cartão e provocando um grande espaço vertical vazio. Corrigido para `PrefsCol.Width = 1*` e `HealthCol.Width = 0` (com asserção de regressão em `SettingsRightMenuRedesignTests`).
2. **Sincronização inicial em modo offline/local (`MainWindow.xaml.cs` e `ProfileActions.cs`)**: `SyncGovernanceControlsFromPanel()` não era invocado ao abrir **Configurações** sem o Worker conectado, deixando o seletor de perfil vazio, o cartão ativo sem destaque e sem snapshot base para a barra de alterações. Passou a ser chamado em `NavigateToSettings` e ao selecionar secções de governação em `SelectSettingsSection`.
3. **Alinhamento assimétrico dos cartões em `800×600` (`SettingsGovernanceView.xaml.cs`)**: ao empilhar `ProfileCardsGrid` numa coluna, as margens horizontais originais (`0,0,6,0` / `3,0,3,0` / `6,0,0,0`) desalinhavam os cartões. Normalizado em `ApplyResponsiveLayout` para margens uniformes (`0,0,0,8` / `0,0,0,8` / `0`) quando empilhado (com asserção de regressão).
4. **Texto bruto no `ComboBox` Jogadores (`SettingsGovernanceView.xaml.cs` e `.xaml`)**: o `ComboBox` exibia `PlayersPolicyOptionItem { Key = Global, Label = Usar global }` e tinha `Height="26"` rígido. Adicionado `override ToString() => Label` e alterado para `MinHeight="28" Padding="8,4"` (e `MinHeight="28" Padding="6,3"` nos campos de janela horária).
5. **Truncamento do título em Diagnóstico (`DiagnosticsView.xaml`)**: `Central de Diagnósticos (Sanitizada)` truncava para `Central de Diagn...` devido aos 4 botões à direita. Movidos os botões para um `WrapPanel` logo abaixo do cabeçalho.

## Capturas reais

![Configurações com menu lateral direito aberto](assets/configuracoes-menu-aberto.png)

![Configurações com menu lateral direito recolhido](assets/configuracoes-menu-recolhido.png)

> **Nota sobre captura de ecrã nesta sessão Windows:** `CopyFromScreen` e `PrintWindow` devolveram fotogramas inteiramente brancos (`AvgLum=255`) sob renderização WPF por hardware neste ambiente de sessão (reproduzido inclusive numa janela WPF vazia `#0B1018` sem código da aplicação). O modo de produção **não** foi alterado. As capturas PNG acima foram renderizadas fielmente a partir dos controlos WPF reais (`MainWindow`) usando um utilitário isolado em modo `RenderMode.SoftwareOnly` com `RenderTargetBitmap`.

## Validação executada

### Compilação, testes e publicação

```powershell
$env:DOTNET_ROOT = 'C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\ThirdParty\DotNet\10.0\win-x64'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
dotnet build CS2Servers.sln -c Release -warnaserror -p:Version=2.2.5 -p:AssemblyVersion=2.2.5.0 -p:FileVersion=2.2.5.0 -p:InformationalVersion=2.2.5 -p:PathMap="$root=."
dotnet test CS2Servers.sln -c Release --no-build
dotnet publish src\CS2Servers.Desktop\CS2Servers.Desktop.csproj -c Release -r win-x64 --self-contained true -warnaserror -p:UiPreview=false -p:PublishSingleFile=true -p:Version=2.2.5 -p:AssemblyVersion=2.2.5.0 -p:FileVersion=2.2.5.0 -p:InformationalVersion=2.2.5 -p:DebugType=none -p:DebugSymbols=false -p:PathMap="$root=." -o artifacts\CS2Servers-v2.2.5-win-x64
```

- `dotnet build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros** (`11,50 s`).
- `CS2Servers.Core.Tests`: **`202/202` aprovados** (`18 s`).
- `CS2Servers.Desktop.Tests`: **`103/103` aprovados** (`4 s`, incluindo `SettingsRightMenuRedesignTests`).
- `CS2Servers.Worker.Tests`: **`22/22` aprovados** (`7 s`).
- `CS2Servers.Updater.Tests`: **`13/13` aprovados** (`3 s`).
- **Total:** **`340/340` testes aprovados**, `0` falhas, `0` ignorados.

### Verificações funcionais e multi-DPI

- **UIAutomation ao vivo (`CS2Servers.Desktop.exe`):** alternância aberto/recolhido com preservação da secção ativa (`Perfis de operação`), navegação via **Detalhes técnicos** → **Diagnóstico**, barra de alterações ao editar/descartar (`30 → 45 → 30`), sem sobreposição em `800×600`, `crash.log` ausente.
- **Renderização e interação (`SettingsShot`, perfil temporário isolado):**
  - `1366×768@100%`: barra direita aberta `220,0` DIP, recolhida `54,0` DIP, `COLLAPSED_A11Y=10/10` (`ToolTip`, `IsTabStop`, `AutomationProperties.Name`).
  - `AFTER_TECH_BTN='Diagnóstico'`; `SEARCH_WEBHOOK_COUNT=1` → clique abriu `'Alertas'`.
  - `DIRTY_BAR_VISIBLE=True` (`ORIG=30`), `DIRTY_BAR_STILL_VISIBLE_OTHER_SEC=True`, `DRAFT_PRESERVED=45`, `AFTER_DISCARD=30 | BAR_HIDDEN=True`.
  - Matriz responsiva/DPI (sem sobreposição entre sidebars):
    - `1366×768@100%` (`1366×768`): `rightW=220,0`, `leftRight=228,0`, `rightLeft=1112,0`, `noOverlap=True`
    - `1366×768@125%` (`1093×614`): `rightW=220,0`, `leftRight=228,0`, `rightLeft=845,0`, `noOverlap=True`
    - `1366×768@150%` (`911×560` min height): `rightW=54,0`, `leftRight=64,0`, `rightLeft=829,0`, `noOverlap=True`
    - `800×600@100%` (`800×600`): `rightW=54,0`, `leftRight=64,0`, `rightLeft=718,0`, `noOverlap=True`
    - `800×600@125%` (`760×560` min size): `rightW=54,0`, `leftRight=64,0`, `rightLeft=678,0`, `noOverlap=True`
    - `800×600@150%` (`760×560` min size): `rightW=54,0`, `leftRight=64,0`, `rightLeft=678,0`, `noOverlap=True`
- **Inspeção visual final das 4 capturas PNG:** `Usar global` exibido corretamente sem corte, `Central de Diagnósticos (Sanitizada)` completo sem truncamento, `Estado dos serviços internos` visível em Diagnóstico e cartões empilhados alinhados em `800×600`.

## Executável atualizado

| Ficheiro | Tamanho | `FileVersion` | SHA-256 |
| --- | --- | --- | --- |
| `artifacts\CS2Servers-v2.2.5-win-x64\CS2Servers.Desktop.exe` | `134 844 092` bytes | `2.2.5.0` | `66b13cf97454375dbf252c75c3a06bfdc95147efa34da5398f02732b65377ad8` |
| `artifacts\CS2Servers-v2.2.5-win-x64\CS2Servers.Worker.exe` | `77 666 998` bytes | `2.2.5.0` | `818f535216aac4bea63d5553937693eeb7e9fd6ee16012776b90484daa30e03b` |
| `artifacts\CS2Servers-v2.2.5-win-x64\CS2Servers.Updater.exe` | `75 378 375` bytes | `2.2.5.0` | `1a0902b0a99e49eafa79d8ddf35e78971e740060b2924b801a68328d777ea02f` |

`PDB_COUNT=0`. O instalador `artifacts\releases\v2.2.5\CS2Servers-v2.2.5-win-x64-setup.exe` permanece intacto (versão `2.2.5` sem incremento).
