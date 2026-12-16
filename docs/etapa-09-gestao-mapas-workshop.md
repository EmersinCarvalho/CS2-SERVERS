# Etapa 09 — Gestão de mapas e Steam Workshop

[Índice das etapas](README.md) · Concluída (validada com `cs2.exe` e `steamcmd.exe` reais na [Etapa 13.4](etapa-13-validacao-integrada/13.4-mapas-workshop-real.md)) · 14/12/2026

## Mecanismos CS2 confirmados e decisões

Após consulta à documentação dedicada atual do CS2 (AppID `730`) e inspeção estática (só leitura) dos ficheiros `.vpk` em `C:\CS2Manager\cs2-base\game\csgo\maps`:

- **Base partilhada de mapas:** os mapas oficiais e personalizados residem em `<BaseDirectory>\game\csgo\maps\*.vpk`, excluindo artefactos não jogáveis (`*_vanity.vpk`, `graphics_settings.vpk`, `lobby_mapveto.vpk`, `workshop_preview_*.vpk`). Mapas Workshop descarregados pelo SteamCMD residem em `<BaseDirectory>\steamapps\workshop\content\730\<id>` e os descarregados em runtime pelo `cs2.exe` em `<BaseDirectory>\game\bin\win64\steamapps\workshop\content\730\<id>`, ambos analisados sem duplicação.
- **Steam Workshop no CS2:** em vez de mecanismos legados do CS:GO (`-authkey` / `subscribed_file_ids.txt`), a V2 utiliza os mecanismos oficiais atuais do CS2:
  - Consulta de metadados e coleções via endpoints públicos `ISteamRemoteStorage/GetPublishedFileDetails/v1/` e `GetCollectionDetails/v1/` (sem exigir chave Web API, validando `consumer_app_id == 730`).
  - Pré-transferência e atualização via SteamCMD `+workshop_download_item 730 <id>` (com expansão automática de filhos em coleções e limpeza de pastas parciais `downloads`/`temp` em caso de cancelamento ou falha).
  - Arranque e troca ao vivo via `+host_workshop_map <id>`, `+host_workshop_collection <collectionId>`, `host_workshop_map <id>`, `host_workshop_collection <id>` (apenas na linha de comando ou comando RCON pontual — nunca no `.cfg` por provocar recarregamentos em ciclo), `changelevel <mapa>`, `nextlevel <mapa>`, `mp_match_end_changelevel` e `mp_endmatch_votenextmap`.

## Funcionalidades implementadas

### 1. Gestão de mapas (`MapCatalogService`)
- [MapCatalogModels.cs](../src/CS2Servers.Core/Maps/MapCatalogModels.cs) e [MapCatalogService.cs](../src/CS2Servers.Core/Maps/MapCatalogService.cs) analisam a instalação partilhada e classificam automaticamente os mapas em **Oficial**, **Personalizado** e **Workshop**.
- Suportam pesquisa por nome, ID, Workshop ID ou autor e filtro por origem.
- Identificam o mapa atual da instância através da resposta confirmada do RCON (`status_json` com `addon` para `workshop:<id>` ou `status` `SV: [1: <mapa>]`), apresentando `Desconhecido` quando offline ou sem confirmação.
- Permitem alterar o mapa via RCON (`changelevel` ou `host_workshop_map`, validando recusas como `invalid map name`), definir mapas locais ou `workshop:<id>` como mapa inicial no perfil V2 e `rotations.json` (com confirmação de reinício se ativa), abrir a pasta do ficheiro e remover mapas personalizados/Workshop não utilizados por instâncias ativas (alertando se estiverem referenciados em rotações e protegendo ficheiros oficiais e contra path traversal/reparse points).

### 2. Integração Steam Workshop (`SteamWorkshopService`)
- [SteamWorkshopService.cs](../src/CS2Servers.Core/Maps/SteamWorkshopService.cs) valida estritamente IDs numéricos e URLs `https://steamcommunity.com/sharedfiles/filedetails/?id=<ID>` (rejeitando outros domínios, esquemas não-HTTP e path traversal).
- Consulta metadados (título, autor, imagem, tamanho, data) e expande coleções (`IsCollection`, `ChildrenIds`), guardando a biblioteca local em `<Root>\workshop-library.json`.
- Executa instalação/atualização por `IProcessRunner` com `Installation.AcquireRuntime()`, bloqueando transferências duplicadas do mesmo ID e permitindo cancelamento limpo (`OperationCanceledException`).

### 3. Rotação de mapas por instância (`MapRotationStore`)
- [MapRotationStore.cs](../src/CS2Servers.Core/Maps/MapRotationStore.cs) persiste rotações isoladas por instância em `%LOCALAPPDATA%\CS2Servers\V2\rotations.json` (escrita atómica sob `.lock`).
- Permite adicionar, remover, reordenar mapas, definir mapa inicial, associar coleção Workshop (`host_workshop_collection`) e configurar avanço automático sem votação.
- Valida os identificadores (`IsValidMapOrWorkshopReference`) e disponibilidade dos mapas na base antes de gravar, integrando-se com [ServerConfigGenerator.cs](../src/CS2Servers.Core/Operations/ServerConfigGenerator.cs) e [InstanceLifecycleManager.cs](../src/CS2Servers.Core/Operations/InstanceLifecycleManager.cs) na geração de `servermaster-<id>.cfg`, argumentos de arranque (`+host_workshop_map`, `+host_workshop_collection`) e avanço dinâmico via RCON em `Host activate` e `Going to intermission...`.

### 4. Interface WPF (`MapsWorkshopWindow`)
- [MapsWorkshopWindow.xaml](../src/CS2Servers.Desktop/MapsWorkshopWindow.xaml) e [MapsWorkshopWindow.xaml.cs](../src/CS2Servers.Desktop/MapsWorkshopWindow.xaml.cs) apresentam três abas (**Instalados**, **Workshop**, **Rotação**), acessíveis pelo botão **Mapas e Workshop** em [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml).
- Os cards usam listas virtualizadas (`Recycling`) e cache limitada de miniaturas assíncronas (`50` imagens em memória com `DecodePixelWidth = 120`).

## Ficheiros relevantes

- Core: [MapCatalogModels.cs](../src/CS2Servers.Core/Maps/MapCatalogModels.cs), [MapCatalogService.cs](../src/CS2Servers.Core/Maps/MapCatalogService.cs), [SteamWorkshopService.cs](../src/CS2Servers.Core/Maps/SteamWorkshopService.cs), [MapRotationStore.cs](../src/CS2Servers.Core/Maps/MapRotationStore.cs), [ServerConfigGenerator.cs](../src/CS2Servers.Core/Operations/ServerConfigGenerator.cs), [InstanceLifecycleManager.cs](../src/CS2Servers.Core/Operations/InstanceLifecycleManager.cs)
- Desktop: [MapsWorkshopWindow.xaml](../src/CS2Servers.Desktop/MapsWorkshopWindow.xaml), [MapsWorkshopWindow.xaml.cs](../src/CS2Servers.Desktop/MapsWorkshopWindow.xaml.cs), [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml), [ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs)
- Testes: [MapsAndWorkshopTests.cs](../tests/CS2Servers.Core.Tests/MapsAndWorkshopTests.cs)

## Comandos executados, testes e medições reais

```powershell
.\.dotnet\dotnet.exe build CS2Servers.sln -c Release
.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build --no-restore
.\.dotnet\dotnet.exe publish src/CS2Servers.Desktop -c Release -r win-x64 --self-contained true -o artifacts/CS2Servers-win-x64
```

| Verificação | Condição / Tipo | Resultado observado |
| --- | --- | --- |
| Compilação Release (`CS2Servers.sln`) | Build | `0` erros, `0` avisos (SDK 10.0.405). |
| Testes automatizados (`Core.Tests` + `Desktop.Tests`) | Simulação + diretórios temporários | **112 aprovados** (`96` Core, `16` Desktop, `--blame-hang-timeout 15s`), `0` falhas. `MapsAndWorkshopTests` cobriu deteção e classificação (`Official`, `Custom`, `Workshop`), filtragem de `_vanity`/auxiliares, leitura de `status`/`status_json` com `addon`, diretório Workshop runtime, bloqueio de remoção oficial/ativa/path traversal, referências em rotações, validação de URLs/IDs/AppID 730, coleções simuladas, download/duplicado/falha/cancelamento com limpeza temporária, `workshop:<id>` como mapa inicial (`+host_workshop_map`), avanço dinâmico e isolamento de rotação. |
| Validação integrada com CS2 e SteamCMD reais | Ambiente de laboratório V2 (`cs2.exe` + `steamcmd.exe`) | Ver [Etapa 13.4 — Mapas e Steam Workshop reais](etapa-13-validacao-integrada/13.4-mapas-workshop-real.md): catálogo `22/42` VPKs, descarga real (`3070452391`, `3070321829`), coleção real `3855815096`, rotações em fim de partida em `lab-01` (casual incl. Workshop) e `lab-02` (competitivo), bloqueios de remoção e medições de `60 s` em `800×600`/`1366×768`. |
| Interface publicada em `800×600` e `1366×768` | UI real (Windows 11) | `MainWindow` e `MapsWorkshopWindow` abertas com as 3 abas (`Instalados`, `Workshop`, `Rotação`), controlos visíveis (`IsOffscreen = False`), erro claro em URL inválido e fecho limpo com código `0`. |
| Consumo em repouso (`MainWindow`, 4 s) | Medição real sem servidores ativos | CPU média: `0,455%`; RAM privada residente: `88,47 MiB`. |
| Consumo durante utilização do módulo (4 s com `MapsWorkshopWindow` ativa) | Medição real após redimensionamento e troca de abas | CPU média: `3,090%`; RAM privada residente: `117,22 MiB`. |

## Limitações e pendências

- **Etapas anteriores (13.3):** mantêm-se pendentes os testes interativos com jogador humano real e ligação cliente via `connect`, bem como as validações reais das Etapas 10–12 (`13.5`–`13.8`).
- **Coleções pré-CS2 e rotação pós-reabertura:** coleções criadas antes do CS2 que partilhem `consumer_app_id=730` podem falhar no carregamento de mapa em runtime (`GetAvailableAddonMaps failed`); após fechar e reabrir o gestor sem captura de `stdout`, a transição automática de mapas Workshop na rotação exige reiniciar a instância sob gestão do gestor.
- **Revisão final (Etapa 13.8 — 16/12/2026):** cards de `InstalledMapsList`/`WorkshopItemsList` adaptados com `<Grid>` responsivo, cancelamento `windowCts` nas miniaturas em fecho, `HClip=0` validado nas 4 resoluções (`800×600`–`1920×1080`) e `20` ciclos sem `GC.Collect()` estabilizados em [13.8](etapa-13-validacao-integrada/13.8-estabilidade-otimizacao.md).
- **Instalação V1 (`C:\CS2Manager`):** intocada.
