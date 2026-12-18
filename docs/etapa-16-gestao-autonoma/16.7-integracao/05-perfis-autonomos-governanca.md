# 05 — Perfis de Funcionamento Autónomo e Governança

[Voltar ao hub 16.7](../16.7-historico-alertas-configuracoes.md)

## Perfis Centralizados

[`AutonomousProfileService.cs`](../../../src/CS2Servers.Core/Governance/AutonomousProfileService.cs) e [`GovernanceManagerService.cs`](../../../src/CS2Servers.Core/Governance/GovernanceManagerService.cs) permitem pré-visualizar e aplicar os seguintes perfis sem duplicar os ficheiros de configuração existentes (`autonomous-settings.json`, `maintenance-queue.json`, `component-updates.json`, `self-update-settings.json`, `notifications.json`):

1. **`Manual`**: monitorização e verificação assistida, mantendo execução automática de atualizações desativada.
2. **`Assisted`**: Worker autónomo contínuo e verificações automáticas periódicas com manutenção em espera de autorização ou janela segura.
3. **`ConservativeAutonomous`**: automatiza verificações de atualização dentro da janela configurada e respeita:
   - Recuperação automática de servidores apenas para instâncias previamente autorizadas.
   - Política de plugins mantida em `Manual` para novos plugins ainda não autorizados.
   - Atualizações do próprio gestor bloqueadas em modo automático enquanto não existir chave/canal de distribuição autenticado (emitindo `SecurityNote` explícito na pré-visualização).
4. **`Custom`**: ajuste fino granular nas 11 secções de Configurações.

## Salvaguardas e Scope de Arranque

- Todas as alterações via perfil passam obrigatoriamente por `PreviewAutonomousProfileAsync`, exigem `Confirmed = true` em `ApplyAutonomousProfileRequest` e registam o scope `HKCU Run (CurrentUser)` explicitamente na interface para transparência administrativa.
