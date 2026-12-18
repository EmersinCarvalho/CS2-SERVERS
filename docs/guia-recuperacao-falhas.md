# Guia de Recuperação de Falhas — CS2 Servers V2

[Voltar ao índice](README.md) · [Configuração do Worker](guia-configuracao-worker.md)

## Recuperação de Servidores CS2 (`AutoRecovery`)

Em **Automatizações → Recuperação e Monitorização**, configure individualmente por instância:

- Ativação, atraso inicial, intervalo progressivo (*backoff*), número máximo de tentativas e janela temporal.
- **Paragens intencionais preservadas:** servidores parados manualmente pelo utilizador (`OperationalIntentStore = ManuallyStopped`) ou durante manutenção coordenada nunca são reiniciados automaticamente.
- **Circuit Breaker:** após atingir o máximo de falhas consecutivas dentro da janela, a instância é bloqueada (estado `Falha crítica` no Dashboard) até rearme explícito do utilizador em **Automatizações → Rearmar**.

## Recuperação do Worker (`Watchdog`) e Estado Corrompido

- Quando `RecoverWorkerAfterFailure` está ativo, o Worker corre com `--watchdog` (`WorkerWatchdogSupervisor`) e reinicia automaticamente após saída não intencional usando backoff progressivo (`2s`, `5s`, `15s`, `30s`, `60s`), reconciliando os `cs2.exe` ativos sem duplicação.
- Todos os ficheiros de configuração críticos (`instances.json`, `automations.json`, `notifications.json`, `maintenance-queue.json`, `governance-settings.json`, `self-update-settings.json`, `operational-intents.json`) mantêm cópia `.bak` para recuperação automática em caso de corrupção parcial.
