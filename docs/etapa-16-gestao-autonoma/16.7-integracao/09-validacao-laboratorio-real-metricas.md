# 09 — Validação Integrada em Laboratório Real e Métricas

[Voltar ao hub 16.7](../16.7-historico-alertas-configuracoes.md)

## Configuração do Ensaio Real

- **Executáveis testados:** publicação preview limpa em [`artifacts/dev/v2.2-autonomous-preview-win-x64/`](../../../artifacts/dev/v2.2-autonomous-preview-win-x64/) (`CS2Servers.Desktop.exe`, `CS2Servers.Worker.exe`, `CS2Servers.Updater.exe`, `0` ficheiros `.pdb`).
- **Isolamento:** perfil isolado com `CS2SERVERS_V2_DATA_DIR` sobre a base permanente `%LOCALAPPDATA%\CS2Servers\V2\Laboratory` (CS2 Build `27459479`, Metamod `2.0.0.1494`, CounterStrikeSharp `v1.0.381`), preservando intocada a V1 em `C:\CS2Manager`, `%LOCALAPPDATA%\CS2Servers\V2\instances.json` e o processo do utilizador (`v2.0.0`, `PID 7628`).

## Cenários Executados e Resultados

1. **Arranque dual real:** `lab-01` (`27115`, `PID 17536`) e `lab-02` (`27125`, `PID 24872`) atingiram `Ready`; saúde avaliada como `Operational`.
2. **Notificações headless (`0` subscritores Desktop):** `3` notificações registadas em `notifications.json`; ação `MarkRead` reduziu `UnreadCount` de `3` para `2`.
3. **RCON real e aviso sanitizado:** comando `status` devolveu `22` linhas; broadcast `say` sanitizado via `MaintenancePlayerWarningCoordinator.FormatSafeMessage` concluído (`warnCommandSent = true`).
4. **Falha controlada e recuperação automática:** encerramento forçado do `PID 17536` (`lab-01`) detetado pelo `AutoRecoveryCoordinator`, reiniciado no `PID 33276` (`Ready`), com resolução automática de `server-fail:lab-01` (`ResolutionState = Resolved`) e regresso da saúde a `Operational`.
5. **Backup, Histórico e Diagnósticos:** backup real `lab167-configs` concluído com dois `cs2.exe` ativos; `QueryUnifiedHistory` devolveu `91` registos; exportações CSV e JSON (`91` linhas) e `GetCentralDiagnostics` apresentaram `zeroSecretLeaks = true`.
6. **Encerramento limpo:** após encerramento do ensaio, verificado que não restou qualquer processo `cs2.exe` nem `Worker` ativo e o processo `PID 7628` permaneceu intacto.

## Métricas Separadas (Sem `GC.Collect`)

| Componente | Estado | RAM Privada | Working Set | CPU | Latência IPC (`Avg` / `P95`) |
| --- | --- | --- | --- | --- | --- |
| **CS2Servers.Worker.exe** (`PID 14548`) | Idle (0 servidores ativos) | `20,3 MiB` | `60,5 MiB` | N/D (arranque) | `5,91 ms` / `8,30 ms` |
| **CS2Servers.Worker.exe** (`PID 14548`) | Ativo (`lab-01` + `lab-02` em `Ready`) | `47,3 MiB` | `104,5 MiB` | `0,41 %` | `5,57 ms` / `7,30 ms` |
| **CS2Servers.Desktop.exe** (`PID 30056`) | UI ligada ao Worker + 2 CS2 ativos | `109,9 MiB` | `175,9 MiB` | `2,31 %` | UI / IPC funcional |
