# Reformulação Visual — Página “Base CS2 e SteamCMD” (`v2.2.4`)

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Etapa 05 — Base CS2 e SteamCMD](etapa-05-base-cs2.md)

## Resumo

A página **Base CS2 e SteamCMD** (`Cs2BaseView`) foi reformulada em WPF nativo mantendo integralmente as operações existentes (`Installation`, `BasePathSafetyValidator`, `FrameworkManagerService` e `InstallationPathStore`), sem inventar percentagens, etapas ou diagnósticos além do que o serviço realmente fornece.

## Organização da página

| Aspeto | Antes | Depois |
| --- | --- | --- |
| Largura útil | Partilhava espaço com o painel global direito (`CPU`, `RAM`, `Atualizações`, `Atividade recente`) | **Largura total** (`HideGlobalRightPanel = IsExtensionsActive || IsCs2BaseActive`); botão `ToggleRightPanelBtn` oculto nesta vista |
| Cabeçalho | Título no `TopHeaderBar` + vários cartões KPI soltos | **Cabeçalho único** (`Base CS2 e SteamCMD`) seguido imediatamente pela área principal de estado e próxima ação |
| Ação principal e operação em curso | Botão sempre com rótulo genérico + consola e barra sempre visíveis | Ação contextual (`Instalar base CS2`, `Retomar instalação`, `Atualizar / verificar base`, `Tentar novamente`, `Consultar falha`). Durante operação ativa, destaque visual (`ActiveOperationPanel`) com fase atual, legenda explícita (`Transferência: X% (progresso da fase reportado pelo SteamCMD)`) e botão **Cancelar** |
| Etapas | Sem barra de etapas | `Preparar SteamCMD` → `Transferir base` → `Verificar ficheiros` → `Pronto` derivadas exclusivamente do estado real da operação e da inspeção |
| Caminho e armazenamento | Secção larga + 4 KPIs grandes | Dois cartões compactos lado a lado (empilhados `< 760 px`): **Caminho da base V2** (com `Escolher pasta`, `Copiar caminho`, `Abrir pasta`, aviso de bloqueio durante operação ativa e banner de segurança V1/propriedade incerta) e **Armazenamento** (tamanho da base, espaço livre vs mínimo exigido e build AppID 730) |
| Detalhes da verificação | Misturados com os controlos dos frameworks | **Detalhes da verificação** com `Marca raiz V2`, `SteamCMD`, `Executável CS2` e `Manifesto AppID 730` (`A aguardar` enquanto não concluída; `Confirmado` apenas quando `IsBaseVerified == true`). **Extensões na base** apresenta `Metamod:Source` e `CounterStrikeSharp` como ligações diretas para **Plugins e Extensões** |
| Consola SteamCMD | Sempre expandida (`170 px`) | **Recolhida por padrão** (`Mostrar consola`). Ao expandir: pesquisa (`Ctrl+F` / `Esc`), `Seguir novas linhas`, `Copiar`, `Limpar` e **agrupamento automático de linhas repetitivas de percentagem** preservando mensagens de erro e transições de fase |
| Histórico de manutenção | Bloco alto no fim | Área compacta virtualizada (`MinHeight="84" MaxHeight="160"`) com estado vazio |

## Estados reais utilizados (sem dados inventados)

Implementados em [`Cs2BasePresentationModel.cs`](../src/CS2Servers.Desktop/ViewModels/Cs2BasePresentationModel.cs):

- **`Caminho protegido`** (`BlockedV1Path` ou `UncertainOwnership`): estado principal sempre bloqueado, ações de escrita desativadas, 4 etapas marcadas como `Bloqueado`, ficheiros detetados mostrados apenas como informação secundária (`Presente` / `Válido`). `Installation.InspectAsync()` nunca marca um caminho V1 como `IsBaseVerified`.
- **`Caminho inválido`**: diretório relativo, UNC, raiz de disco ou com reparse points.
- **`Não instalada`**: nenhum `steamcmd.exe`, `cs2.exe` ou manifesto presente; `Executável CS2` e `Manifesto` ficam em `A aguardar`.
- **Em curso (`A preparar SteamCMD`, `SteamCMD em execução`, `A transferir base CS2`, `A verificar ficheiros`, `A cancelar operação`)**:
  - Parser baseado nas mensagens reais de `Installation.InstallAsync`.
  - O progresso de `SteamCMD a transferir: <N>%` é identificado explicitamente como **`Transferência`** (progresso da fase reportado pelo SteamCMD), nunca como percentagem da instalação completa.
  - Durante operação ativa, `PathBox`, `ChoosePathBtn` e `UseDefaultV2BaseBtn` ficam bloqueados e `PathLockedBanner` explica o motivo.
- **`Operação cancelada` / `Operação interrompida`**: ação **`Retomar instalação`** / **`Retomar verificação`**, mantendo as etapas coerentes com o estado real em disco.
- **`Falha na operação`**: ação **`Tentar novamente`** e botão **`Consultar falha`** (expande a consola e posiciona no fim).
- **`Verificação pendente`**: existem ficheiros (`steamcmd.exe`, `cs2.exe` ou manifesto), mas ainda falta confirmação completa da V2.
- **`Base verificada` / `Pronto`**: apresentado **apenas** quando `IsBaseVerified == true` (marca V2, `steamcmd.exe`, `cs2.exe`, manifesto AppID 730 válido e última operação `Concluída`).

## Ficheiros criados e modificados

### Criados
- [`src/CS2Servers.Desktop/ViewModels/Cs2BasePresentationModel.cs`](../src/CS2Servers.Desktop/ViewModels/Cs2BasePresentationModel.cs) (`Cs2BasePresentationModel`, `SteamCmdProgressSnapshot`, `SteamCmdConsoleBuffer`, `SteamCmdConsoleEntry`)
- [`tests/CS2Servers.Desktop.Tests/Cs2BaseRedesignTests.cs`](../tests/CS2Servers.Desktop.Tests/Cs2BaseRedesignTests.cs)
- [`docs/base-cs2-reformulacao-visual.md`](base-cs2-reformulacao-visual.md)

### Modificados
- [`src/CS2Servers.Desktop/Views/Cs2BaseView.xaml`](../src/CS2Servers.Desktop/Views/Cs2BaseView.xaml)
- [`src/CS2Servers.Desktop/Views/Cs2BaseView.xaml.cs`](../src/CS2Servers.Desktop/Views/Cs2BaseView.xaml.cs)
- [`src/CS2Servers.Desktop/ViewModels/PanelViewModel.cs`](../src/CS2Servers.Desktop/ViewModels/PanelViewModel.cs) (`HideGlobalRightPanel`)
- [`src/CS2Servers.Desktop/MainWindow.xaml`](../src/CS2Servers.Desktop/MainWindow.xaml) (`ToggleRightPanelBtn` oculto em `HideGlobalRightPanel`)
- [`src/CS2Servers.Desktop/MainWindow.xaml.cs`](../src/CS2Servers.Desktop/MainWindow.xaml.cs) (largura total, callback `onOpenExtensions`, atalho `Ctrl+F`)
- [`tests/CS2Servers.Desktop.Tests/Cs2BaseSafetyUiTests.cs`](../tests/CS2Servers.Desktop.Tests/Cs2BaseSafetyUiTests.cs)
- Versão atualizada para `2.2.4` (`2.2.4.0`): `Directory.Build.props`, `AppMetadata.cs`, `MainWindow.xaml.cs`, `scripts/build-release.ps1`, `installer/CS2ServersV2.iss`, `Stage14MetadataTests.cs`, `Stage156ReleaseTests.cs`.

## Verificações executadas

### Compilação e testes automatizados (simulados + STA WPF)

- `dotnet build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros**.
- **Testes aprovados:** **`322/322`**:
  - `CS2Servers.Core.Tests`: **`197/197`** *(reexecutado isoladamente após 2 oscilações de temporização sob carga paralela em `Stage163MaintenanceFoundationTests` e `ObservationTests` — `Expected: Ready, Actual: ProcessCreated`)*
  - `CS2Servers.Desktop.Tests`: **`90/90`** (inclui `Cs2BaseRedesignTests` cobrindo os 6 estados, parser `Transferência`, agrupamento/pesquisa da consola, ligações Metamod/CSS, `Consultar falha` e matriz responsiva)
  - `CS2Servers.Worker.Tests`: **`22/22`**
  - `CS2Servers.Updater.Tests`: **`13/13`**
- **Matriz responsiva testada (larguras lógicas equivalentes a `800×600` e `1366×768` em `100%`, `125%` e `150%`):**
  - Larguras centrais `1138 px`, `865 px`, `847 px`, `736 px`, `576 px` e `469 px` sem overflow horizontal (`ActualWidth <= cw + 1`), tanto com consola recolhida como expandida:
    - `>= 760 px`: 2 colunas em **Caminho/Armazenamento** e **Detalhes/Extensões**.
    - `< 760 px`: 1 coluna em ambos os grupos.
    - Stepper: `4` colunas (`>= 700 px`), `2` (`430–699 px`), `1` (`< 430 px`).

### Teste real com SteamCMD (executável publicado `v2.2.4` em perfil e pasta descartáveis)

- Executável: `artifacts\CS2Servers-v2.2.4-win-x64\CS2Servers.Desktop.exe` (`134 760 636` bytes, SHA-256 `c899ceca7d989dcdec360847724737014955c8adb8a259a514b5e9954293e410`).
- **Estados confirmados com SteamCMD real (via UIAutomation):**
  - Cabeçalho único: `'Base CS2 e SteamCMD'` e painel global direito oculto (`TOGGLE_RIGHT_VISIBLE=False`).
  - Estado inicial: `'Não instalada'`, `Executável CS2 = 'A aguardar'`, `Manifesto = 'A aguardar'`, `InstallPathBox.IsEnabled = True`.
  - Início real: `steamcmd.exe` descarregado e executado na pasta descartável, fase ativa `'A comunicar com SteamCMD'` / `'A aguardar progresso do SteamCMD…'`.
  - Cancelamento real: clicado `Cancelar` → estado final `'Operação cancelada'`, ação principal `'Retomar instalação'`, consola expandida (`'Expandida · 6 linhas'`), `history.json` gravado com `"Status":"Cancelada"` e `crash.log` ausente.
- Pasta temporária removida após o teste; instalação real do utilizador (`v2.2.3`, `PID 5612` / Workers `18968`, `30664`) e `C:\CS2Manager` permaneceram intactas.

### Estados validados apenas por simulação / modelo

- `A transferir base CS2` com percentagem numérica (`Transferência: 37.5%`), `Falha na operação` com botão `Consultar falha`, `Base verificada` / `Pronto` e `Caminho protegido` com ficheiros válidos presentes (validados via `Cs2BaseRedesignTests` e `Cs2BaseSafetyUiTests`, sem repetir download real de ~67 GiB).

## Artefactos gerados e limitações

- **Executável publicado (`v2.2.4`):** `artifacts\CS2Servers-v2.2.4-win-x64\CS2Servers.Desktop.exe` (`SHA-256: c899ceca7d989dcdec360847724737014955c8adb8a259a514b5e9954293e410`).
- **Instalador gerado (`v2.2.4`):** `artifacts\releases\v2.2.4\CS2Servers-v2.2.4-win-x64-setup.exe` (`93 862 021` bytes, `SHA-256: fe25db3eec30d494f956471405cfeb9caa63caa10c6e59ded035579adeaf4452`).
- **Limitações registadas nesta sessão:**
  1. **Captura visual PNG indisponível:** a sessão gráfica Windows atual devolveu `DISPLAY_NON_BLACK_SAMPLES=0` (monitor/sessão sem superfície desenhada). Nenhuma captura antiga foi reutilizada nem fabricada.
  2. **Validação ao vivo do instalador `v2.2.4` pendente:** como a aplicação `v2.2.3` do utilizador estava em execução (`PID 5612`), o instalador recusou corretamente por `AppMutex` (`ExitCode=1`) e não foi forçado o encerramento. Assim que fechar a `v2.2.3`, o instalador `v2.2.4` deve ser testado antes de ser considerado distribuição validada.
  3. **`PathLockedBanner` via UIAutomation:** `InstallPathBox.IsEnabled = false` e `PathLockedBanner.Visibility = Visible` estão implementados e cobertos por testes unitários, mas a sonda UIAutomation não devolveu o elemento `Border` não-focável durante o curto intervalo antes da conclusão do teste SteamCMD.
