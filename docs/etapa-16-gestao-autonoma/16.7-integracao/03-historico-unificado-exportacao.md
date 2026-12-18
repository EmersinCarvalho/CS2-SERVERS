# 03 — Histórico Unificado e Exportação Sanitizada

[Voltar ao hub 16.7](../16.7-historico-alertas-configuracoes.md)

## Projeção Central de Leitura

[`UnifiedHistoryService.cs`](../../../src/CS2Servers.Core/Notifications/UnifiedHistoryService.cs) consolida sem duplicar ficheiros em disco os registos provenientes de:

- `AutomationStore` (execuções de automatizações)
- `MaintenanceQueueStore` (operações de manutenção e rollbacks)
- `ExtensionHistoryStore` (frameworks e plugins)
- `BackupMetadataStore` (backups e restauros SHA-256)
- `SelfUpdateSettingsStore` (atualizações do próprio gestor)
- `NotificationCenterService` (alertas críticos, arranques e recuperações)

Suporta filtros combinados por intervalo de datas (`FromUtc`, `ToUtc`), `Component`, `Origin`, `InstanceId`, `Outcome`, `Version` e pesquisa textual, com paginação estritamente limitada (`PageSize` em `1..200`).

## Exportação Segura e Vista Integrada

- **Proteção CSV:** células iniciadas por `=`, `+`, `-`, `@`, `\t` ou `\r` são neutralizadas contra formula injection.
- **Sanitização rigorosa:** tanto JSON como CSV passam por [`SensitiveDataSanitizer.cs`](../../../src/CS2Servers.Core/Notifications/SensitiveDataSanitizer.cs) para suprimir blobs `CS2V2-DPAPI-1.*`, palavras-passe RCON (`rcon_password ...`), tokens GitHub (`ghp_*`/`github_pat_*`), headers `Bearer`, URLs de webhooks Discord e blocos PEM privados.
- **Interface WPF:** nova secção `NavSection.History` (`OpenHistoryBtn` na barra lateral) ligada a [`HistoryView.xaml`](../../../src/CS2Servers.Desktop/Views/HistoryView.xaml) com virtualização de lista, detalhe por linha e exportação direta.
