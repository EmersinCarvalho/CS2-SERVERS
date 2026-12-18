# Agendamento Central, Políticas e Interface Desktop

[Voltar ao índice modular](README.md)

## Agendador único (`CentralUpdateCoordinatorService`)

- Liga-se ao evento `AutomationSchedulerService.PeriodicTickAsync` em `ProfileActions.cs`, **sem criar nenhum `Timer` adicional por componente**.
- Enquanto a Etapa 16.5 (`CS2Servers.Worker`) não for implementada, o agendador funciona apenas enquanto o gestor WPF permanecer aberto.
- Os horários `LastCheckUtc` e `NextCheckUtc` são persistidos em `%LOCALAPPDATA%\CS2Servers\V2\component-updates.json`. Ao abrir a aplicação, componentes cuja `NextCheckUtc` ainda é futura **não disparam enxurradas de pedidos HTTP ao GitHub/Valve/Steam**.

### Intervalos padrão por componente

| Componente | Intervalo padrão | Política inicial | Suporta `Pinned` |
| --- | --- | --- | --- |
| **Base CS2** | `15 min` | `Manual` | Não |
| **SteamCMD** | `24 h` (`1440 min`) | `Manual` | Não |
| **Metamod:Source** | `60 min` | `Manual` | Sim |
| **CounterStrikeSharp** | `60 min` | `Manual` | Sim |
| **CS2Fixes** | `60 min` | `Manual` | Sim |
| **Plugins** | `60 min` | `Manual` | Sim (por plugin em 16.2) |
| **Steam Workshop** | `60 min` | `Manual` | Sim |

## Políticas e autorização explícita

- Toda atualização automática exige **dupla confirmação**: ativação na base partilhada (`BaseUpdateSettings.AutomaticUpdatesEnabled`, desativada por padrão) **e** política `Automatic` no componente desejado.
- O diálogo `ComponentUpdatePolicyDialog` omite `Pinned` para `Base CS2` e `SteamCMD`, e `CentralUpdateCoordinatorService.UpdateComponentPolicyAsync` rejeita pedidos programáticos inválidos com `ArgumentException`.

## Interface integrada (Design System V2.1)

1. **Aba `Atualizações automáticas` (`AutomationsView`):**
   - Faixa com 4 contadores (`Monitorizados`, `Disponíveis`, `Automáticas ativas`, `Alertas/Incompat.`), banner dispensável de alerta prioritário, autorização na Base CS2, botões **Verificar tudo agora** e **Atualizar pendentes em lote** e métricas HTTP em tempo real.
   - Cards individuais para todos os 7 componentes com estado (`11` estados diferenciados por cor), compatibilidade, versão instalada/disponível, origem oficial, política/frequência e ações **`Verificar agora`**, **`Atualizar agora`**, **`Configurar`** e **`Histórico`** (que abre a **Central de manutenção**).
2. **Card `ATUALIZAÇÕES` no Dashboard (`MainWindow`):**
   - Apresenta **Base CS2**, **Frameworks**, **Plugins**, **Workshop**, **Pendentes**, banner condicional **Manutenção em curso** e **Alerta prioritário**, além dos botões **`Verificar agora`** e **`Central de manutenção`**.
   - Componentes nunca verificados exibem sempre **`Não verificado`**, nunca **`Atualizado`**.
