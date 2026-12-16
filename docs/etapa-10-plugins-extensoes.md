# Etapa 10 — Gestão de plugins e extensões

[Índice das etapas](README.md) · Concluída (validada por simulação e com `cs2.exe`, Metamod:Source, CounterStrikeSharp, CS2Fixes e plugins reais na [Etapa 13.5](etapa-13-validacao-integrada/13.5-frameworks-plugins-real.md)) · 16/12/2026

## Fontes oficiais consultadas e arquitetura

Antes da implementação foram consultados os repositórios e documentação oficial atuais para CS2 Windows x64, além do código da V1 (`MasterServer/src/main/addons/`):

- **Metamod:Source 2.x** (`alliedmodders/metamod-source`): instalação Windows em `game\csgo\addons\metamod\` + `metamod.vdf`/`metamod_x64.vdf` e registo obrigatório em `game\csgo\gameinfo.gi` (`Game csgo/addons/metamod` abaixo de `Game_LowViolence csgo_lv` em `SearchPaths`). As atualizações do CS2 substituem `gameinfo.gi`, pelo que a inspeção verifica continuamente esse registo.
- **CounterStrikeSharp** (`roflmuffin/CounterStrikeSharp`): requer Metamod:Source 2.x e Visual C++ Redistributable x64; o pacote Windows oficial de arranque é `counterstrikesharp-with-runtime-windows-*.zip` (com `digest` SHA-256 nos releases GitHub). Verifica compatibilidade `METAMOD_PLAPI_VERSION` em `core/ISmmPluginExt.h`.
- **CS2Fixes** (`Source2ZE/CS2Fixes`): extensão nativa opcional sobre Metamod:Source (`addons\cs2fixes\` e `addons\metamod\cs2fixes.vdf`), com configurações em `addons\cs2fixes\cfg\`.

### Decisão sobre isolamento por instância na base partilhada

O CounterStrikeSharp upstream lê por omissão `game\csgo\addons\counterstrikesharp\` (não suporta um argumento nativo universal de substituição sem runtime compatível ou junctions NTFS). Por esse motivo, a V2 **não assume nem simula** ativação/desativação independente de plugins numa pasta partilhada:

1. **Base partilhada transparente:** frameworks (`Metamod:Source`, `CounterStrikeSharp`, `CS2Fixes`) e plugins em `addons\counterstrikesharp\plugins\` (ou `plugins\disabled\`) pertencem à base partilhada, afetam todas as instâncias dessa base e têm alterações bloqueadas sempre que qualquer instância esteja em execução (`Installation.AcquireMaintenance()`).
2. **Estratégia recomendada para isolamento completo:** quando forem necessários conjuntos divergentes ou incompatíveis de plugins entre servidores, utilizar uma pasta de base V2 dedicada por grupo (impacto aproximado de `~70 GiB` por base em disco, eliminando a fragilidade e os riscos de estado inconsistente de junctions NTFS por instância, e mantendo a manutenção independente).
3. **Diferenciação Instalado vs Carregado:** cada plugin distingue explicitamente o estado em disco (`Ativo na base` / `Desativado na base`) do estado confirmado pelo servidor em execução via RCON (`meta list` e `css_plugins list` → `Carregado no servidor`, `Não carregado no servidor`, `Falha ao carregar` ou `Desconhecido`).

## Funcionalidades implementadas

### 1. Gestão de frameworks (`FrameworkManagerService`)
- [ExtensionModels.cs](../src/CS2Servers.Core/Extensions/ExtensionModels.cs) e [FrameworkManagerService.cs](../src/CS2Servers.Core/Extensions/FrameworkManagerService.cs) detetam instalações, leem versões, consultam releases oficiais no GitHub (com SHA-256 e `METAMOD_PLAPI_VERSION`), instalam/atualizam e desinstalam com segurança (impedindo remover Metamod enquanto CSS ou CS2Fixes estiverem presentes), diferenciando os cinco estados operacionais nos cards (`Não instalado`, `Instalado (não confirmado no servidor)`, `Carregado no servidor`, `Falha de carregamento` e `Compatibilidade desconhecida`, via `meta version`/`meta list`/`css_plugins list`).
- Todas as alterações criam backup automático em `<Root>\extensions-backups\`, validam a estrutura em staging e executam **rollback** automático em caso de erro ou cancelamento na aplicação.

### 2. Biblioteca e gestão de plugins (`PluginManagerService`)
- [PluginManagerService.cs](../src/CS2Servers.Core/Extensions/PluginManagerService.cs) analisa plugins CounterStrikeSharp (`plugins\` e `plugins\disabled\`) e extensões Metamod (`CS2Fixes`), lendo `plugin.json` (de forma case-insensitive) e `FileVersionInfo` sem inventar campos ausentes, e interpretando tanto sintaxe curta (`[01] CS2Fixes`) como a sintaxe real `[#1:LOADED]: "Plugin"` do `css_plugins list`.
- Suporta importação por arquivo ZIP local e por release GitHub (`autor/repositorio`), ativação/desativação, remoção com backup, abertura da pasta e verificação do estado confirmado no servidor via RCON (`CheckFrameworksRconBtn` e `CheckServerPluginsBtn`).
- Apresenta aviso explícito de código de terceiros antes da importação e nunca executa automaticamente scripts ou instaladores.

### 3. Editor de configurações (`PluginConfigService` e `PluginConfigEditorWindow`)
- [PluginConfigService.cs](../src/CS2Servers.Core/Extensions/PluginConfigService.cs) e [PluginConfigEditorWindow.cs](../src/CS2Servers.Desktop/PluginConfigEditorWindow.cs) suportam `.json`, `.cfg`, `.ini` e `.toml` sob `addons\metamod`, `addons\counterstrikesharp\configs` e `addons\cs2fixes`, com pesquisa, validação de sintaxe leve (sem dependências externas), gravação atómica com backup `.bak`, restauro do backup e aviso quando existem instâncias ativas que exigem reinício.

### 4. Segurança e integridade (`ArchiveSecurity` e `ExtensionHistoryStore`)
- [ArchiveSecurity.cs](../src/CS2Servers.Core/Extensions/ArchiveSecurity.cs) valida URLs HTTPS contra lista branca oficial, impõe limites de transferência (`150 MiB`), extração (`300 MiB`) e entradas (`5000`), verifica SHA-256 oficial, bloqueia Zip Slip (`..`, caminhos absolutos/drives), recusa symlinks UNIX (`0xA000`) e reparse points (incluindo ficheiros e subárvores de destino em `CopyDirectorySafely`).
- [ExtensionHistoryStore.cs](../src/CS2Servers.Core/Extensions/ExtensionHistoryStore.cs) regista instalações, atualizações, ativações/desativações, remoções, erros, cancelamentos e rollbacks em `<Root>\extensions-history.json`.

### 5. Interface WPF (`ExtensionsWindow`)
- [ExtensionsWindow.xaml](../src/CS2Servers.Desktop/ExtensionsWindow.xaml) e [ExtensionsWindow.xaml.cs](../src/CS2Servers.Desktop/ExtensionsWindow.xaml.cs) apresentam três abas (**Frameworks**, **Plugins**, **Histórico**) com listas virtualizadas (`Recycling`) e carregamento assíncrono, abertas pelo botão **Plugins e Extensões** em [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml).

## Ficheiros relevantes

- Core: [ExtensionModels.cs](../src/CS2Servers.Core/Extensions/ExtensionModels.cs), [ArchiveSecurity.cs](../src/CS2Servers.Core/Extensions/ArchiveSecurity.cs), [ExtensionHistoryStore.cs](../src/CS2Servers.Core/Extensions/ExtensionHistoryStore.cs), [FrameworkManagerService.cs](../src/CS2Servers.Core/Extensions/FrameworkManagerService.cs), [PluginManagerService.cs](../src/CS2Servers.Core/Extensions/PluginManagerService.cs), [PluginConfigService.cs](../src/CS2Servers.Core/Extensions/PluginConfigService.cs)
- Desktop: [ExtensionsWindow.xaml](../src/CS2Servers.Desktop/ExtensionsWindow.xaml), [ExtensionsWindow.xaml.cs](../src/CS2Servers.Desktop/ExtensionsWindow.xaml.cs), [PluginConfigEditorWindow.cs](../src/CS2Servers.Desktop/PluginConfigEditorWindow.cs), [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml), [ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs)
- Testes: [ExtensionsTests.cs](../tests/CS2Servers.Core.Tests/ExtensionsTests.cs)

## Comandos executados, testes e medições reais

```powershell
.\.dotnet\dotnet.exe build CS2Servers.sln -c Release
.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build --no-restore
.\.dotnet\dotnet.exe publish src/CS2Servers.Desktop -c Release -r win-x64 --self-contained true -o artifacts/CS2Servers-win-x64
```

| Verificação | Condição / Tipo | Resultado observado |
| --- | --- | --- |
| Compilação Release (`CS2Servers.sln`) | Build | `0` erros, `0` avisos (SDK 10.0.405). |
| Testes automatizados (`Core.Tests` + `Desktop.Tests`) | Simulação + diretórios temporários | **85 aprovados** (`69` Core, `16` Desktop), `0` falhas. `ExtensionsTests` validou Zip Slip, caminhos absolutos, symlinks UNIX, limites de tamanho, validação de URLs/SHA-256, compatibilidade PLAPI Metamod/CSS, rollback após falha de `gameinfo.gi`, bloqueio durante `AcquireRuntime()`, importação/ativação/desativação/remoção/cancelamento de plugins, distinção instalado vs carregado (`meta list`/`css_plugins list`) e editor JSON/CFG/INI/TOML com `.bak` e restauro. |
| Interface publicada em `800×600` e `1366×768` | UI real (Windows 11) | `MainWindow`, `ExtensionsWindow` (3 abas: `Frameworks`, `Plugins`, `Histórico`) e `PluginConfigEditorWindow` (`Sintaxe Json válida.`) verificados sem cortes (`IsOffscreen = False`), encerramento limpo com código `0` e `0` processos residuais. |
| Consumo em repouso (`MainWindow`, 3–4 s) | Medição real sem servidores | CPU média: `0,510%–0,777%`; RAM privada: `75,04–88,86 MiB`. |
| Consumo com módulo aberto (`ExtensionsWindow`, 3–4 s) | Medição real | CPU média: `2,674%–3,491%`; RAM privada: `115,28–117,44 MiB`. |
| Consumo durante fluxo de importação/configuração UI | Medição real (operação simulada) | CPU média: `1,461%–1,862%`; RAM privada: `118,82–121,49 MiB`. |
| Consumo após fechar o módulo (`3–4 s`) | Medição real pós-fecho | CPU média: `0,535%` (janela de 4 s estabilizada) / `3,234%` (3 s imediatos); RAM privada: `118,15–127,97 MiB`. |

## Limitações e pendências

- **Validação real com CS2 (Etapa 13.5):** Metamod:Source `2.0.0.1494`, CounterStrikeSharp `v1.0.381` (com upgrade `v1.0.380 -> v1.0.381`), CS2Fixes `v2.2.1`, importação de plugin ZIP (`LabStatusPlugin`) e GitHub (`abnerfs/cs2-rockthevote`), execução dual simultânea, editor de configurações com efeito ao vivo e proteções de segurança foram validados contra `cs2.exe` real em [13.5-frameworks-plugins-real.md](etapa-13-validacao-integrada/13.5-frameworks-plugins-real.md) (`113` testes aprovados após as correções).
- **Revisão final (Etapa 13.8):** cards de Frameworks/Plugins convertidos para `<Grid>` sem recorte em `800×600`, editor de configurações com brushes congelados e `HClip=0`, e `20` ciclos de abertura/fecho estabilizados em [13.8](etapa-13-validacao-integrada/13.8-estabilidade-otimizacao.md). As limitações consolidadas estão registadas em [limitacoes-conhecidas.md](limitacoes-conhecidas.md).
- **Instalação V1 (`C:\CS2Manager`):** intocada.
