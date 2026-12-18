# Etapa 16.3 — Matriz de Compatibilidade e Agrupamento

[Voltar ao relatório 16.3](../16.3-orquestrador-manutencao.md)

## 1. Classes de acesso (`MaintenanceAccessClass`)

| Tipo de operação (`MaintenanceOperationKind`) | Classe de acesso | Exige paragem de servidores | Exige validação pós-operação | Agrupável em lote na mesma base | Ordem no lote (`Rank`) |
| --- | --- | --- | --- | --- | --- |
| `SteamCmdUpdate` | `ExclusiveBaseWrite` | Sim | Não | Sim | `10` |
| `Cs2BaseUpdate` | `ExclusiveBaseWrite` | Sim | Sim | Sim | `20` |
| `Cs2IntegrityCheck` | `ReadOnly` | Não | Não | Sim | `25` |
| `FrameworkInstall` / `FrameworkUpdate` | `ExclusiveBaseWrite` | Sim | Sim | Sim | `30` / `35` |
| `PluginInstall` / `PluginUpdate` / `PluginRemove` | `ExclusiveBaseWrite` | Sim | Sim | Sim | `40` / `45` / `48` |
| `WorkshopUpdate` | `ExclusiveBaseWrite` | Não | Não | Sim | `50` |
| `Backup` | `ReadOnly` | Não | Não | Não | `60` |
| `ScheduledRestart` | `ProcessControl` | Sim | Sim | Sim | `70` |
| `AutoRecovery` | `ProcessControl` | Sim | Sim | Não | `80` |
| `Restore` | `ExclusiveBaseWrite` | Sim | Sim | Não | `90` |

## 2. Regras de execução simultânea (`MaintenanceCompatibilityMatrix.AreCompatible`)

- **Bases fisicamente distintas (`CanonicalKey` diferentes):** sempre compatíveis entre si; duas bases CS2 independentes não se bloqueiam.
- **Mesma base normalizada:**
  - `Restore` é incompatível com todas as restantes operações na mesma base.
  - `ExclusiveBaseWrite` (SteamCMD, base CS2, frameworks, plugins, Workshop) é incompatível com outro `ExclusiveBaseWrite`, com `Backup` e com operações `ProcessControl` (`ScheduledRestart`, `AutoRecovery`).
  - `Backup` é compatível com `Cs2IntegrityCheck` (leitura), mas incompatível com outro `Backup` simultâneo (serialização de I/O) e com qualquer `ExclusiveBaseWrite`.
  - Dois controlos de processo (`ScheduledRestart` / `AutoRecovery`) na mesma base serializam entre si.
  - Consultas HTTP e preparação em staging decorrem fora da fase exclusiva antes da aquisição do lease de manutenção.

## 3. Agrupamento em lote (`TryBuildCompatibleBatch` / `ExecuteBatchAsync`)

Quando existem múltiplos pedidos executáveis e agrupáveis para o mesmo `BasePathNormalized`, `TryBuildCompatibleBatch` agrupa-os num único `CoordinatedMaintenanceBatch`, ordenados por `GetBatchOrderingRank` (ex.: `SteamCmdUpdate` → `Cs2BaseUpdate` → `Cs2IntegrityCheck` → `Framework*` → `Plugin*` → `WorkshopUpdate` → `ScheduledRestart`).

O lote executa:
1. Validação única pré-manutenção e snapshot das instâncias ativas/paradas.
2. Paragem única das instâncias ativas.
3. Execução sequencial de todos os adaptadores do lote em ordem de dependência.
4. Reinício único apenas das instâncias que estavam ativas antes do lote, mantendo as paradas em `Stopped`.
