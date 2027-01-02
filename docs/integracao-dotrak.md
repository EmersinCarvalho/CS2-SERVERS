# Integração nativa com o MixCS2.pt / Dotrak (`v2.2.16`)

[Voltar ao índice](README.md) · [Voltar ao projeto](../README.md) · [Entrega `v2.2.16`](entrega-v2.2.16.md) · [ID único de 4 dígitos (`1000–9999`)](integracao-dotrak-id-4-digitos.md) · [Manual e Automático](servidores-manual-automatico-dotrak.md)

Este documento descreve a integração nativa simplificada e a sincronização automática 24/7 entre o **CS2 Servers V2** (`CS2Servers.Worker` + página **Integrações** no Desktop) e o **MixCS2.pt / Dotrak** (`C:\Users\EmersonPc\Documents\GitHub\dotrak`).

> **Nota de arquitetura (`v2.2.16`):** a automação experimental de **Retake automático** (`v2.2.15`) foi retirada do gestor. O CS2 Servers V2 **não** consulta `/reservations`, não monitoriza capitães e não altera modos nem plugins com base em salas do site.

## Configuração predefinida nativa (`MixCS2.pt`)

Mesmo numa instalação nova, o **MixCS2.pt** aparece automaticamente na página **Integrações**:

- **Nome:** `MixCS2.pt`
- **URL:** `https://api.mixcs2.pt/api/integrations/cs2-servers`
- **ID da instalação predefinido:** `instalacao-principal`
- **Intervalo de heartbeat:** `60 s` (expiração no site: `180 s`)

O utilizador precisa apenas de ativar o switch **Ativar integração**, introduzir o **ID Dotrak** (`1000–9999`) na linha de cada servidor e clicar em **Guardar alterações**.

## Provisionamento privado de credenciais (computadores novos)

Nenhum token real é incluído no código, DLLs, executáveis ou instalador público. As credenciais são sempre guardadas com **Windows DPAPI (`CurrentUser`)** em `site-integrations.secrets.protected`.

Para provisionar um computador novo sem pedir ao utilizador que introduza o token manualmente:
1. Colocar um ficheiro privado único `mixcs2-provision.json` (ignorado no Git) em `%ProgramData%\CS2Servers\V2\mixcs2-provision.json` ou na pasta do executável:
   ```json
   {
     "token": "<token-bearer-privado>",
     "installation_id": "instalacao-principal",
     "delete_after_import": true
   }
   ```
   *(Alternativa única por ambiente: `CS2SERVERS_MIXCS2_PROVISION_TOKEN` e opcionalmente `CS2SERVERS_MIXCS2_INSTALLATION_ID`.)*
2. Na primeira inicialização, o gestor importa o token para DPAPI `CurrentUser` e remove o ficheiro quando `delete_after_import` for `true`.
3. Instalações existentes com registo `"Dotrak"` são automaticamente apresentadas como **`MixCS2.pt`** mantendo intactos o token DPAPI, `InstallationId`, sequências e mapeamentos.
4. Para alterar o token posteriormente, usar **Configurações da integração (`⚙`) → Alterar token**: o gestor valida a ligação via `/health` antes de substituir a credencial e **nunca** envia a credencial antiga caso a URL seja alterada.

## Mensagens de erro específicas (`SiteIntegrationErrorCatalog`)

| Código da API | Mensagem apresentada na UI |
| --- | --- |
| `SERVER_ARCHIVED` | *Este servidor está arquivado no MixCS2.pt. Desarquiva-o no Painel DEV para voltar a sincronizar.* (+ botão **Abrir Painel DEV** → `https://mixcs2.pt/dev`) |
| `SERVER_DISASSOCIATED` | *Este ID já não está associado a um servidor ativo.* |
| `UNKNOWN_SERVER_ID` | *O ID introduzido não existe no MixCS2.pt.* |
| `INVALID_SERVER_ID` | *Introduz um ID válido de quatro dígitos.* |
| `ENDPOINT_CONFLICT` | *Este endereço e porta já estão associados a outro servidor.* |
| `SERVER_NOT_AUTOMATIC` | *Este servidor não está configurado para sincronização automática no site.* |
| `INVALID_TOKEN` / `401` | *Não foi possível autenticar a integração. Verifica as credenciais nas configurações avançadas.* |
| `INVALID_INSTALLATION_ID` | *A identificação desta instalação não é válida.* |
| `SERVER_NOT_AUTHORIZED` / `403` | *Esta instalação não possui autorização para sincronizar este servidor.* |
| `STALE_STATE` | *A sincronização está a recuperar um estado anterior.* |

Códigos HTTP e payloads brutos ficam reservados exclusivamente ao painel **Diagnóstico técnico**.

## Suporte a múltiplos computadores

Cada computador mantém o seu próprio `site-integrations.json`, credencial DPAPI, sequências monotónicas e heartbeats independentes, podendo partilhar o mesmo IP público desde que utilize portas e IDs Dotrak distintos (ex.: PC1 `1177:27016`, PC2 `7633:27015`).

## Arquitetura e fluxo 24/7

```text
CS2Servers.Worker (motor autónomo, sem depender da janela WPF)
  ├─ PublicIpDiscoveryService (consulta controlada IPv4 público, cache 5 min)
  ├─ SiteIntegrationStore (site-integrations.json + site-integrations.secrets.protected via DPAPI CurrentUser)
  └─ SiteIntegrationSyncService (debounce 1,5 s, heartbeat 60 s, dedup, backoff exponencial limitado)
        │  HTTPS + Bearer + X-CS2-Installation-Id
        ▼
dotrak/backend (/api/integrations/cs2-servers/health e /sync)
        │  UPDATE servidores (anti-replay por sequence/observed_at_utc, preserva manutencao)
        ▼
dotrak/frontend (Servers.tsx — GET /api/servers a cada 30 s, expiração após 180 s → Desatualizado)
```

- Quando o **Worker** está ativo, as alterações de IP público e de estado das instâncias (`Ready` / `ProcessCreated` / `Stopped` / `Failed`) são enviadas mesmo com a janela do **CS2 Servers V2** completamente fechada.
- Quando o **Worker** não está ativo (modo local no Desktop), a página **Integrações** continua acessível para consultar/editar configurações e testar ligações manuais, mas indica explicitamente que o **Worker 24/7** está offline e não executa envios contínuos em segundo plano.

## Contrato de API v1

- **Endpoints:**
  - `GET /api/integrations/cs2-servers/health` — valida ligação HTTPS, autenticação e devolve `contract_version`, `server_time_utc`, `heartbeat_timeout_seconds` (`180`), `known_server_ids`, `max_accepted_sequence` e `servers` (estritamente filtrados para servidores sem instalação vinculada ou pertencentes à instalação autenticada).
  - `POST /api/integrations/cs2-servers/sync` — recebe o lote com `contract_version: 1`, `installation_id`, `sent_at_utc`, `sequence` (monotónico por site), `dry_run` e lista de `instances`.
- **Cabeçalhos obrigatórios:**
  - `Authorization: Bearer <token>`
  - `X-CS2-Installation-Id: <installation_id>`
- **Rejeições e anti-replay:**
  - HTTP simples sem TLS: `426 Upgrade Required` (também bloqueado no cliente V2).
  - Credencial ausente/inválida: `401` / `403`.
  - Payload inválido: `422 Validation Error`.
  - Estado antigo (`sequence` menor ou `observed_at_utc` anterior): classificado como `STALE_STATE` sem regredir dados atuais, diferenciando `stale_reason` (`sequence`, `observed_at` ou `sequence_and_observed_at`). O servidor só devolve `server_sequence`, `expected_min_sequence` e `server_installation_id` quando o registo pertence à mesma instalação autenticada.
  - Em `stale_reason == "sequence"`, o Worker reconcilia automaticamente via `GET /health` e reenvia 1 vez com a sequência atualizada. Em `observed_at`, nunca falsifica timestamps para forçar sobrescrita.
- **Heartbeat e expiração:**
  - Envio periódico padrão: **`60 s`** (configurável entre `15` e `300 s`).
  - Expiração no Dotrak: **`180 s`** sem confirmação (`CS2_SERVERS_HEARTBEAT_TIMEOUT_SECONDS=180`). Após expirar, o Dotrak apresenta **`Desatualizado`** e desativa o botão **Conectar** (`connectEnabled: false`).

## Página Integrações no CS2 Servers V2

Acesso direto na barra lateral em **GESTÃO → Integrações** (largura total, painel global direito oculto):

- **Barra global:** estado real do **Worker 24/7**, IPv4 público atual (ou último IP válido preservado em falha transitória) e nota de acessibilidade externa.
- **Cartão Dotrak (inicial e configurado):** permite configurar, editar, pausar/retomar, remover, **Testar ligação** (`/health` + `dry_run` em `/sync`), **Sincronizar agora** e **Recuperar sincronização**.
- **Diagnóstico de sincronização por site:** apresenta **Última sequência enviada**, **Última sequência aceite pelo site**, **Última confirmação real**, **Próximo heartbeat** e **Motivo detalhado da falha**.
- **Modal `SiteIntegrationDialog`:** URL HTTPS, ID de instalação, credencial Bearer em `PasswordBox` (nunca repovoada ao editar), regra de saúde, intervalo de heartbeat (`15–300 s`) e tabela de associação `instância V2 ↔ ID no Dotrak`.
- **Detalhes por site:** estado enviado por instância (`IP:porta`, `Processo`, `CS2 pronto`, `Externo`, última confirmação e erro) e histórico resumido (máximo `100` registos por site).

## Regras de saúde (sem falsos positivos)

O `SiteIntegrationSyncService.EvaluateInstanceHealth` separa quatro sinais distintos:

1. **Worker online:** indica apenas que o gestor está a comunicar.
2. **Processo iniciado (`ProcessCreated`):** publica `starting` (**A iniciar**).
3. **CS2 pronto (`Ready`) + IPv4 público válido:**
   - Modo padrão (`RequireCs2ReadyAndPublicIp`): publica `online` (**Online**), indicando `external_reachability: unverified` quando não há sonda externa.
   - Modo estrito (`RequireExternalReachabilityConfirmed`): publica `unconfirmed` (**Indisponível**) enquanto não houver confirmação externa pela Internet.
4. **IP indisponível ou CGNAT provável:** publica `unconfirmed`, nunca inventando `confirmed`.

- Falhas transitórias na consulta do IP público **não** apagam o último IP válido conhecido.
- Paragem, falha/crash ou conflito externo publicam `offline` mantendo o último IP válido no Dotrak.

## Segurança das credenciais e resiliência

- Credenciais guardadas exclusivamente em `site-integrations.secrets.protected` com **Windows DPAPI (`CurrentUser`)**.
- O ficheiro `site-integrations.secrets.protected` **não** é incluído nos backups portáteis (`BackupService.cs`).
- `SensitiveDataSanitizer` e o serviço de sincronização ocultam tokens Bearer, `site_token`, `sync_token` e `x-cs2-installation-id` em logs, histórico, erros, alertas e DTOs.
- Em falha de rede (`503`/timeout), o serviço aplica **backoff exponencial limitado** (`10 → 20 → 40 → 80 → 160 → 300 s`, alerta após `5` falhas consecutivas rápidas) e deduplica envios idênticos entre heartbeats.
- Múltiplos sites são isolados: uma falha num site não impede a sincronização de outro.

## Ficheiros principais

- Contratos: [SiteIntegrationContracts.cs](../src/CS2Servers.Contracts/SiteIntegrationContracts.cs) · [IpcContracts.cs](../src/CS2Servers.Contracts/IpcContracts.cs)
- Core: [SiteIntegrationStore.cs](../src/CS2Servers.Core/Integrations/SiteIntegrationStore.cs) · [PublicIpDiscoveryService.cs](../src/CS2Servers.Core/Integrations/PublicIpDiscoveryService.cs) · [SiteIntegrationSyncService.cs](../src/CS2Servers.Core/Integrations/SiteIntegrationSyncService.cs) · [SensitiveDataSanitizer.cs](../src/CS2Servers.Core/Notifications/SensitiveDataSanitizer.cs)
- Worker / IPC: [WorkerRuntimeEngine.cs](../src/CS2Servers.Worker/WorkerRuntimeEngine.cs) · [NamedPipeIpcServer.cs](../src/CS2Servers.Worker/Ipc/NamedPipeIpcServer.cs) · [WorkerBridgeService.cs](../src/CS2Servers.Desktop/Services/WorkerBridgeService.cs)
- Desktop UI: [IntegrationsView.xaml](../src/CS2Servers.Desktop/Views/IntegrationsView.xaml) · [IntegrationsView.xaml.cs](../src/CS2Servers.Desktop/Views/IntegrationsView.xaml.cs) · [SiteIntegrationDialog.cs](../src/CS2Servers.Desktop/SiteIntegrationDialog.cs)
- Testes: [SiteIntegrationTests.cs](../tests/CS2Servers.Core.Tests/SiteIntegrationTests.cs) · [WorkerSiteIntegrationTests.cs](../tests/CS2Servers.Worker.Tests/WorkerSiteIntegrationTests.cs) · [IntegrationsViewUiTests.cs](../tests/CS2Servers.Desktop.Tests/IntegrationsViewUiTests.cs)

## Versão instalável atual (`v2.2.16`)

- **Notas de entrega e artefactos:** ver [Entrega `v2.2.16`](entrega-v2.2.16.md) e `artifacts/releases/v2.2.16/` (`CS2Servers-v2.2.16-win-x64-setup.exe`, `CS2Servers-v2.2.16-win-x64-portable.zip` e `SHA256SUMS.txt`).

## Versão instalável anterior (`v2.2.14`)

- **Instalador:** [CS2Servers-v2.2.14-win-x64-setup.exe](../artifacts/releases/v2.2.14/CS2Servers-v2.2.14-win-x64-setup.exe) (`94 205 486` bytes, SHA-256 `264ae183b79fa77fa55856c99cee3d6a17d1710c09b2bcfb9e6e258abec15097`).
- **Novidades principais:** persistência atómica + `.bak` + floor monotónico em `SiteIntegrationStore`, lock inter-processo `site-sync.owner.lock`, reconciliação autenticada via `GET /health` isolada por instalação (`dotrak` commit `e0f5a39`), recuperação automática perante `stale_reason == "sequence"`, diagnóstico completo na UI e botão **Recuperar sincronização**. Ver [Entrega `v2.2.14`](entrega-v2.2.14.md).

## Versão instalável anterior (`v2.2.11`)

- **Instalador:** [CS2Servers-v2.2.11-win-x64-setup.exe](../artifacts/releases/v2.2.11/CS2Servers-v2.2.11-win-x64-setup.exe) (`94 067 007` bytes, SHA-256 `2f2cc000d00736e0378f9a43701896a7da3c339dfd28882d5fd8c3b1a673849b`).
- **Novidade visual:** histórico resumido compacto (**máx. 5 eventos**, agrupamento de heartbeats consecutivos bem-sucedidos, promoção de mudanças para `Alteração`, modal virtualizado **Ver histórico completo** e layout responsivo em `800×600` e `1366×768`). Ver [Entrega `v2.2.11`](entrega-v2.2.11.md).
- **Compatibilidade Manual/Automático (`2bb2b38`):** colunas `integration_id`, `tipo`, `arquivado`, `arquivado_em` já aplicadas em `mixcspt_dotrak` e frontend `2bb2b38` ativo em `https://mixcs2.pt/`; o instalador não força migração de dados.

## Versão instalável anterior (`v2.2.10`)

- **Versão:** `2.2.10` (`2.2.10.0`) com paridade confirmada em Desktop, Worker, Updater, instalador Inno Setup e **Sobre**.
- **Instalador:** [CS2Servers-v2.2.10-win-x64-setup.exe](../artifacts/releases/v2.2.10/CS2Servers-v2.2.10-win-x64-setup.exe) (`94 067 689` bytes).
- **SHA-256:** `2750ca0f83c61fe428befebf67ce9c92bc56f99178ef75cfc333336254416005` ([SHA256SUMS.txt](../artifacts/releases/v2.2.10/SHA256SUMS.txt)).
- **Ensaios do instalador em pastas descartáveis (`CS2SERVERS_V2_DATA_DIR` isolado):**
  - Instalação `v2.2.9` → atualização `v2.2.9 → v2.2.10` na mesma pasta: código `0`, os 3 executáveis em `2.2.10.0` e dados preservados.
  - Desinstalação (`0`) → reinstalação `v2.2.10` na mesma pasta: código `0`, os 3 executáveis em `2.2.10.0` e dados preservados.
  - Abertura isolada de `CS2Servers.Desktop.exe` (`CS2SERVERS_DISABLE_WORKER=1`): ativo e estável.
  - Nota: a instalação real do utilizador em `%LOCALAPPDATA%\Programs\CS2 Servers V2` permanece em **`2.2.9.0`** (intocada) até o utilizador executar o instalador `v2.2.10`. A limpeza do desinstalador final da pasta temporária devolveu código `1` por mutex/handle ainda em libertação logo após fechar a app de teste; a pasta temporária foi removida (`TEMP_REMAINING=0`).

## Correspondência real encontrada (aguarda confirmação do utilizador)

Sem alterar nem o perfil real `%LOCALAPPDATA%\CS2Servers\V2` nem os servidores públicos do Dotrak, foram inventariados apenas metadados não sensíveis:

- **Instâncias no perfil real V2:**
  - `server-2b67eb61538f` — `Meu Servidor CS2` (`:27019`, `de_mirage`)
  - `server-71070503d9d8` — `Meu Servidor CS2` (`:27015`, `de_mirage`)
- **Registos reais na tabela `mixcspt_dotrak.servidores` (não existem linhas de laboratório dedicadas):**
  - `id=1`: `FR` (`brics.ggwp.cc:25020`, `offline`, `ativo=0`)
  - `id=2`: `SERVER#3` (`2.80.83.29:27016`, `online`, `ativo=1`)
  - `id=3`: `SERVER#3` (`82.155.73.190:27016`, `manutencao`, `ativo=0`)

## Validação realizada (separação estrita)

### Validado em produção real (`mixcs2.pt` / `api.mixcs2.pt`)
- Backup pré-migration guardado em `%LOCALAPPDATA%\CS2Servers\dotrak-backups\servidores-pre-migration-20261227.json` (`3` registos, DDL e índices).
- Migration `20261227_01_servidores_sync.up.sql` aplicada em `mixcspt_dotrak` (`10.6.28-MariaDB-cll-lve`): `13` colunas `sync_*` + índice `idx_servidores_sync_heartbeat`; os `3` registos reais permaneceram intactos e `DevRepository.listServers()` / `formatPublicServer()` leram todos sem erros.
- Implantação efetuada via GitHub Actions (`.github/workflows/deploy.yml`, commit `6de304608821249fa90628cc55ebf3e94fcbb878`):
  - `GET https://mixcs2.pt/` → `200`, bundle `/assets/index-BsQAbL9L-6de304608821.js`.
  - `GET https://api.mixcs2.pt/api/integrations/cs2-servers/health` (sem credencial) → **`401 UNAUTHORIZED`**.
  - `POST https://api.mixcs2.pt/api/integrations/cs2-servers/sync` (sem credencial) → **`401 UNAUTHORIZED`**.
  - `GET http://api.mixcs2.pt/api/integrations/cs2-servers/health` (HTTP simples) → **`426 HTTPS_REQUIRED`**.

### Validado apenas em ambiente isolado
- Compilação `CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros**.
- Suíte completa `CS2-SERVERS`: **`409/409` aprovados** (`233/233` Core, `136/136` Desktop, `27/27` Worker, `13/13` Updater).
- `dotrak`: `npm run typecheck` OK, `npm run build` OK, `npm --workspace backend test` → **`221/222` aprovados** (`0` falhas, `1` teste MySQL opcional ignorado), incluindo `cs2ServersSync.test.ts` (**`3/3`**).
- Ensaio E2E real entre `CS2Servers.Worker` (.NET 10) e `dotrak/backend` (Express HTTPS em memória com certificado TLS efémero): **7/7 cenários aprovados** (2 instâncias online `27115`/`27125` + `buildCs2ConnectUrl`, troca de IP `198.51.100.10 → 203.0.113.42`, paragem individual preservando IP, fecho do Worker + `> 180 s` → `Desatualizado` e `connectEnabled: false`, outage `503` + recuperação, `401` sem fuga do token, `426` HTTP simples e `422` payload inválido).
- Atualização `v2.2.9 → v2.2.10` e desinstalação/reinstalação `v2.2.10` na mesma pasta descartável.

## Reversão (Rollback)

- **No CS2 Servers V2:**
  1. Para suspender envios imediatamente sem remover a configuração, abrir **Integrações → Dotrak → Pausar** (ou remover a integração para apagar também a credencial DPAPI em `site-integrations.secrets.protected`).
  2. Se for necessário voltar à versão anterior do gestor, fechar a app/Worker e executar o instalador preservado [CS2Servers-v2.2.9-win-x64-setup.exe](../artifacts/releases/v2.2.9/CS2Servers-v2.2.9-win-x64-setup.exe). Os dados em `%LOCALAPPDATA%\CS2Servers\V2` são preservados.
- **No Dotrak:** consultar o runbook completo em `dotrak/docs/integracao-cs2-servers.md` (`git revert 6de3046 && git push origin main`, limpeza de `CS2_SERVERS_SYNC_TOKENS` no `.env` do cPanel + `tmp/restart.txt` e `20261227_01_servidores_sync.down.sql`).

## Pendente para ativação real (NÃO sincronizado em produção ainda)

> **Estado atual:** a infraestrutura está publicada e protegida (`401`/`426`), mas o Dotrak **ainda não está sincronizado** automaticamente em produção porque faltam passos externos/de confirmação:

1. **Segredo no cPanel (`api.mixcs2.pt`):** o `deploy.yml` exclui `.env` e esta máquina não tem acesso SSH/cPanel/FTPS ao servidor de produção. Criar um token longo aleatório e adicionar ao `.env` do backend no cPanel:
   - `CS2_SERVERS_SYNC_TOKENS={"<installation_id>":"<token-aleatorio>"}`
   - `CS2_SERVERS_HEARTBEAT_TIMEOUT_SECONDS=180`
   - Reiniciar a aplicação Passenger (`tmp/restart.txt`).
2. **Instalar a `v2.2.10`:** executar `CS2Servers-v2.2.10-win-x64-setup.exe` sobre `%LOCALAPPDATA%\Programs\CS2 Servers V2` (com a app/Worker fechados) para atualizar da `2.2.9.0`.
3. **Configurar em Integrações → Dotrak:** inserir `https://api.mixcs2.pt/api/integrations/cs2-servers`, o mesmo `<installation_id>` e token Bearer (armazenado via DPAPI `CurrentUser`), e associar explicitamente as instâncias aos IDs reais confirmados da tabela `servidores`.
4. **Validação real em produção (por ordem):** **Testar ligação** → **Sincronizar agora** → mudança de IP controlada → servidor online → paragem de instância de laboratório → expiração após `> 180 s` sem heartbeat. Como não há registo de laboratório dedicado na tabela `servidores` de produção, validar apenas sem desligar servidores com jogadores ativos.
