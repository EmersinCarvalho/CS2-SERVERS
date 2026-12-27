# Grelha de Cartões e Configuração Larga — “Plugins e Extensões”

[Voltar ao índice da documentação](README.md) · [Âmbito de plugins](plugins-ambito-por-instancia.md) · [Versão anterior em lista compacta](plugins-extensoes-reformulacao-lista.md)

Data: `27/12/2026` · Versão: `2.2.8.0` · Publicação dedicada: `artifacts/CS2Servers-v2.2.8-cards-win-x64/` (as pastas `artifacts/releases/v2.0.0`–`v2.2.8` permanecem intactas).

## 1. Organização da página principal

A tabela de componentes e o painel lateral inline foram substituídos por uma **grelha responsiva de cartões uniformes** ocupando toda a largura útil (sem a coluna global direita):

- **Cabeçalho único:** título `Plugins e Extensões` com **Verificar atualizações** e **Adicionar plugin** no topo do `MainWindow`.
- **Faixa mínima de dependências (sem repetição):** exibe `Dependências:` com indicadores coloridos de saúde clicáveis para **Metamod:Source** e **CounterStrikeSharp** (sem repetir versões já presentes nos cartões), permitindo abrir diretamente os respetivos detalhes. À direita permanecem o seletor `Servidor:` (vista efetiva e alvo RCON), **Verificar RCON** e **Configurações**.
- **Separadores condicionais:** `Instalados`, `Disponíveis`, `Atualizações` e `Histórico` (com contagens apenas quando `> 0`).
- **Barra única de pesquisa e filtros:** pesquisa textual, categoria (`Frameworks`, `Extensões`, `Plugins`), âmbito (`Global`, `Por instância`, `Legado (por migrar)`), estado e `Limpar filtros`.
- **Grelha responsiva (`UniformGrid` em `ListBox`):**
  - `>= 980 DIP`: **3 colunas**
  - `620–979 DIP`: **2 colunas**
  - `< 620 DIP`: **1 coluna**
- **Conteúdo de cada cartão:** apenas nome (com `TextTrimming` e `ToolTip` para nomes longos), tipo (`Framework` / `Extensão` / `Plugin`), versão instalada (com tooltip de versões divergentes quando agrupado), estado de verificação, etiqueta de âmbito, faixa `Atualização: vX.Y.Z` (apenas quando existir) e `Verificado: …` (apenas quando conhecido).
- **Ação principal no cartão:**
  - **`Detalhes`** para frameworks e extensões instalados.
  - **`Configurar`** para plugins instalados.
  - **`Instalar`** (destacado) para componentes disponíveis ainda não instalados.

---

## 2. Regras de âmbito nos cartões e agrupamento

| Componente / Estado | Etiqueta no cartão | Escolha de âmbito |
| --- | --- | --- |
| `Metamod:Source`, `CounterStrikeSharp`, `CS2Fixes` | `Base partilhada` | **Oculta / não aplicável** (`CanManageScope = false`) |
| Plugin com `Scope = Global` | `Global` | Editável na janela `Configurar` |
| Plugin com `Scope = PerInstance` | `Por instância (N)` (agrupado por nome na vista *Todas as instâncias*) | Editável na janela `Configurar`; com `N > 1` o cabeçalho inclui seletor `Instância:` |
| Plugin pré-existente sem `Scope` | `Legado (por migrar)` | Editável na janela `Configurar` (botão **Migrar âmbito**) |

Se várias instâncias de um plugin `PerInstance` tiverem estados diferentes (ex.: `lab-02` falhou e `lab-01` está saudável), o erro reportado identifica explicitamente `[lab-02]`, evitando marcar `lab-01` como falhado.

---

## 3. Janela larga de detalhes e configuração (`ExtensionDetailsDialog`)

Ao clicar num cartão, em `Detalhes`/`Configurar` ou pressionar `Enter`/`Espaço` com foco no cartão, abre-se uma janela modal responsiva (`860×680` limitada a `SystemParameters.WorkArea`, mínimo `540×440`, `Esc` para fechar) com layout em **2 colunas** (`>= 660 DIP`) e **1 coluna** em janelas estreitas:

- **Coluna esquerda:** descrição, cartão **Detalhes** (origem, âmbito com instâncias atribuídas sem repetição de rótulo, caminho runtime `+css_basepath`, dependências), **Versões e Verificação** (instalada, disponível, DLL interna, última verificação, estado RCON, SHA-256) e **Atualização automática** (política, ativar/desativar auto-update, fixar/soltar versão, cancelar pendente, versões e política, configurações gerais).
- **Coluna direita:**
  - **Âmbito do plugin** (apenas plugins): radio buttons **`Global (todas as instâncias)`** e **`Por instância (selecionar servidores)`** com checkboxes de cada instância do perfil, resumo de dependências, aviso dos servidores ativos que precisam de reinício ao guardar e botão **Guardar âmbito** / **Migrar âmbito** (atualização ao vivo do diálogo após guardar).
  - **Configurações descobertas:** lista exclusivamente os ficheiros reais (`.json`, `.cfg`, `.ini`, `.toml`) encontrados pelo `PluginConfigService` para o componente/âmbito/instância em foco — sem campos genéricos inventados. Se nenhum ficheiro for encontrado, apresenta uma mensagem clara e oculta os botões de edição. Clicar em **Editar…** abre `PluginConfigEditorWindow` diretamente pré-selecionado no ficheiro escolhido.
  - **Recursos e recuperação:** `Página oficial`, `Abrir diretório`, `Associar GitHub…` (quando aplicável) e `Restaurar v<anterior>` (quando existe backup).
- **Rodapé fixo:** todas as ações existentes aplicáveis ao estado do componente (`Instalar`/`Atualizar`/`Verificar`, `Verificar`, `Verificar RCON`, `Reinstalar`, `Reparar gameinfo.gi`, `Desativar`/`Ativar` e `Desinstalar`). Operações que afetem servidores mantêm as confirmações, backups e coordenação com `MaintenanceOrchestratorService`.

---

## 4. Ficheiros criados e modificados

### Criados
- `tests/CS2Servers.Desktop.Tests/PluginCardGridRedesignTests.cs`
- `docs/assets/plugins-grelha-cartoes.png`
- `docs/assets/plugins-detalhes-configuracao.png`
- `docs/plugins-grelha-de-cartoes.md`

### Modificados
- `src/CS2Servers.Core/Extensions/PluginManagerService.cs` (mensagem clara em `EvaluateScopeImpact` quando não existem alterações pendentes nas instâncias afetadas)
- `src/CS2Servers.Desktop/ViewModels/ExtensionComponentItem.cs` (agrupamento `PerInstance`, novos rótulos de âmbito/ação, `CardUpdateText`, `HasLastCheckedTime`, `CardLastCheckedText`, erros prefixados por instância)
- `src/CS2Servers.Desktop/Views/ExtensionsView.xaml` e `.xaml.cs` (grelha 3/2/1 colunas, faixa mínima de dependências sem repetição, remoção do painel inline e do fallback não relacionado de configs, `RefreshOpenDetailsDialog`, `SaveScopeRequested`)
- `src/CS2Servers.Desktop/Controls/ExtensionDetailPanel.xaml` e `.xaml.cs` (2 colunas responsivas, seletor de instância, secção inline de âmbito com `RadioButton` temático escuro, lista real de configurações descobertas)
- `src/CS2Servers.Desktop/ExtensionDetailsDialog.cs` (modal largo adaptado ao `WorkArea`, `Esc` para fechar)
- `src/CS2Servers.Desktop/PluginConfigEditorWindow.cs` (pré-seleção do ficheiro via `initialFilePath`)
- `tests/CS2Servers.Desktop.Tests/Stage161PluginCardsTests.cs`
- `tests/CS2Servers.Desktop.Tests/ExtensionsVerificationPersistenceUiTests.cs`
- `tests/CS2Servers.Desktop.Tests/PluginScopeUiTests.cs`
- `docs/README.md`

---

## 5. Resultados reais de validação

| Verificação | Ambiente / Tipo | Resultado |
| --- | --- | --- |
| Build Release (`-warnaserror`) | .NET 10 SDK | **`0` avisos, `0` erros** |
| Suíte completa de testes | Automatizado / STA | **`385/385` aprovados** (`Core 213/213`, `Desktop 133/133`, `Worker 26/26`, `Updater 13/13`) |
| Cenários de cartões e diálogo (`PluginCardGridRedesignTests`) | STA automatizado | 0, 1, 3 e 23 cartões; nomes longos; falha parcial em grupo `PerInstance (2)`; `Legado (por migrar)`; `Global`; atualização disponível; 0 configs vs configs descobertas; persistência `Legado → Por instância (2) → Global` ao recriar a vista |
| Breakpoints responsivos (`CalculateCardGridColumns` + `MainWindow` real) | `1366×768` e `800×600` (`100%/125%/150%`) | `1366×768@100%` (`ExtWidth=1086`) → **3 colunas** · `1366×768@125%` (`825`) → **2 colunas** · `1366×768@150%` (`807`) → **2 colunas** · `800×600@100%` (`696`) → **2 colunas** · `800×600@150%` (`533` unitário) → **1 coluna** |
| Persistência real de âmbito ao reabrir | `MainWindow` + espelho descartável | `MapVotes` migrado de `Por instância (2)` para `Global` → `win1` fechado → `win2` aberto sobre o mesmo perfil → cartão apresentou **`Global`** |
| Capturas visuais reais no Windows (`SessionId=2`) | Hardware-rendered WPF via `CopyFromScreen` | [`plugins-grelha-cartoes.png`](assets/plugins-grelha-cartoes.png) (`1366×768`) e [`plugins-detalhes-configuracao.png`](assets/plugins-detalhes-configuracao.png) (`860×680`) inspecionadas: zero clipping, zero faixa branca, `RadioButton` teal corrigido, secção `RECURSOS E RECUPERAÇÃO` visível sem scroll |

### Artefactos publicados (`artifacts/CS2Servers-v2.2.8-cards-win-x64/`, `0` PDBs)

| Executável | Versão | Tamanho (bytes) | SHA-256 |
| --- | --- | ---: | --- |
| `CS2Servers.Desktop.exe` | `2.2.8.0` | `143 200 163` | `bb931037c90d820b719845b89df670e38dfba1bf7b2f5203257a7417de700d7b` |
| `CS2Servers.Worker.exe` | `2.2.8.0` | `77 728 438` | `8a511e0119c926124c227a02bcbc2659ac8f4fe0ec824d1aaf05efd0c4fed936` |
| `CS2Servers.Updater.exe` | `2.2.8.0` | `75 439 815` | `abce5dbc5c17ea3beb9675260ae51eac9cbfe24d092d5dde4118de18777b6624` |

### Correções aplicadas após a inspeção da primeira captura

1. `CategoryFilterBox` alargado (`158` → `178 DIP`) para eliminar corte de `"Todas as categorias"`.
2. `ScopeGlobalRadio` / `ScopePerInstanceRadio` receberam estilo escuro dedicado (`ScopeRadioStyle` com anel/ponto `#5EEAD4`) e sem `GroupName` estático, corrigindo a indicação visual da seleção `Por instância`.
3. `PluginManagerService.EvaluateScopeImpact` passou a devolver `"Nenhuma alteração pendente nas instâncias afetadas."` em vez de `"Âmbito afeta . Nenhum servidor afetado está ativo."` quando não há delta de instâncias.
4. Removida a repetição do rótulo `Por instância (2)` ao lado da badge na linha `Âmbito` e ajustado o espaçamento vertical para manter `RECURSOS E RECUPERAÇÃO` visível em `860×680`.

### Notas e fluxos pendentes

- Como a instância ativa do utilizador (`CS2Servers.Desktop.exe`, `PID 15324`) e os Workers (`6444`, `7324`) estavam em execução durante a validação, as capturas e o ensaio de persistência correram num espelho e perfil temporários isolados (`VerifyApp` sobre os mesmos binários Release), preservando o mutex e o perfil real do utilizador. No espelho temporário, a DLL stub de `CounterStrikeSharp` não continha metadados de versão `v1.0.381`, pelo que o cartão mostrou corretamente `Desconhecida` / `Não verificado` (a invalidação por versão funcionou conforme esperado).
- A validação de carregamento real com `cs2.exe` e RCON para `Global` vs `Por instância` foi concluída na entrega anterior ([`plugins-ambito-por-instancia.md`](plugins-ambito-por-instancia.md)) e não foi repetida nesta reformulação exclusivamente visual.
- A validação manual de DPI físico do Windows a `125%` e `150%` foi coberta pelos tamanhos efetivos em DIPs nos testes e redimensionamento de janela; testar num monitor configurado com escala OS `125%`/`150%` fica registado como verificação complementar.
