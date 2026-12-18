# 06 — Configurações Centralizadas (11 Secções)

[Voltar ao hub 16.7](../16.7-historico-alertas-configuracoes.md)

## Organização Unificada em 11 Secções

A vista `Settings` em [`MainWindow.xaml`](../../../src/CS2Servers.Desktop/MainWindow.xaml) centraliza os controlos já existentes (`AutonomousModeView`, `ManagerUpdateView`), [`SettingsGovernanceView.xaml`](../../../src/CS2Servers.Desktop/Views/SettingsGovernanceView.xaml) e [`DiagnosticsView.xaml`](../../../src/CS2Servers.Desktop/Views/DiagnosticsView.xaml) com barra de filtro rápido (`Tudo (11)` + `1..11`):

1. **Geral**: origem de perfil V2, catálogos JSON externos, modo demonstração e identidade da aplicação.
2. **Base CS2**: diretório partilhado, verificação SteamCMD e diretório de credenciais DPAPI.
3. **Autonomia**: controlo do Worker 24/7 (`AutonomousModeControl`) e perfis autónomos (`Manual`..`Custom`).
4. **Atualizações**: controlo de atualização do gestor (`ManagerUpdateControl`) e matriz unificada de **8 componentes** (`Base CS2`, `SteamCMD`, `Metamod:Source`, `CounterStrikeSharp`, `CS2Fixes`, `Plugins`, `Steam Workshop`, `Próprio gestor (V2)`).
5. **Manutenção**: dias permitidos, janela `HH:mm`, fuso horário, `MaxDeferMinutes`, política de jogadores e marcos de aviso RCON.
6. **Recuperação**: atalho contextual para as políticas de recuperação automática e circuit breaker.
7. **Backups**: resumo da política de retenção e acesso direto ao módulo `Backups e Recuperação`.
8. **Alertas**: retenção da central de notificações e canal externo Discord Webhook protegido por DPAPI.
9. **Segurança**: auditoria visível de cifra DPAPI, anti-SSRF, anti-Zip Slip e canal oficial autenticado.
10. **Interface**: layout, painel lateral/direito, reposição predefinida, importação e recuperação.
11. **Diagnósticos**: central técnica sanitizada com cópia, exportação `.txt` e diagnósticos do catálogo.
