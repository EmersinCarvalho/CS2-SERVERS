# Rollback Automático, Preservação e Recuperação (`16.6`)

[Voltar ao índice](README.md)

## Pontos de restauro antes da substituição

1. **Backup pré-atualização de dados (`TryCreatePreUpdateBackupAsync`):** antes de tocar nos binários, o `Updater` solicita ao `Worker` ativo a criação de um ponto de recuperação protegido (`BackupComponents.DefaultFull`, trigger `self-update-<versão>`). A desserialização da resposta `BackupCatalogEntry` usa explicitamente `JsonStringEnumConverter` compatível com o `BackupService`.
2. **Snapshot da instalação (`.updater/backup/<versãoAnterior>/`):** copia os ficheiros atuais da diretoria de instalação, ignorando `.updater`, `logs`, `staging` e **preservando intactos `unins*`** (ex.: `unins000.exe` e `unins000.dat` do instalador Inno Setup).

## Validação pós-atualização (`ValidateRunningWorkerAsync`)

Após aplicar os ficheiros, atualizar `current-version.json` e lançar o novo `CS2Servers.Worker.exe`, o `SelfUpdateApplier` valida durante a janela configurada (`validationTimeout`, `20 s` por padrão):

1. Resposta IPC `Ping` online do novo `Worker`.
2. Versão reportada igual à versão alvo (`verifyExactWorkerVersion`).
3. `ProtocolVersion == IpcProtocol.CurrentVersion`.
4. Nenhum serviço interno em estado `"Failed"`.
5. Todos os servidores `cs2.exe` anteriormente ativos reconciliados com **exatamente o mesmo PID** (quando `RequiresServerStop == false`).
6. Nenhuma instância previamente `ManuallyStopped` arrancada indevidamente após a reinicialização do Worker.

## Rollback automático, quarentena e `recover`

- **Falha ou timeout na validação:** se o novo Worker falhar no arranque (ex.: processo sai imediatamente ou excede o timeout) ou violar qualquer invariante (como mudança inesperada de PID ou arranque de instância manualmente parada), o `SelfUpdateApplier` encerra/termina o processo Worker defeituoso, repõe os binários de `.updater/backup/<versãoAnterior>/`, restaura o backup de dados se `IrreversibleDataMigration == true`, coloca a versão alvo em **`QuarantinedVersions`**, relança e valida o Worker anterior e regista o estado `RolledBack`.
- **Bloqueio por quarentena:** versões listadas em `QuarantinedVersions` são recusadas em novas verificações/preparações até limpeza manual na interface (`Limpar quarentena`).
- **Recuperação de interrupções (`RecoverInterruptedAsync` / CLI `recover`):**
  - Interrupção em `Downloading`, `Verifying`, `Prepared` ou `WaitingForMaintenance`: limpa estado pendente e reverte `self-update-state.json` para `Idle`.
  - Interrupção em `StoppingComponents`, `Applying`, `StartingWorker`, `Validating` ou `RollingBack`: restaura automaticamente a partir de `.updater/backup/<versãoAnterior>/` (ou marca `RecoveryRequired` se não houver snapshot válido), coloca o alvo interrompido em quarentena e liberta eventual lease ativa em `WatchdogSuspensionStore`.
