# Guia de Funcionamento Autónomo 24/7 — CS2 Servers V2

[Voltar ao índice](README.md) · [Configuração do Worker](guia-configuracao-worker.md) · [Recuperação de Falhas](guia-recuperacao-falhas.md)

## Arquitetura 24/7

O modo autónomo separa a interface gráfica (**CS2Servers.Desktop.exe**) do motor operativo contínuo (**CS2Servers.Worker.exe**):

- **Operação sem interface aberta:** após iniciar os servidores ou agendar tarefas, fechar o Desktop (escolhendo *Manter Worker e servidores ativos*) não interrompe o agendador, atualizações, recuperação automática nem o envio de notificações ou webhooks.
- **Perfis de operação (`Configurações → 3. Autonomia`):**
  - `Manual`: verificações apenas sob pedido; nenhuma alteração automática.
  - `Assisted`: monitorização contínua e verificação periódica, aguardando ação do utilizador para aplicar atualizações.
  - `ConservativeAutonomous`: verifica atualizações e opera dentro da janela de manutenção configurada (`MaintenanceWindowEvaluator`), mantendo novos plugins em `Manual` até autorização explícita e exigindo ausência confirmada de jogadores humanos.
  - `Custom`: personalização completa das 11 secções.

## Janelas de Manutenção e Jogadores Conectados

Configure dias da semana, início/fim em formato `HH:mm` (incluindo janelas que atravessam a meia-noite), fuso horário IANA ou Windows (seguro perante mudança de hora DST), tempo máximo de adiamento e marcos de aviso in-game (`say`, ex. `600, 300, 60, 30` segundos antes da paragem). Quando a contagem de jogadores for desconhecida (`ObservationConfidence.Unknown`), o gestor nunca assume zero jogadores.
