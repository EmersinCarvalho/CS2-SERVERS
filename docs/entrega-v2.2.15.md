# Entrega Instalável — `v2.2.15` (Retake Automático Integrado ao Dotrak)

[Voltar ao índice](README.md) · [Voltar ao projeto](../README.md) · [Retake Automático](retake-automatico.md) · [Integração com o Dotrak](integracao-dotrak.md)

## Resumo da versão

A versão **`2.2.15`** (`2.2.15.0`) adiciona o sistema de **Retake Automático** integrado ao endpoint autenticado `GET /api/integrations/cs2-servers/reservations` do **Dotrak** (publicado no commit `5647852`), permitindo alternar automaticamente servidores CS2 entre **Retake nativo** (`+game_alias retakes`, `Brics` isolado) e **Casual / MIX** (`Brics` confirmado `[LOADED]`) exclusivamente quando **dois capitães distintos** são confirmados numa sala.

A automação vem **desativada por padrão** (`Enabled = false`) em todas as instâncias e preserva integralmente perfis, integrações, plugins, mapas, histórico e tokens DPAPI existentes.

## Funcionalidades e melhorias incluídas

1. **Retake Automático (`AutomaticRetakeService`, `RetakeTransitionManager`, `RetakeProfileService`):**
   - Alternância automática entre **Retake nativo** (`+game_alias retakes`, `game_type=0`, `game_mode=5`, `Brics` excluído via `+css_basepath`) e **Casual / MIX** (`Brics` ativo e confirmado via RCON `meta list` + `css_plugins list`).
   - Gatilho estrito de **2 capitães distintos confirmados** via `GET /api/integrations/cs2-servers/reservations` (salas vazias, incompletas, `10/10` sem capitães ou com apenas `1/2` capitão permanecem em Retake).
   - Overlay efémero em memória (o `instances.json` nunca é mutado nas trocas de modo).
   - Proteção absoluta de partidas ativas, pausadas, em intervalo/prolongamento ou em recuperação.
   - Regresso seguro ao Retake exigindo `stats_processing_complete == true`, `server_released == true`, espera configurável (`30s` padrão), confirmações consecutivas (`2` padrão) e reconfirmação pré-paragem.
   - Polling adaptativo (`15s` sem sala · `10s` sala ativa · `5s` quase cheia · `3s` cheia), backoff exponencial em falhas de API e teto de tentativas de recuperação.
   - Persistência atómica (`automatic-retake.json`, `.bak`, `.lock`, `WriteThrough`) com remoção de `RetakePassword` antes de gravar em disco.
   - Execução autónoma 24/7 no **Worker** (mesmo com a interface Desktop fechada).
2. **Isolamento de plugins por instância (`InstancePluginRuntimeMaterializer.cs`, `DirectoryJunctionHelper.cs`):**
   - Exclusão física por instância através de junções NTFS seletivas (`PluginMaterializationFilter` e `InspectPluginIsolation`) sem mover nem alterar ficheiros reais do `BricsPlugin`.
   - Melhoria no reconhecimento de identificadores sanitizados em `AppliesToInstance` e reconciliação robusta de junções.
3. **Interface Desktop (`IntegrationsView`, `SiteIntegrationDialog`, `RetakeInstanceConfigDialog`, `RetakeHistoryDialog`):**
   - Modal Dotrak em 3 colunas (`INSTÂNCIA | ID DOTRAK | RETAKE AUTOMÁTICO`) com switch `ToggleSwitchStyle`.
   - Configuração individual com secção avançada recolhível, validação pré-ativação, histórico virtualizado, badges de estado e menu contextual com ações manuais.
   - Projeção de eventos na componente `"Retake automático"` do histórico unificado.
4. **Compatibilidade total com `v2.2.14` e `STALE_STATE`:**
   - Mantém integralmente a reconciliação automática de sequência, persistência durável `WriteThrough`, lock `site-sync.owner.lock` e proteção anti-replay em `observed_at`.

## Artefacto instalável

- **Versão:** `2.2.15` (`2.2.15.0`) com paridade verificada em `CS2Servers.Desktop.exe`, `CS2Servers.Worker.exe`, `CS2Servers.Updater.exe`, instalador Inno Setup e janela **Sobre**.
- **Instalador:** [CS2Servers-v2.2.15-win-x64-setup.exe](../artifacts/releases/v2.2.15/CS2Servers-v2.2.15-win-x64-setup.exe)
- **Tamanho do instalador:** `94 327 839` bytes (executável Desktop autónomo: `135 577 514` bytes)
- **SHA-256 do instalador:** `1c065c210de706c24a94c348d128e294655991f6c7e1bab158ca980d9e1a9cb1`
- **Pacote portátil ZIP:** [CS2Servers-v2.2.15-win-x64-portable.zip](../artifacts/releases/v2.2.15/CS2Servers-v2.2.15-win-x64-portable.zip) (`126 138 821` bytes, SHA-256 `70e1a410f8f27ef1f128d26df864b38b25542892b4c8f6b070a4b18b0fdf27d5`)
- **Checksums completos:** [SHA256SUMS.txt](../artifacts/releases/v2.2.15/SHA256SUMS.txt)
  - `CS2Servers.Desktop.exe`: `ba15d7216819b7d91d8c9b1673659b231ea9825fc60211b8387b403e0fd62a68`
  - `CS2Servers.Worker.exe`: `b92c1d9e330ccf6dda9d3d6f70f647ae828fb7e08213d7b43c52312e89c44c3a`
  - `CS2Servers.Updater.exe`: `47b51bb8dc39a8bafef1fcb84f18e9dbc3014b5652634a5f2a471b506e7f877f`
- **Compatibilidade de atualização:**
  - Permite instalação direta sobre versões anteriores do CS2 Servers V2 na mesma pasta (sem exigir pasta vazia; `DirExistsWarning=no`).
  - Preserva instâncias, perfis, configurações, plugins instalados, mapas, integrações Dotrak, IDs, tokens DPAPI, histórico, automações, RCON e recuperação automática em `%LOCALAPPDATA%\CS2Servers\V2`.
  - Não interrompe processos `cs2.exe` ativos (`CloseApplications=no`).
  - Snapshot de rollback automático dos executáveis antes de aplicar a atualização.
  - Zero ficheiros `.pdb` e zero caminhos locais de desenvolvimento na publicação.

## Validação executada

- **Compilação `Release -warnaserror` (.NET 10):** `0` avisos, `0` erros.
- **Suíte completa de testes (`CS2Servers.sln`):** **`464/464` aprovados** (`0` falhas, `0` ignorados):
  - `CS2Servers.Core.Tests`: `271/271`
  - `CS2Servers.Desktop.Tests`: `152/152`
  - `CS2Servers.Worker.Tests`: `28/28`
  - `CS2Servers.Updater.Tests`: `13/13`
- **Backend Dotrak (commit `5647852`):** `typecheck` OK, `304` testes (`301` aprovados, `0` falhas, `3` ignorados), `build` OK, publicado em produção (`https://mixcs2.pt` e `https://api.mixcs2.pt`) com Passenger reiniciado e validação somente leitura para o servidor `1177`.

## Como atualizar sem perda de dados

1. Pare apenas o Worker autónomo (em **Configurações → Autonomia**, preservando os servidores CS2 ativos se desejar) e feche a janela do gestor.
2. Execute `CS2Servers-v2.2.15-win-x64-setup.exe` sobre a mesma pasta onde o CS2 Servers V2 já está instalado.
3. Confirme a atualização (`v2.2.14` → `v2.2.15`). Todos os dados em `%LOCALAPPDATA%\CS2Servers\V2` são preservados.
4. Reabra o CS2 Servers V2 e inicie novamente o Worker. O Retake Automático permanecerá **desativado** até ativação manual por instância.

## Como ativar o Retake Automático numa instância

1. Abra **Integrações** e edite a integração **Dotrak**.
2. Na tabela de 3 colunas, localize a instância pretendida (com ID Dotrak de 4 dígitos `1000–9999`) e clique no switch/configuração de **Retake automático**.
3. Confirme o mapa inicial, hostname, motor (`NativeCs2Retakes` recomendado), nome do plugin `Brics` e tempos de espera/confirmação.
4. Guarde após a validação automática confirmar todos os pré-requisitos (base CS2, ID Dotrak, isolamento de plugins e `gamemode_retakecasual.cfg`).
