# Ciclo de Atualização e Handoff `--shadow-runner` (`16.6`)

[Voltar ao índice](README.md)

## Comandos CLI do `CS2Servers.Updater`

- `status` — devolve JSON do estado atual persistido (`self-update-state.json`).
- `check` — consulta o manifesto remoto (`If-None-Match`), valida assinatura/regras e atualiza `NextCheckUtc`.
- `prepare` — executa validação completa, transfere `.zip.part`, confere SHA-256, extrai para staging e grava estado `Prepared`.
- `apply` — executa verificação, preparação, pré-backup, encerramento controlado do Worker/UI, snapshot, substituição de binários, arranque e validação de saúde pós-atualização.
- `rollback` — reverte para o snapshot anterior em `.updater/backup/<versão>`.
- `recover` — conclui ou reverte automaticamente atualizações interrompidas encontradas em `self-update-state.json`.

Opções operacionais: `--install-dir <dir>`, `--data-dir <perfil>`, `--manifest-url <url>`, `--validate-timeout-sec <seg>`, `--result-file <json>`, além das opções exclusivas de laboratório `--test-key-file`, `--allow-loopback` e `--skip-version-check`.

## Substituição sem ficheiros em uso (`--shadow-runner`)

Durante o ensaio real em laboratório, detetou-se que um processo `CS2Servers.Updater.exe` lançado diretamente da diretoria de instalação mantém carregadas bibliotecas do runtime .NET (`clrjit.dll`, `coreclr.dll`) nessa mesma pasta enquanto aguarda por um filho, impedindo a substituição. A arquitetura final resolve este ponto em três etapas:

1. **Handoff imediato desacoplado (`Program.cs`):** ao receber `apply` ou `rollback` estando em execução dentro de `installDir`, o processo externo copia `CS2Servers.Updater.exe` e dependências não-Desktop/não-Worker (excluindo também `unins*`) para `%TEMP%\CS2ServersV2_UpdaterShadow_<runId>` via `SelfUpdateApplier.StageShadowRunnerCopy`, lança o `--shadow-runner` com `UseShellExecute = true, WindowStyle = Hidden` e `--wait-parent-pid <pid>`, emite o JSON `{ "HandedOffToShadowRunner": true, "ShadowPid": ... }` e **encerra de imediato (`exit 0`)**.
2. **Libertação garantida da diretoria de instalação (`SelfUpdateApplier.cs`):** o `--shadow-runner` aguarda a saída do processo pai, verifica manutenção crítica, solicita `TryCreatePreUpdateBackupAsync`, encerra Worker e Desktop instalados nessa pasta, aguarda até `8 s` em `WaitForInstallDirManagerProcessesToExitAsync` a saída de quaisquer processos `Worker`/`Updater`/`Desktop` dessa diretoria (incluindo `--watchdog`) e copia ficheiros com `CopyFileWithRetry` (até `6 × 200 ms`), **nunca tocando nos `cs2.exe` em execução** quando `RequiresServerStop == false`.
3. **Sem retenção de pipe handles:** tanto `LaunchDetachedShadowRunner` como `DefaultUpdaterWorkerControl.LaunchWorkerAsync` evitam herança de handles redirecionados para os processos residentes (`Worker`/`Shadow`).

## Sequência de estados (`SelfUpdateOperationState`)

`Idle` → `Available` → `Downloading` → `Verifying` → `Prepared` → `WaitingForMaintenance` (se bloqueado) → `StoppingComponents` → `Applying` → `StartingWorker` → `Validating` → `Completed` *(ou `RollingBack` → `RolledBack` / `Quarantined` / `RecoveryRequired`)*.
