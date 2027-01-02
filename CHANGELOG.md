# Changelog — CS2 Servers V2

## [2.2.16] — 2027-01-02 (Pronta para aprovação; sem instalador/commit)

### Decisão de arquitetura
- **Retake automático retirado do gestor:** toda a automação de Retake, monitorização de capitães, polling de `/reservations`, overlays temporários e alternância automática do `BricsPlugin` introduzidos na `v2.2.15` foram seletivamente removidos. O gestor regressa funcionalmente à base estável **`v2.2.14`** (respeitando exclusivamente os modos configurados manualmente pelo utilizador). A lógica futura de Retake será desenvolvida separadamente no `BricsPlugin`.
- **Backup de segurança:** branch local `backup/v2.2.15-pre-pivot` criado em `d906f65` antes da reversão seletiva. Todas as correções independentes de reconhecimento de plugins (`v2.2.12`) e `RedirectionGuard` (`v2.2.13`) foram preservadas integralmente.

### Adicionado
- **Integração nativa `MixCS2.pt`:**
  - Site `MixCS2.pt` predefinido e visível automaticamente mesmo em instalações novas (`https://api.mixcs2.pt/api/integrations/cs2-servers`, `instalacao-principal`, heartbeat `60 s`, expiração `180 s`).
  - Migração automática de registos existentes `"Dotrak"` → `"MixCS2.pt"` sem duplicação, preservando credenciais DPAPI, `InstallationId`, sequências e mapeamentos.
  - Provisionamento privado único via `SiteCredentialProvisioningService` (`mixcs2-provision.json` ignorado no Git / `CS2SERVERS_MIXCS2_PROVISION_TOKEN`), sem tokens no código, DLLs, executáveis ou instalador.
  - Catálogo de 10 mensagens amigáveis em português (`SiteIntegrationErrorCatalog`), incluindo botão **`Abrir Painel DEV`** (`https://mixcs2.pt/dev`) para `SERVER_ARCHIVED`.
  - Modal **Configurações da integração** (`SiteIntegrationAdvancedDialog`), validação de token via `/health` antes de substituir credenciais DPAPI e bloqueio de envio automático de token ao alterar a URL da API.
  - Nova página **Integrações** simplificada em 3 áreas: card horizontal compacto MixCS2.pt, tabela inline editável de servidores (ID `1000–9999`, switch individual, `Guardar alterações` contextual) e histórico recolhível agrupado (5 eventos recentes).
- **Reformulação e deduplicação das notificações:**
  - `NotificationCenterService` atualizado para `SchemaVersion = 2` com chaves estáveis por categoria/origem/instância/integração/código de erro.
  - Deduplicação contínua (sem corte de 5 min) de alertas e erros recorrentes (ex.: `203` repetições de `SERVER_ARCHIVED` = `1` notificação, contador `× 203`, `1` item no sino e `1` popup/som).
  - Preservação do estado `IsRead` entre repetições e resolução automática ao confirmar recuperação (`ResolveByKeyAsync` / `ResolveByPrefixAsync`).
  - Ação `Limpar resolvidas`, contadores separados (**não lidas** e **problemas ativos**) e filtros horizontais **`[Todas]` `[Não lidas]` `[Ativas]` `[Resolvidas]`**.
  - Migração idempotente de notificações legadas com backup automático (`notifications.pre-v2.2.16.bak.json`).
- **Migração segura `v2.2.15 → v2.2.16`:**
  - `LegacyRetakeCleanupService` cria backup em `migrations\backup-v2.2.15-<data>\`, remove apenas ficheiros obsoletos (`automatic-retake.json*`), preserva `instances.json`/plugins/DPAPI e nunca interrompe processos `cs2.exe` ativos (emite apenas notificação informativa resolvida no próximo arranque seguro).

### Removido (da `v2.2.15`)
- `AutomaticRetakeContracts.cs`, pasta `src/CS2Servers.Core/Retake/`, `RetakeInstanceConfigDialog.cs`, `RetakeHistoryDialog.cs`, eventos/comandos IPC exclusivos de Retake, overlays em `ServerConfigGenerator.cs`/`InstanceLifecycleManager.cs`, filtro de exclusão em `InstancePluginRuntimeMaterializer.cs` e testes/capturas exclusivos de Retake.

### Alterado
- Versão atualizada para **`2.2.16`** (`2.2.16.0`) em `Directory.Build.props`, `AppMetadata.cs`, `installer/CS2ServersV2.iss` e `scripts/build-release.ps1`.

---

## [2.2.15] — 2027-01-02 (Retirada — substituída pela `v2.2.16`)
- Versão experimental com Retake automático no gestor (commit `d906f65`, preservado na branch local `backup/v2.2.15-pre-pivot`). Abandonada por decisão de arquitetura.

## [2.2.14] — 2027-01-01
- Base estável anterior (commit `2a2d992`): reconciliação automática de sequência `STALE_STATE` com o Dotrak, persistência atómica `WriteThrough` + `.bak`, lock entre processos e UI de recuperação.
