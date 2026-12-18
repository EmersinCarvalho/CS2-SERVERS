# Etapa 16.5 — Worker Independente 24/7 (`v2.2.0` preview)

Esta pasta documenta a arquitetura, segurança, protocolo IPC, ciclo de vida, reconciliação e validação integrada do modo autónomo 24/7 do **CS2 Servers V2**.

## Índice dos documentos modulares

- [arquitetura.md](arquitetura.md) — Separação em `Contracts`, `Core`, `Worker` (`WinExe`) e `Desktop`, com propriedade exclusiva dos serviços operacionais.
- [identidade-windows-dpapi.md](identidade-windows-dpapi.md) — Execução sob identidade `CurrentUser`, preservação do DPAPI (`instances.json` e `.rcon.protected`) e limites em relação a sessão antes de logon.
- [protocolo-ipc.md](protocolo-ipc.md) — Named Pipes locais (`CMD` e `EVT`), versionamento, limite de 4 MiB, correlation IDs, allowlist de comandos, heartbeat e reconexão automática.
- [ciclo-de-vida.md](ciclo-de-vida.md) — Estados operacionais, janela `CloseActionDialog`, preservação dos servidores ao fechar a interface e continuidade de logs.
- [arranque-automatico.md](arranque-automatico.md) — Arranque automático por utilizador via `HKCU\...\Run` sem privilégios administrativos, `--watchdog` e descoberta na prática no Windows 11.
- [recuperacao-reconciliacao.md](recuperacao-reconciliacao.md) — Supervisor `WorkerWatchdogSupervisor`, `OperationalIntentStore`, reconciliação sem duplicação e correção da monitorização de saída em processos reconciliados.
- [seguranca.md](seguranca.md) — ACLs dos Named Pipes, remoção de `+rcon_password` da linha de comandos do `cs2.exe`, bloqueio de instância única e redação de logs.
- [testes-desempenho.md](testes-desempenho.md) — Resultados dos testes automatizados, cenários reais A–H em laboratório permanente e ensaio contínuo de 30 minutos com métricas de CPU, RAM e IPC.

Documento síntese da etapa: [../16.5-worker-independente.md](../16.5-worker-independente.md).
