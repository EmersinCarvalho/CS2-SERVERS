# 01 — Dashboard Inteligente e Saúde Geral do Sistema

[Voltar ao hub 16.7](../16.7-historico-alertas-configuracoes.md)

## Avaliação Consolidada de Saúde

A classe [`SystemHealthEvaluator.cs`](../../../src/CS2Servers.Core/Notifications/SystemHealthEvaluator.cs) calcula `SystemHealthSummaryDto` no Worker a partir dos serviços operacionais reais, sem valores fictícios:

1. `WorkerUnavailable` — Worker offline em modo autónomo.
2. `CriticalFailure` — notificações críticas ativas não resolvidas ou instância com `CircuitBreaker` ativo.
3. `AttentionRequired` — instância com falha ou avisos/erros ativos a requerer intervenção.
4. `MaintenanceInProgress` — operação ativa na fila do `MaintenanceOrchestratorService`.
5. `OperationalWithWarnings` — atualizações pendentes ou alertas de aviso não críticos.
6. `Operational` — todos os servidores monitorizados operacionais e sem bloqueios pendentes.

## Indicadores no Dashboard WPF

Em [`MainWindow.xaml`](../../../src/CS2Servers.Desktop/MainWindow.xaml) e [`PanelViewModel.cs`](../../../src/CS2Servers.Desktop/ViewModels/PanelViewModel.cs):

- Banner superior (`DashSystemHealthBanner`) apresenta título, motivo, frescura da amostra (`Atualizado HH:mm:ss` vs `Dados antigos`) e botão direto `Abrir diagnóstico` (`DashOpenDiagnosticsBtn`).
- Grelha de KPIs operacionais (`DashOpsKpiGrid`):
  - **Worker e modo autónomo** (`PID`, tempo ativo, perfil ativo).
  - **Atualizações** (pendentes reais + resumo CS2/extensões).
  - **Manutenção e alertas** (alertas ativos + próxima janela calculada via `MaintenanceWindowEvaluator.ComputeNextWindowStartUtc`).
  - **Último backup** (suporta leitura tanto de array JSON direto devolvido por `ListBackupsAsync` como de objeto catálogo, ordenando por `CreatedAtUtc`).
- Em caso de desconexão do Worker (`ApplyWorkerDisconnected`), toda a telemetria é limpa para `Desconhecido` / `Worker desligado` de imediato, evitando congelamento de dados antigos.
