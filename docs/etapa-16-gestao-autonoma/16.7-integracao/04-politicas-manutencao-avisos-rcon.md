# 04 — Políticas de Manutenção, Janelas DST e Avisos RCON

[Voltar ao hub 16.7](../16.7-historico-alertas-configuracoes.md)

## Avaliação de Janelas e Fuso Horário

[`MaintenanceWindowEvaluator.cs`](../../../src/CS2Servers.Core/Maintenance/MaintenanceWindowEvaluator.cs) resolve e avalia janelas configuráveis sem duplicar políticas:

- Resolve identificadores IANA e Windows IDs (`TimeZoneInfo`), com tratamento seguro de transições DST (horário inválido adiantado +1h; horário ambíguo resolvido de forma determinística).
- Suporta janelas que atravessam a meia-noite (`WindowStartLocal > WindowEndLocal`, por ex. `23:00–05:00`), atribuindo o dia efetivo da janela ao dia em que teve início.
- Calcula `ComputeNextWindowStartUtc` para exibir a próxima janela prevista no Dashboard e governança.

## Política com Jogadores e Avisos In-Game

[`MaintenancePlayerWarningCoordinator.cs`](../../../src/CS2Servers.Core/Maintenance/MaintenancePlayerWarningCoordinator.cs) coordenado por [`MaintenanceOrchestratorService.cs`](../../../src/CS2Servers.Core/Maintenance/MaintenanceOrchestratorService.cs):

- Respeita `ConnectedPlayersMaintenancePolicy` (`DeferUntilEmpty`, `WarnAndProceedWhenUrgent`, `BlockAlways`) e nunca assume contagem desconhecida como zero jogadores (`NeverAssumeUnknownPlayersZero = true`).
- Envia mensagens via `RconCommandBuilder.BuildSay` nos marcos configurados (`600s`, `300s`, `60s`, `30s`), selecionando apenas o marco mais apertado já atingido para evitar duplicações em rajada.
- Sanitiza parâmetros (`;`, `\r`, `\n`, `"`, `|`, `\`, caracteres de controlo) antes da transmissão RCON e cancela ou recalcula marcos automaticamente em `RescheduleOnDefer` / cancelamento da operação.
