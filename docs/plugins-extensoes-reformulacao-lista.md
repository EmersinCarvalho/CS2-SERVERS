# Reformulação em Lista Compacta e Painel de Detalhes — “Plugins e Extensões”

[Voltar ao índice da documentação](README.md) · [Reformulação anterior em grelha](reformulacao-plugins-extensoes.md)

## Resumo

A página **Plugins e Extensões** (`ExtensionsView`) foi reformulada para um modelo **master-detail em largura total**, substituindo os cartões grandes por uma **lista compacta virtualizada** com **painel de detalhes à direita** (e modal dedicado em larguras reduzidas), um único título no cabeçalho principal, faixa compacta para `Metamod:Source` e `CounterStrikeSharp`, quatro separadores com contagens condicionais e rótulos de estado rigorosos.

---

## Estrutura anterior vs nova organização

| Aspeto | Estrutura anterior | Nova organização |
| --- | --- | --- |
| Largura útil | Partilhava espaço com o painel global direito (`CPU`, `RAM`, `Atualizações`, `Atividade recente`) | **Largura total** — painel global direito e botão `ToggleRightPanelBtn` ocultos nesta vista |
| Título e ações principais | Título repetido dentro da página + barra de ações separada | **Título único** no `TopHeaderBar` do `MainWindow` com **Verificar atualizações** e **Adicionar plugin** no topo |
| Frameworks base | Misturados nos cartões | **Faixa compacta** com `Metamod:Source` e `CounterStrikeSharp`, clicáveis para selecionar e abrir detalhes |
| Organização do conteúdo | Lista única sem separadores | **4 separadores** com contagens apenas quando `> 0`: `Instalados`, `Disponíveis`, `Atualizações` e `Histórico` |
| Pesquisa e filtros | Linhas separadas com KPIs no topo | **Única barra** de pesquisa, filtro por categoria, filtro por estado e `Limpar filtros` |
| Visualização dos itens | Cartões grandes em grelha (`ExtensionComponentCard`) | **Lista compacta** (`Nome / Tipo`, `Versão`, `Estado`, `Atualização`, `Ação`) |
| Detalhes técnicos | Apenas em modal | **Painel inline à direita** (`ExtensionDetailPanel`, `>= 820 px`) ou modal `ExtensionDetailsDialog` (`< 820 px`) |
| Progresso / Cancelar | Sempre visível | **Visível apenas durante operação ativa** (`ActiveOperationBanner`) |
| Fila e histórico | Botão no cabeçalho global da página | Acessível diretamente no separador **Histórico** (`Fila e histórico…`) |

---

## Decisões de interface e estados precisos

- **Rótulos estritos sem falso positivo:** introduzido o enum `ExtensionVersionState` (`NotInstalled`, `Unverified`, `UpToDate`, `UpdateAvailable`, `Disabled`, `AwaitingMaintenance`, `Failure`). Componentes instalados sem verificação remota concluída aparecem como **Não verificado** (nunca como *Atualizado*).
- **Separação disco vs servidor (RCON):** o estado da instalação/versão é sempre distinto do estado confirmado via RCON (`Carregado no servidor`, `A carregar no servidor`, `Não carregado`, `Falha no servidor`, `RCON não verificado`).
- **Contexto completo no painel de detalhes:** descrição, origem (`GitHub`, `ZIP local` ou `Base CS2 local`), âmbito (`Base CS2 partilhada V2`), instâncias associadas no perfil, dependências, versões (instalada, disponível, DLL interna, verificação e SHA-256), política de atualização automática, resumo de configuração, erros/avisos reais e todas as ações aplicáveis.
- **Responsividade e navegação por teclado:**
  - `>= 1020 px`: painel inline com `345 px`.
  - `820–1019 px`: painel inline com `305 px`.
  - `< 820 px` (`800×600` e escala efetiva `150%` de `1366×768`): painel inline oculto; selecionar um item abre `ExtensionDetailsDialog` com o mesmo `ExtensionDetailPanel`.
  - Atalhos: `Ctrl+F` foca a pesquisa, `Esc` limpa a pesquisa (ou fecha o painel inline), `↓` move o foco para a lista e `Enter` abre os detalhes.
- **Estados vazios acionáveis:** cada separador mostra uma ação útil (*Limpar filtros*, *Adicionar plugin*, *Verificar atualizações* ou *Abrir fila e histórico…*), distinguindo explicitamente no separador `Atualizações` entre *verificação ainda não executada* e *nenhuma atualização pendente*.

---

## Ações preservadas

- **Frameworks e extensões (`Metamod:Source`, `CounterStrikeSharp`, `CS2Fixes`):** consultar versões oficiais, instalar, atualizar, reinstalar, reparar `gameinfo.gi` (Metamod), consultar dependências, configurar (`CS2Fixes`), abrir página oficial, abrir diretório, verificar carregamento via RCON e desinstalar com aviso de dependências e backup automático.
- **Plugins:** importar (inteligente via GitHub / ZIP local com `PluginImportDialog`), verificar individual ou em lote, atualizar, atualizar disponíveis (lote), ativar/desativar, ativar/desativar atualização automática, fixar/soltar versão, cancelar item pendente na fila, consultar histórico/versões (`PluginVersionHistoryDialog`), restaurar versão anterior com backup, associar repositório GitHub, editar configurações CFG/JSON/INI/TOML (`PluginConfigEditorWindow`), abrir página oficial/diretório e desinstalar com backup.
- **Central:** seletor de alvo RCON, verificação RCON (`meta version`, `meta list`, `css_plugins list`), configurações gerais (`ExtensionAutoUpdateSettingsDialog`), fila e quarentena (`PluginUpdateQueueDialog`), regra de paragem controlada da base partilhada e pontos de recuperação.

---

## Ficheiros criados, modificados e removidos

### Criados
- `src/CS2Servers.Desktop/Controls/ExtensionDetailPanel.xaml`
- `src/CS2Servers.Desktop/Controls/ExtensionDetailPanel.xaml.cs`
- `docs/plugins-extensoes-reformulacao-lista.md`

### Modificados
- `src/CS2Servers.Desktop/ViewModels/PanelViewModel.cs`
- `src/CS2Servers.Desktop/MainWindow.xaml`
- `src/CS2Servers.Desktop/MainWindow.xaml.cs`
- `src/CS2Servers.Desktop/ViewModels/ExtensionComponentItem.cs`
- `src/CS2Servers.Desktop/ExtensionDetailsDialog.cs`
- `src/CS2Servers.Desktop/Views/ExtensionsView.xaml`
- `src/CS2Servers.Desktop/Views/ExtensionsView.xaml.cs`
- `tests/CS2Servers.Desktop.Tests/Stage161PluginCardsTests.cs`
- `tests/CS2Servers.Desktop.Tests/Stage162PluginAutoUpdateUiTests.cs`
- `docs/README.md`

### Removidos
- `src/CS2Servers.Desktop/Controls/ExtensionComponentCard.xaml`
- `src/CS2Servers.Desktop/Controls/ExtensionComponentCard.xaml.cs`

---

## Resultados reais da validação

- **Compilação Release (`v2.2.1`):** **`0` avisos e `0` erros**.
- **Suíte completa de testes (`scripts/build-release.ps1`):** **`300/300` aprovados** (`188/188` Core, `83/83` Desktop, `18/18` Worker, `11/11` Updater; `0` falhas, `0` ignorados).
  - Inclui o novo teste end-to-end isolado `ExtensionsView_IsolatedTempBase_ZipImportToggleConfigAndRemoveFlow` (importação de ZIP com `.dll` + `.json` + `gameinfo.gi`, estado inicial `Não verificado`, descoberta de configuração, desativar/ativar e remoção limpa).
- **Verificação programática no `MainWindow` real (harness `VerifyExtRedesign`):**
  - Painel global direito oculto (`Visibility=Collapsed`, `Width=0`) e `ToggleRightPanelBtn` oculto na vista `Extensions`.
  - Título único `"Plugins e Extensões"` com `Adicionar plugin` e `Verificar atualizações` dentro dos limites de `TopHeaderBar` (sem overflow horizontal) em **`1366×768` (`100%`)**, **`1093×614` (`125%` efetivo)**, **`911×560` (`150%` efetivo)** e **`800×600`**.
  - Painel inline visível em `1366×768` e `1093×614`; modo estreito (`IsNarrowDetailMode=True`, modal `ExtensionDetailsDialog`) ativado em `911×560` (`807 px` úteis `< 820 px`) e `800×600`.
  - Verificados: faixa Metamod/CSS clicável, 4 separadores com contagens condicionais, pesquisa, filtros de categoria/estado, `Limpar filtros`, atalho `Esc` na pesquisa, preservação de seleção após atualização de dados, banner de operação ativa/cancelar e instanciação de todos os 5 modais.
- **Publicação `v2.2.1` atualizada (`0` `.pdb`, `0` caminhos locais):**
  - `artifacts/CS2Servers-v2.2.1-win-x64/CS2Servers.Desktop.exe` — `134 559 420` B · `FileVersion=2.2.1.0` · SHA-256 `ca16f6ca85805aa125ce68de01aef20849d8ca2574bcea92656a308d3767fea5`
  - `artifacts/CS2Servers-v2.2.1-win-x64/CS2Servers.Worker.exe` — `77 517 494` B · `FileVersion=2.2.1.0` · SHA-256 `daf9cb83cc928a6c188b2e4515a4e1f40caf0de7e5f56016a55e0a6f226da60d`
  - `artifacts/CS2Servers-v2.2.1-win-x64/CS2Servers.Updater.exe` — `75 249 351` B · `FileVersion=2.2.1.0` · SHA-256 `3cea6aac3c3513285f67db3053f67bc03c91be86535679382294260043b1aa6c`
  - `artifacts/releases/v2.2.1/CS2Servers-v2.2.1-win-x64-setup.exe` — `93 777 624` B · `FileVersion=2.2.1.0` · SHA-256 `7dd74f300c26f327d1a5bed2d505f5cc5c5dbdfcae2e1cc1256043e3be096df6`
- **Smoke test do executável publicado:** arrancou em perfil temporário isolado (`CS2SERVERS_V2_DATA_DIR`), manteve-se ativo (`SMOKE_ALIVE=True`, `PID 1276`), zero `crash.log`, fecho limpo e `C:\CS2Manager` (V1) intacta.

---

## Fluxos não validados nesta sessão

1. **Captura visual PNG da página concluída:** a sessão Windows atual (`SessionId=3`) apresentou superfície de ecrã inativa/preta (`CopyFromScreen` em `1920×1080` devolveu `0` amostras não-pretas; WPF `RenderCapability.Tier=0`; tanto `PrintWindow` como `RenderTargetBitmap` até para um retângulo `Teal` simples devolveram `(0,0,0,0)`). Por transparência, nenhuma captura antiga foi reutilizada nem fabricada.
2. **Consultas RCON ao vivo e transferências GitHub reais:** não foi iniciado um `cs2.exe` nesta sessão nem executada instalação/atualização online real sobre a base permanente de laboratório; esses fluxos foram validados por testes automatizados, simulação e pelo teste end-to-end isolado em pasta temporária.
