# 02 — Central de Notificações Persistente

[Voltar ao hub 16.7](../16.7-historico-alertas-configuracoes.md)

## Arquitetura no Core e Worker

Implementada em [`NotificationCenterService.cs`](../../../src/CS2Servers.Core/Notifications/NotificationCenterService.cs):

- Persistência atómica com cópia `.tmp`/`.bak` em `notifications.json` dentro do diretório de perfis V2.
- Funciona em modo totalmente headless no [`WorkerRuntimeEngine.cs`](../../../src/CS2Servers.Worker/WorkerRuntimeEngine.cs) mesmo com `0` subscritores Desktop ligados.
- **Deduplicação e resolução automática:** eventos recorrentes partilham `DeduplicationKey` (incrementando `OccurrenceCount`). Falhas de servidor (`server-fail:<id>`), recuperações, manutenção e atualizações transitam para `AlertResolutionState.Resolved` assim que o serviço volta a operacionalizar.
- **Separação rigorosa de estados:** marcar como lida (`MarkRead` / `MarkAllRead`) **nunca** marca um alerta ativo como resolvido.
- **Retenção inteligente:** limpa entradas antigas conforme `MaxRetainedNotifications` e `RetentionDays`, protegendo alertas ativos `Critical` e `Error`.
- **Paginação protegida:** `Query(NotificationQueryRequest)` limita `PageSize` entre `1` e `200`.

## Interface Desktop e IPC

- Sino no cabeçalho (`HeaderNotificationBellBtn`) com badge de contagem não lida (`HeaderUnreadBadge` ligada a `HasUnreadNotifications`).
- Painel [`NotificationCenterView.xaml`](../../../src/CS2Servers.Desktop/Views/NotificationCenterView.xaml) com filtros de categoria, origem, não lidas, arquivadas, pesquisa textual e ações por cartão (`Lida`, `Abrir`, `Arquivar`).
- Comunicação IPC por `GetNotifications`, `NotificationAction` e eventos `NotificationsChanged` / `SystemHealthChanged` em [`IpcContracts.cs`](../../../src/CS2Servers.Contracts/IpcContracts.cs).
