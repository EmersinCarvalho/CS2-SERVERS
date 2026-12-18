# Etapa 16.3 — Persistência e Recuperação Após Interrupção

[Voltar ao relatório 16.3](../16.3-orquestrador-manutencao.md)

## 1. Separação entre `maintenance-queue.json` e `plugin-updates.json`

| Ficheiro | Localização | Responsabilidade exclusiva |
| --- | --- | --- |
| `maintenance-queue.json` | `<ProfileDirectory>\maintenance-queue.json` | Política global do orquestrador, fila central de operações coordenadas, lotes (`BatchGroupId`), snapshots pré-manutenção das instâncias (`PreMaintenanceInstances`), histórico limitado a `250` operações e mapa `BlockedBasesRequiringRecovery`. |
| `plugin-updates.json` | `<InstallationRoot>\plugin-updates.json` | Periodicidade de verificação de plugins, fila de pacotes/versões de plugins, diretórios de snapshot/staging de plugins, histórico detalhado por plugin e quarentena por plugin/versão. |

## 2. Persistência atómica, migração e segurança (`MaintenanceQueueStore`)

- **Escrita atómica:** serialização UTF-8 para `.tmp`, cópia da versão válida anterior para `.bak` e substituição atómica com `File.Move(..., overwrite: true)`.
- **Recuperação de corrupção:** se `maintenance-queue.json` estiver corrompido ou ilegível, `LoadAsync` tenta automaticamente `maintenance-queue.json.bak` antes de inicializar um documento vazio.
- **Versionamento (`SchemaVersion = 1`):** `NormalizeAndMigrate` aplica limites seguros (`MaxAttempts`, backoff, `AntiStarvationAgeBoostMinutes`) e prepara retrocompatibilidade de versões anteriores.
- **Sanitização:** `BackupCrypto.SanitizeLogOrHistoryForPortableExport` limpa `ResultSummary`, `FailureReason`, `DeferReason`, `PayloadJson`, `Progress.Detail` e mensagens em `BlockedBasesRequiringRecovery`.
- **Deduplicação:** pedidos com o mesmo `DeduplicationKey` que não estejam terminais nem em `RecoveryRequired` reutilizam a entrada ativa existente em `EnqueueAsync`.

## 3. Recuperação no arranque (`InitializeAndRecoverAsync`)

Ao abrir o gestor, todas as operações encontradas em estados `IsInProgress()` são avaliadas:

| Fase interrompida | Ação automática no arranque | Estado resultante |
| --- | --- | --- |
| `Preparing` ou `BackingUp` | Base ainda não foi modificada; limpeza/reinício seguro | `Pending` (pronta para nova tentativa) |
| `StoppingServers`, `Applying`, `RestartingServers`, `Validating`, `RollingBack` (com recuperador seguro positivo) | Restauro confirmado pelo callback de recuperação | `RolledBack` (movida para histórico) |
| `StoppingServers`, `Applying`, `RestartingServers`, `Validating`, `RollingBack` (sem recuperação automática segura confirmada) | **Não assume sucesso** pela presença parcial de ficheiros; bloqueia novas operações incompatíveis na base | `RecoveryRequired` + `BlockedBasesRequiringRecovery[BaseCanonical]` |

O desbloqueio de uma base marcada em `RecoveryRequired` exige confirmação explícita via `ResolveRecoveryRequiredAsync` (disponível na ação **Resolver bloqueio** da Central de Manutenção).
