# 07 — Alertas Externos (Discord Webhook + DPAPI)

[Voltar ao hub 16.7](../16.7-historico-alertas-configuracoes.md)

## Proteção de Credenciais e Anti-SSRF

- Em [`GovernanceManagerService.cs`](../../../src/CS2Servers.Core/Governance/GovernanceManagerService.cs), o URL completo do webhook Discord é cifrado com `ProfileProtection.Encode` (Windows DPAPI `CurrentUser`) em `governance-settings.json`.
- A UI nunca recebe nem o texto simples nem o blob cifrado (`ProtectedWebhookUrl = null`), recebendo apenas a representação mascarada (`MaskedWebhookDisplay` gerada por `SensitiveDataSanitizer.MaskWebhookUrl`).
- [`DiscordWebhookAlertChannel`](../../../src/CS2Servers.Core/Notifications/ExternalAlerts.cs) aplica validação estrita (`TryValidateWebhookUrl`): exige HTTPS sem `UserInfo`, host DNS (`discord.com`, `discordapp.com`, `canary.discord.com`, `ptb.discord.com`), porta padrão e caminho `/api/webhooks/...`, rejeitando HTTP, IPs privados e redirecionamentos SSRF.

## Execução Não Bloqueante, Filtros e Rate Limit

- Ligado em [`WorkerRuntimeEngine.cs`](../../../src/CS2Servers.Worker/WorkerRuntimeEngine.cs) através de `notificationCenter.SetExternalAlertHook(...)` com execução assíncrona separada (`timeout` de `12 s`).
- Respeita `MinIntervalSeconds` (`5..3600 s`), filtros por evento (`NotifyCriticalAlerts`, `NotifyServerFailures`, `NotifyRecoveries`, `NotifyUpdatesCompleted`, `NotifyRollbacks`, `NotifyBackupFailures`), retry limitado em HTTP `429`/`5xx` e sanitização completa do conteúdo enviado.
- Falhas HTTP ou de rede são isoladas sem lançar exceções para o ciclo do Worker nem gerar ciclos recursivos de notificação.
- Validado pelos testes automatizados em [`Stage167DDiagnosticsAndExternalAlertsTests.cs`](../../../tests/CS2Servers.Core.Tests/Stage167DDiagnosticsAndExternalAlertsTests.cs). *(Nota: não foi enviado para um webhook Discord externo real nesta etapa.)*
