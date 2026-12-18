# Etapa 16 — Gestão Autónoma 24/7, Plugins Inteligentes e Atualizações Automáticas (`v2.2.0`)

[Voltar ao índice de etapas](../README.md)

Esta etapa evolui o **CS2 Servers V2** para o marco arquitetural **`v2.2.0`**, transformando o gestor numa plataforma autónoma 24/7 com importação inteligente de plugins via GitHub, gestão de versões com quarentena/rollback, orquestrador central de manutenção, atualizações coordenadas de Base CS2/SteamCMD/frameworks/Workshop, trabalhador em segundo plano independente da interface gráfica e atualizador externo seguro.

> [!IMPORTANT]
> - **Preservação obrigatória:** permanecem intactos a V1 (`C:\CS2Manager`), as distribuições estáveis `v2.0.0` (`artifacts/releases/v2.0.0/`) e `v2.1.0` (`artifacts/releases/v2.1.0/`), o laboratório permanente, perfis DPAPI, mapas Workshop, frameworks, plugins e backups protegidos.
> - **Distribuição `v2.2.0` publicada:** instalador e pacote portátil verificados em `artifacts/releases/v2.2.0/`, preservando intactas as versões `v2.0.0` e `v2.1.0` e sem qualquer `git push` ou publicação externa automática.

---

## Arquitetura global prevista (`16.1`–`16.8`)

1. **Reutilização da base `CS2Servers.Core`:**
   - Locks de manutenção e leases de runtime de `Installation`, coordenação de instâncias de `InstanceLifecycleManager`, `RconService`, `AutomationSchedulerService`, `AutoRecoveryCoordinator`, `BackupService`, `FrameworkManagerService`, `PluginManagerService`, `MapCatalogService` e `SteamWorkshopService`.
2. **Funcionamento autónomo 24/7 (`CS2Servers.Worker` previsto na `16.5`):**
   - Separação em **3 projetos**: `CS2Servers.Core` (lógica, modelos e persistência atómica), `CS2Servers.Desktop` (cliente WPF V2.1 que comunica com o coordenador ativo) e `CS2Servers.Worker` (agente em segundo plano independente da UI).
   - **Identidade Windows e DPAPI:** porque `ProfileProtection` utiliza `Windows DPAPI CurrentUser`, executar o `Worker` sob a **mesma conta de utilizador Windows** (tarefa agendada / arranque com sessão ou serviço com conta do utilizador, evitando `LocalSystem` e privilégios administrativos desnecessários) garante leitura direta dos segredos sem enfraquecer a cifra nem expor credenciais.
   - **Comunicação IPC autenticada:** `Named Pipes` com ACLs restritivas ao SID do utilizador autenticado atual (`CurrentUser`) e protocolo de coordenação único que impede o `Worker` e a UI de executarem tarefas duplicadas sobre o mesmo perfil.
3. **Orquestrador central de manutenção (`16.3`–`16.4`):**
   - Coordena por base CS2 para impedir operações incompatíveis simultâneas (backup vs atualização de ficheiros, SteamCMD vs frameworks, recuperação automática durante janela de manutenção, rearranques durante patch).
   - Respeita políticas de janela horária, adiamento quando existem jogadores confirmados (sem nunca tratar falha de RCON ou contagem desconhecida como zero jogadores), avisos prévios (`10m`, `5m`, `1m`, `30s`) e persistência de estado para recuperação pós-reinício.
4. **Atualização do próprio gestor (`16.6`):**
   - Executada por atualizador separado fora do processo ativo, verificando versão, plataforma, manifesto, SHA-256 e assinatura/chave confiável autenticada; enquanto não existir canal autenticado assinado, mantém apenas verificação passiva sem auto-aplicação.
5. **Modelo de segurança:**
   - Rejeição de scripts/executáveis (`.bat`, `.cmd`, `.ps1`, `.exe`, `.msi`, `.vbs`, etc.) e código-fonte em pacotes de plugins, nunca clonar nem compilar repositórios externos automaticamente, anti-Zip Slip e anti-reparse points, backups automáticos, quarentena de versões falhadas e mitigação de risco de cadeia de abastecimento por padrão `Manual` (auto-update explícito apenas em repositórios autorizados).

---

## Subetapas da Etapa 16

| Subetapa | Escopo | Estado | Documento |
| --- | --- | --- | --- |
| **16.1** | Importação inteligente do GitHub (8 formatos, deteção web-app, dependências, metadados/histórico) e reformulação dos cards de plugins | **Concluída e validada em 17/12/2026** | [16.1 — Importação GitHub e cards de plugins](16.1-importacao-github-cards-plugins.md) |
| **16.2** | Atualizações automáticas periódicas dos plugins (`60 min`), quarentena de versões falhadas e rollback automático | **Concluída e validada em 17/12/2026** | [16.2 — Atualizações automáticas dos plugins](16.2-atualizacoes-automaticas-plugins.md) |
| **16.3** | Orquestrador central de manutenção, bloqueios por base, agrupamento de atualizações e idempotência | **Concluída e validada em 17/12/2026** | [16.3 — Orquestrador central de manutenção](16.3-orquestrador-manutencao.md) |
| **16.4** | Atualizações automáticas da Base CS2 (`15 min`), SteamCMD, frameworks (`Metamod`/`CSS`) e Workshop | **Concluída e validada em 17/12/2026** | [16.4 — Atualizações automáticas de componentes](16.4-atualizacoes-automaticas-componentes.md) · [Módulos](16.4-atualizacoes/README.md) |
| **16.5** | `CS2Servers.Worker` autónomo 24/7, IPC por Named Pipes com ACLs, `--watchdog` e retoma pós-arranque | **Concluída e validada em 17/12/2026** | [16.5 — Worker independente 24/7](16.5-worker-independente.md) · [Módulos](16.5-worker/README.md) |
| **16.6** | `CS2Servers.Updater` autónomo seguro, assinatura ECDSA P-256, `--shadow-runner`, suspensão Watchdog, rollback/quarentena, UI `ManagerUpdateView` e ensaio real com 2 `cs2.exe` | **Concluída e validada em 17/12/2026 (`canal de produção passivo`)** | [16.6 — Atualizador seguro do gestor](16.6-atualizador-seguro.md) · [Módulos](16.6-updater/README.md) |
| **16.7** | Dashboard inteligente, `SystemHealthEvaluator`, Central de Notificações headless, `UnifiedHistoryService` (CSV/JSON), políticas DST/RCON, perfis autónomos, Configurações 11 secções, Discord DPAPI e Central de Diagnósticos | **Concluída e validada em 17/12/2026** | [16.7 — Histórico, alertas e configurações](16.7-historico-alertas-configuracoes.md) · [Módulos (01–10)](16.7-integracao/01-dashboard-e-saude-sistema.md) |
| **16.8** | Auditoria autonomia/segurança, 20 cenários de robustez, UX 14 passos, ensaio contínuo real de `12,35h` (meta `2h`) e distribuição definitiva `v2.2.0` (`294/294` testes) | **Concluída e aprovada em 18/12/2026 (`24h` como recomendação futura)** | [16.8 — Validação final](16.8-validacao-final.md) · [Módulos](16.8-validacao/README.md) · [Release `v2.2.0`](../release/v2.2.0.md) |
