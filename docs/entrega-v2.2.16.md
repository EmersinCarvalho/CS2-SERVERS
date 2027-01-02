# Entrega `v2.2.16` — Regresso à base `v2.2.14`, Integração Nativa MixCS2.pt e Deduplicação de Notificações

[Voltar ao índice](README.md) · [Changelog](../CHANGELOG.md) · [Integração MixCS2.pt](integracao-dotrak.md) · [Notificações](notificacoes.md)

> **Estado:** publicação oficial da versão **`v2.2.16`** aprovada e executada. Os artefactos definitivos encontram-se em `artifacts/releases/v2.2.16/`.

---

## 1. Decisão de Arquitetura

A versão **`v2.2.15`** (commit `d906f65`, preservado na branch local `backup/v2.2.15-pre-pivot`) introduziu o **Retake automático** no gestor. Por decisão de arquitetura, essa abordagem foi **abandonada no CS2 Servers V2**; a implementação futura do sistema de Retake será feita diretamente no **`BricsPlugin`**, numa etapa independente.

O CS2 Servers V2 **`v2.2.16`** regressa funcionalmente à base estável **`v2.2.14`** (commit `2a2d992`) acrescentando exclusivamente:
1. **Integração nativa e simplificada com o `MixCS2.pt`.**
2. **Reformulação e deduplicação inteligente do sistema de notificações.**

---

## 2. Comparação com a `v2.2.14`

- **Base funcional idêntica à `v2.2.14`**, preservando ainda todas as correções independentes de reconhecimento de plugins (`v2.2.12`) e `RedirectionGuard` (`v2.2.13`).
- **Acréscimo 1:** configuração nativa `MixCS2.pt`, provisionamento privado único (sem tokens no código), tabela inline de associação de servidores, modal de configurações avançadas (`⚙`) e catálogo de 10 mensagens de erro específicas em português (incluindo botão **Abrir Painel DEV** para `SERVER_ARCHIVED`).
- **Acréscimo 2:** `NotificationCenterService` `SchemaVersion = 2` com deduplicação persistente (`× 203`), preservação do estado de leitura, resolução automática, filtro horizontal **`[Todas]` `[Não lidas]` `[Ativas]` `[Resolvidas]`**, **`Limpar resolvidas`** e limpeza idempotente de duplicados legados.

---

## 3. Funcionalidades Removidas da `v2.2.15`

- Motor de Retake automático, monitorização de capitães e consulta periódica ao endpoint `/reservations`.
- Alternância automática Retake ↔ Casual e ativação/desativação automática do `BricsPlugin`.
- Reinícios e contagens regressivas associadas à criação de partidas no Dotrak.
- Overlays temporários de arranque, perfis/estados/histórico/eventos e comandos IPC exclusivos de Retake.
- Indicadores visuais de Retake em `IntegrationsView` e colunas Retake em `SiteIntegrationDialog`.

> **Nota sobre o Dotrak:** o repositório `dotrak` **não** foi modificado; qualquer endpoint existente de reservas permanece intacto para reutilização futura pelo `BricsPlugin`.

---

## 4. Funcionalidades Preservadas

Integração normal com Dotrak/MixCS2.pt, heartbeats (`60 s`), expiração (`180 s`), estado online/offline, IP público, portas, jogadores, mapa, reconciliação `STALE_STATE`, persistência atómica `.bak` e locks entre processos, **Worker 24/7**, gestão de plugins por instância (`+css_basepath` e NTFS Junctions), RCON, automações, recuperação de crashes, backups/restauração, histórico unificado, atualizador e todas as correções `v2.2.12`/`v2.2.13`.

---

## 5. Ficheiros Criados, Modificados e Removidos

**Criados:**
- `src/CS2Servers.Core/Autonomous/LegacyRetakeCleanupService.cs`
- `src/CS2Servers.Core/Integrations/MixCs2Defaults.cs`
- `src/CS2Servers.Core/Integrations/SiteIntegrationErrorCatalog.cs`
- `src/CS2Servers.Core/Integrations/SiteCredentialProvisioningService.cs`
- `src/CS2Servers.Desktop/SiteIntegrationAdvancedDialog.cs`
- `tests/CS2Servers.Core.Tests/V2216MixCs2AndNotificationsTests.cs`
- `tests/CS2Servers.Desktop.Tests/V2216VisualScreenshotsTests.cs`
- `CHANGELOG.md`, `docs/notificacoes.md`, `docs/entrega-v2.2.16.md` e `docs/assets/v2.2.16/*.png` (10 capturas).

**Modificados:**
- `Directory.Build.props`, `src/CS2Servers.Core/AppMetadata.cs`, `installer/CS2ServersV2.iss`, `scripts/build-release.ps1`, `.gitignore`
- `src/CS2Servers.Contracts/IpcContracts.cs`, `SiteIntegrationContracts.cs`, `GovernanceContracts.cs`
- `src/CS2Servers.Core/Extensions/InstancePluginRuntimeMaterializer.cs` (removido apenas o filtro Retake; preservados os fixes `v2.2.12`/`v2.2.13`)
- `src/CS2Servers.Core/Operations/InstanceLifecycleManager.cs`, `ServerConfigGenerator.cs` (restaurado de `2a2d992`)
- `src/CS2Servers.Core/Notifications/NotificationCenterService.cs`, `UnifiedHistoryService.cs`
- `src/CS2Servers.Core/Integrations/SiteIntegrationStore.cs`, `SiteIntegrationSyncService.cs`
- `src/CS2Servers.Worker/WorkerRuntimeEngine.cs`, `Ipc/NamedPipeIpcServer.cs`
- `src/CS2Servers.Desktop/Services/WorkerBridgeService.cs`, `ProfileActions.cs`, `SiteIntegrationDialog.cs` (restaurado de `2a2d992`)
- `src/CS2Servers.Desktop/Views/IntegrationsView.xaml`, `IntegrationsView.xaml.cs`, `NotificationCenterView.xaml`, `NotificationCenterView.xaml.cs`
- `tests/CS2Servers.Core.Tests/SiteIntegrationTests.cs`, `Stage14MetadataTests.cs`
- `tests/CS2Servers.Worker.Tests/WorkerSiteIntegrationTests.cs`
- `tests/CS2Servers.Desktop.Tests/IntegrationsViewUiTests.cs`, `Stage156ReleaseTests.cs`, `Stage167CVisualIntegrationTests.cs`
- `README.md`, `docs/README.md`, `docs/integracao-dotrak.md`.

**Removidos:**
- `src/CS2Servers.Contracts/AutomaticRetakeContracts.cs`
- `src/CS2Servers.Core/Retake/` (6 ficheiros)
- `src/CS2Servers.Desktop/RetakeInstanceConfigDialog.cs`, `RetakeHistoryDialog.cs`
- `tests/CS2Servers.Core.Tests/AutomaticRetakeTests.cs`, `tests/CS2Servers.Worker.Tests/AutomaticRetakeWorkerTests.cs`, `tests/CS2Servers.Desktop.Tests/AutomaticRetakeUiTests.cs`
- `docs/retake-automatico.md`, `docs/assets/retake-automatico/`.

---

## 6. Estratégia de Migração (`v2.2.14` / `v2.2.15` → `v2.2.16`)

1. **Upgrade da `v2.2.14`:** registo `"Dotrak"` existente é migrado automaticamente para **`MixCS2.pt`**, preservando `Id`, token DPAPI, `InstallationId`, sequências e associações.
2. **Upgrade da `v2.2.15`:** `LegacyRetakeCleanupService` cria backup completo em `<perfil>\migrations\backup-v2.2.15-<timestamp>\`, remove `automatic-retake.json*` sem tocar em `instances.json`/plugins/DPAPI e **não interrompe** servidores ativos — caso uma instância ainda estivesse em perfil temporário Retake, apresenta uma única notificação informativa resolvida automaticamente no próximo arranque seguro.
3. **Notificações legadas:** `NotificationCenterService` (`SchemaVersion = 2`) faz backup em `notifications.pre-v2.2.16.bak.json`, agrupa duplicados equivalentes somando `OccurrenceCount` e recalcula o contador do sino de forma idempotente.
4. **Instalação nova:** o `MixCS2.pt` surge automaticamente com os padrões públicos (`Enabled = false`), pronto para provisionamento privado via `mixcs2-provision.json` (ver [docs/integracao-dotrak.md](integracao-dotrak.md)).

---

## 7. Resultados dos Testes e Compilação

Compilação Release (`-warnaserror`): **`0 Aviso(s), 0 Erro(s)`** em todos os 9 projetos.

| Suíte | Aprovados | Observações |
| --- | --- | --- |
| `CS2Servers.Core.Tests` | **274/274** | Inclui `V2216MixCs2AndNotificationsTests` (fresh install, upgrades `v2.2.14` & `v2.2.15`, provisionamento privado, catálogo 10 erros, guarda URL, 2 PCs mesmo IP, zero `/reservations`, deduplicação `× 203`, resolução automática, consolidação legada). |
| `CS2Servers.Desktop.Tests` | **148/148** | Inclui `IntegrationsViewUiTests`, `Stage167CVisualIntegrationTests`, 7 resoluções (`1920×1080` → `800×600`), 3 escalas DPI (`96/120/144`) e geração das 10 capturas PNG. |
| `CS2Servers.Worker.Tests` | **27/27** | Inclui `WorkerSiteIntegrationTests` e `OperationProfilesWorkerTests`. |
| `CS2Servers.Updater.Tests` | **13/13** | Sem regressões. |
| **Total** | **462/462** | **Zero regressões.** |

---

## 8. Capturas das Interfaces (`docs/assets/v2.2.16/`)

1. [01 — Integrações sem servidores associados](assets/v2.2.16/01-integracoes-sem-servidores.png)
2. [02 — Integrações com servidores associados](assets/v2.2.16/02-integracoes-com-servidores.png)
3. [03 — Edição direta do ID Dotrak (`Guardar alterações`)](assets/v2.2.16/03-integracoes-edicao-direta-id.png)
4. [04 — Configurações avançadas (`⚙`)](assets/v2.2.16/04-integracoes-configuracoes-avancadas.png)
5. [05 — Erro de servidor arquivado (`Abrir Painel DEV`)](assets/v2.2.16/05-integracoes-erro-servidor-arquivado.png)
6. [06 — Integração conectada](assets/v2.2.16/06-integracoes-conectada.png)
7. [07 — Integração degradada](assets/v2.2.16/07-integracoes-degradada.png)
8. [08 — Painel de notificações](assets/v2.2.16/08-notificacoes-painel.png)
9. [09 — Notificações agrupadas (`× 203`)](assets/v2.2.16/09-notificacoes-agrupadas-203x.png)
10. [10 — Notificações resolvidas](assets/v2.2.16/10-notificacoes-resolvidas.png)

---

## 9. Limitações Identificadas

- Computadores novos sem `mixcs2-provision.json` continuam a exigir introdução única do token em **Configurações avançadas (`⚙`)** (por segurança, nenhum token real é incluído em código ou instalador público).
- Os testes de integração foram executados com stubs HTTP/DPAPI isolados; nenhum servidor ativo nem `%LOCALAPPDATA%\CS2Servers\V2` real foi tocado.

---

## 10. Procedimento de Atualização e Rollback

- **Atualização:** após aprovação e geração do instalador `v2.2.16`, executar `CS2Servers-v2.2.16-win-x64-setup.exe` sobre a pasta existente (`v2.2.14` ou `v2.2.15`). Na primeira abertura, a migração automática cria os backups em `%LOCALAPPDATA%\CS2Servers\V2\migrations\` e `notifications.pre-v2.2.16.bak.json`.
- **Rollback de código:** o estado completo anterior da `v2.2.15` está preservado na branch local `backup/v2.2.15-pre-pivot` (`d906f65`) e a base `v2.2.14` em `2a2d992`.
- **Rollback de dados:** restaurar os ficheiros a partir de `%LOCALAPPDATA%\CS2Servers\V2\migrations\backup-v2.2.15-<data>\` e `notifications.pre-v2.2.16.bak.json`.
