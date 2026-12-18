# Recuperação, Segurança e Métricas Observadas (Etapa 16.4)

[Voltar ao índice modular](README.md)

## Controlos de recuperação e segurança

1. **Proteção contra exposição de segredos:** `ComponentUpdateStore` higieniza todas as mensagens persistidas com `BackupCrypto.SanitizeLogOrHistoryForPortableExport`, preservando proteção DPAPI CurrentUser dos perfis e RCON.
2. **Prevenção de loops de reinício:** quando a validação pós-atualização falha na Base CS2 ou num framework (`FAILED` ou preso em `LOADING`), o componente é marcado em `Incompatible` ou `Restored`, a versão falha fica em quarentena e a base recebe um alerta prioritário que trava novas tentativas automáticas até intervenção ou correção.
3. **Economia de armazenamento e locks:** pontos de recuperação pré-atualização utilizam `BackupService.CreateRecoveryPointAsync` apenas para perfis, CFGs, extensões, rotações e automatizações (sem copiar `cs2-base`), enquanto a escrita em disco é protegida por `maintenance.lock` temporário e pelo `ActiveBaseLease` até ao fim da validação RCON pós-reinício.
4. **Integridade:** ficheiros de frameworks utilizam verificação SHA-256 tanto na transferência (quando fornecida pela release) como no snapshot de rollback (`snapshot-manifest.json`), além das proteções anti-Zip Slip e anti-reparse points de `ArchiveSecurity`.

---

## Evidências e métricas medidas em 17/12/2026

### Suíte automatizada (`.NET 10.0.203 SDK`, Release, `0` avisos / `0` erros)

- **`CS2Servers.Core.Tests`:** **`155/155`** aprovados (`17 s`, `--blame-hang-timeout 15s`).
  - Inclui `Stage164ACs2SteamCmdTests` (5 testes), `Stage164BFrameworkUpdateTests` (5 testes), `Stage164CWorkshopUpdateTests` (3 testes) e `Stage164DCoordinationTests` (3 testes).
- **`CS2Servers.Desktop.Tests`:** **`60/60`** aprovados (`1 s`).
  - Inclui `Stage164DUiTests` (3 testes STA).
- **Total global:** **`215/215`** aprovados.

### Execução real em laboratório (`%LOCALAPPDATA%\CS2Servers\V2\Laboratory`)

| Métrica | Valor observado | Observação |
| --- | --- | --- |
| Build CS2 local vs Valve remoto | `27459479` == `27459479` | Consulta real via `steamcmd.exe +app_info_print 730`, `0` bytes transferidos |
| Verificação completa Passagem 1 | `5303 ms` | Base CS2 + SteamCMD + 3 Frameworks + 3 Plugins + 4/5 Workshop (`8` pedidos HTTP) |
| Re-verificação Passagem 2 (GitHub cache) | `319 ms` | **`6` hits `304 Not Modified`** |
| Arranque real `lab-01` (`cs2.exe`) | `6107 ms` (PID `28280` → `Ready`) | `lab-02` permaneceu `Stopped` |
| Manutenção coordenada (`SteamCmdUpdate`) | `2501 ms` | `BlockObserved=True`, `Stops=1`, `Starts=2` (incl. arranque inicial; novo PID `5612`) |
| Validação RCON pós-reinício real | `metamod:source`, `css`, `InventorySimulator`, `LabStatusPlugin` `ConfirmedLoaded`; `RockTheVote` `Loading` | Sem falsos positivos (`LOADING != LOADED`) |
| Processos finais | `cs2.exe = 0` | Encerramento limpo após o ensaio |

### Preview desktop publicado (`artifacts/dev/v2.2-autonomous-preview-win-x64/`, `0` PDBs)

| Métrica | Valor medido |
| --- | --- |
| Tempo de arranque da janela principal | `1474 ms` |
| Consumo em repouso | CPU `0,19%` · RAM privada `52,7 MiB` · Working Set `134,8 MiB` |
| Latência de disparo `Verificar agora` na UI | `8 ms` (`UiInvokeMs`) |
| Consumo durante verificação em direto | CPU `1,79%` · RAM privada `55,3 MiB` · Working Set `147,4 MiB` |
| Responsividade testada | `1366×768` (`ListFits=True`) e `800×600` (`ListFits=True`) |
| Capturas gráficas | `CAPTURE_BLANK_SKIPPED` (ecrã adormecido; nenhum PNG em branco guardado) |
