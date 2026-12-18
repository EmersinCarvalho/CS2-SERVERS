# Etapa 16.3 — Máquina de Estados das Operações de Manutenção

[Voltar ao relatório 16.3](../16.3-orquestrador-manutencao.md)

## 1. Estados definidos (`MaintenanceOperationState`)

| Estado | Natureza | Significado operacional |
| --- | --- | --- |
| `Pending` | Fila ativa | Operação aceite e pronta para avaliação |
| `WaitingForMaintenance` | Fila ativa | Aguardando janela horária ou libertação de conflito compatível |
| `Preparing` | Em execução | Avaliação pré-manutenção, espaço livre e verificação RCON de jogadores |
| `BackingUp` | Em execução | Criação de snapshot/ponto de recuperação antes da escrita |
| `StoppingServers` | Em execução | Suspensão da recuperação automática e paragem controlada das instâncias ativas |
| `Applying` | Em execução | Execução da operação funcional sobre a base ou instâncias |
| `RestartingServers` | Em execução | Arranque exclusivo das instâncias previamente ativas (lease lógico ainda ativo) |
| `Validating` | Em execução | Confirmação pós-operação (ex.: RCON `css_plugins list` e estado `Ready`) |
| `Completed` | Terminal | Concluída e validada com sucesso |
| `Deferred` | Reagendável | Adiada por política (jogadores, RCON desconhecido, disco, conflito incompatível) com `NextAttemptUtc` |
| `Failed` | Reagendável/Parada | Falhou dentro ou fora do limite `MaxAttempts` |
| `RollingBack` | Em execução | Reversão em curso após falha de validação |
| `RolledBack` | Terminal | Estado anterior restaurado com sucesso |
| `Quarantined` | Terminal | Rejeição automática persistida após rollback/corrupção |
| `Cancelled` | Terminal | Cancelada pelo utilizador numa fase segura |
| `RecoveryRequired` | Bloqueante | Interrupção não recuperada automaticamente; bloqueia a base CS2 afetada até intervenção |

## 2. Diagrama e regras de transição (`MaintenanceStateMachine`)

```mermaid
stateDiagram-v2
    [*] --> Pending
    Pending --> Preparing
    Pending --> Deferred
    Pending --> Cancelled
    Preparing --> BackingUp
    Preparing --> StoppingServers
    Preparing --> Applying
    Preparing --> Deferred
    Preparing --> Failed
    StoppingServers --> BackingUp
    StoppingServers --> Applying
    StoppingServers --> RestartingServers
    BackingUp --> StoppingServers
    BackingUp --> Applying
    Applying --> RestartingServers
    Applying --> Validating
    Applying --> Completed : Se RequiresValidation=false
    Applying --> RollingBack
    RestartingServers --> Validating
    RestartingServers --> Completed : Se RequiresValidation=false
    RestartingServers --> RollingBack
    Validating --> Completed
    Validating --> RollingBack
    Validating --> Quarantined
    Validating --> RecoveryRequired
    RollingBack --> RolledBack
    RollingBack --> Quarantined
    RollingBack --> RecoveryRequired
    Deferred --> Pending
    Failed --> Pending
    RecoveryRequired --> Pending : ResolveRecoveryRequiredAsync
```

### Invariantes obrigatórios

- Quando `RequiresValidation == true` (atualizações CS2, frameworks, plugins, restauro, reinício programado, recuperação), `MaintenanceStateMachine.AssertTransition` impede qualquer salto direto para `Completed` a partir de `Pending`, `Preparing`, `BackingUp`, `StoppingServers`, `Applying` ou `RestartingServers` sem passar primeiro por `Validating`.
- Estados terminais (`Completed`, `RolledBack`, `Quarantined`, `Cancelled`) não reabrem.
- `CancelOperationAsync` rejeita pedidos fora de `CanCancelSafely()` (`Pending`, `WaitingForMaintenance`, `Preparing`, `Deferred`, `Failed`).
- `Progress.Percent` permanece `null` (barra indeterminada na interface) sempre que o serviço executor não reporta percentagem determinística.
