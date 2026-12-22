# Reformulação da Página "Plugins e Extensões"

[Voltar ao índice da documentação](README.md)

## Resumo

A página **Plugins e Extensões** (`ExtensionsView`) foi completamente reformulada numa **central única de gestão de componentes**, eliminando as abas separadas (*Frameworks*, *Plugins* e *Histórico*) e unificando a gestão de **Frameworks** (`Metamod:Source`, `CounterStrikeSharp`), **Extensões** (`CS2Fixes`) e **Plugins** numa grelha responsiva de cards consistentes (1 a 4 colunas).

Todas as funcionalidades, serviços, validações de dependências, regras de paragem controlada, backups automáticos, rollback e quarentena existentes foram preservados sem duplicação de lógica de negócio.

---

## Alterações realizadas

1. **Interface unificada sem abas:**
   - Cabeçalho compacto com título, badge discreto **Base partilhada V2** (tooltip explicativo), seletor do servidor alvo **RCON**, botões **Fila e histórico**, **Configurações** e **Atualizar**, além do indicador inline de operação atual (`OperationStatusText`, barra de progresso e botão **Cancelar**).
   - **4 indicadores KPI compactos:** *Instalados*, *Atualizações disponíveis*, *Auto-update ativo* e *Falhas / Quarentena* (4 colunas em telas largas, 2×2 em telas compactas).
   - **Barra unificada de ações e filtros:** `+ Adicionar plugin`, `Verificar atualizações` (frameworks, extensões e plugins), `Atualizar disponíveis` (lote), `Verificar RCON`, pesquisa por nome/autor/repositório/versão, filtro por categoria (*Todas*, *Frameworks*, *Extensões*, *Plugins*) e filtro por estado (*Todos*, *Instalados*, *Não instalados*, *Atualização disponível*, *Ativos*, *Desativados*, *Carregados no servidor*, *Falha / Quarentena*).
2. **Cards unificados reutilizáveis (`ExtensionComponentCard`):**
   - Ícone por categoria (`MM`, `C#`, `FX`, `PL`), nome, pill de categoria, versões instalada/disponível, **estado da instalação** (disco/atualização/quarentena/desativado), **estado de carregamento via RCON** (separado do estado em disco para nunca confundir presença de ficheiros com carregamento efetivo no servidor), estado de **auto-update**, botão principal contextual, botão secundário (`Configurar` ou `Detalhes`) e menu de três pontos (`⋯`).
   - Ordenação garantida: **Frameworks → Extensões → Plugins**, e alfabética dentro de cada grupo.
   - Layout em `UniformGrid` com `Columns` vinculado via `DependencyProperty` (`GridColumns`): `1` coluna (`< 590px`), `2` (`>= 590px`), `3` (`>= 900px`) e `4` (`>= 1220px`).
3. **Ações secundárias no menu `⋯`:**
   - *Frameworks / Extensões:* instalar/reinstalar/atualizar, verificar versão oficial, consultar dependências, detalhes técnicos, abrir página oficial, abrir diretório e desinstalar (com aviso explícito quando há componentes dependentes instalados).
   - *Plugins:* verificar atualização, ativar/desativar, ativar/desativar atualização automática, fixar versão atual, cancelar atualização pendente, consultar dependências, detalhes técnicos e histórico, restaurar versão anterior, abrir página oficial (ou associar repositório GitHub), abrir diretório e desinstalar.
4. **Modais independentes:**
   - **Importação de plugins:** reutilizado `PluginImportDialog` (importação inteligente, URL GitHub e seleção de ZIP local).
   - **Detalhes e dependências:** novo `ExtensionDetailsDialog` para frameworks, extensões e plugins (compatibilidade, diagnóstico RCON, caminhos, dependências e atalhos para histórico/versões e configuração).
   - **Configurações gerais de atualização automática:** novo `ExtensionAutoUpdateSettingsDialog` (intervalo `15 min`–`24h`, atualização apenas com servidores parados/vazios e atalho para o editor CFG/JSON).
   - **Fila, quarentena e histórico:** `PluginUpdateQueueDialog` ampliado com a 4ª aba **Histórico geral** (com pesquisa sobre `ExtensionHistoryEntry`), mantendo *Fila de atualizações*, *Quarentena* e *Histórico de atualizações*.
   - **Editor de configurações:** reutilizado `PluginConfigEditorWindow`.

---

## Ficheiros criados e modificados

### Criados
- `src/CS2Servers.Desktop/ViewModels/ExtensionComponentItem.cs`
- `src/CS2Servers.Desktop/Controls/ExtensionComponentCard.xaml`
- `src/CS2Servers.Desktop/Controls/ExtensionComponentCard.xaml.cs`
- `src/CS2Servers.Desktop/ExtensionDetailsDialog.cs`
- `src/CS2Servers.Desktop/ExtensionAutoUpdateSettingsDialog.cs`
- `docs/reformulacao-plugins-extensoes.md`

### Modificados
- `src/CS2Servers.Desktop/Views/ExtensionsView.xaml`
- `src/CS2Servers.Desktop/Views/ExtensionsView.xaml.cs`
- `src/CS2Servers.Desktop/PluginUpdateQueueDialog.cs`
- `tests/CS2Servers.Desktop.Tests/Stage161PluginCardsTests.cs`
- `tests/CS2Servers.Desktop.Tests/Stage162PluginAutoUpdateUiTests.cs`
- `docs/README.md`

---

## Decisões de arquitetura

- **Separação rigorosa disco vs RCON:** `ResolvePluginInstallBadge` e `ResolveFrameworkInstallBadge` refletem o estado de instalação/atualização/quarentena sem sobrepor `Loading` de RCON no badge de instalação; o estado real no servidor aparece num badge próprio (`Carregado no servidor`, `A carregar`, `Não carregado`, `Falha no servidor`, `RCON desconhecido`).
- **Reutilização total dos serviços Core:** `FrameworkManagerService`, `PluginManagerService`, `PluginAutoUpdateService`, `PluginConfigService`, `ExtensionHistoryStore` e `RconService` permanecem intactos como fonte única da verdade.
- **Responsividade imediata por `DependencyProperty`:** ligar `UniformGrid.Columns` a `ExtensionsView.GridColumns` garante atualização síncrona tanto em redimensionamento interativo como em renderização offscreen, enquanto o cabeçalho empilha automaticamente `HeaderActionsPanel` abaixo do título abaixo de `860px`.
- **Segurança de dependências na desinstalação:** `UninstallFrameworkAsync` consulta `GetDependentComponents` e alerta explicitamente o utilizador antes de remover um framework requerido por extensões ou plugins ativos.

---

## Validação, testes e artefactos

- **Compilação Release (`2.2.1`):** `0` avisos e `0` erros.
- **Suíte completa de testes:** **`299/299` aprovados** (`188/188` Core, `82/82` Desktop, `18/18` Worker, `11/11` Updater; `0` falhas, `0` ignorados).
  - Atualizados e expandidos `Stage161PluginCardsTests` (cards unificados, distinção disco vs RCON, ordenação Frameworks → Extensões → Plugins, colunas responsivas 1–4, instanciação dos modais) e `Stage162PluginAutoUpdateUiTests` (KPIs unificados, ações, labels de carregamento/quarentena e 4ª aba de histórico geral no modal de fila).
- **Validação visual multi-resolução:** capturas offscreen `RenderTargetBitmap` verificadas visualmente em `800×600` (`570×600`, 1 col), `1024×768` (`794×768`, 2 cols), `1366×768` (`1136×768`, 3 cols) e `1920×1080` (`1690×1080`, 4 cols) sem sobreposições nem cortes de texto.
- **Executável e instalador atualizados (`build-release.ps1`, `v2.2.1`):**
  - `artifacts/CS2Servers-v2.2.1-win-x64/CS2Servers.Desktop.exe` — `134 563 516` bytes
  - `artifacts/releases/v2.2.1/CS2Servers-v2.2.1-win-x64-setup.exe` — `93 770 480` bytes (SHA-256: `b6240f1e25333261fdd75ab99c39185697d69f9d7d3fac6c23983db11e50fea2`)

---

## Limitações e pendências

- A verificação de carregamento via RCON depende de uma instância CS2 ativa e acessível; na ausência de resposta, o estado permanece explicitamente como `RCON desconhecido`.
- A execução de alterações sobre `Metamod:Source`, `CounterStrikeSharp`, `CS2Fixes` e plugins partilhados continua a exigir que todas as instâncias da base estejam paradas (com aviso explícito e backup automático).
- Sem alteração nos fluxos de rede externos (GitHub API e SteamCMD permanecem sujeitos à disponibilidade de rede).
