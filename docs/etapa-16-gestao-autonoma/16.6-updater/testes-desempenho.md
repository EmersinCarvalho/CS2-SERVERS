# Testes, Desempenho, Evidências Reais e Limitações (`16.6`)

[Voltar ao índice](README.md)

## 1. Testes Automatizados (`256/256` em Release)

Compilação `dotnet build CS2Servers.sln -c Release`: **`0` avisos, `0` erros**. Execução completa com `--blame-hang-timeout 15s`:

| Projeto de testes | Total | Aprovados | Principais cenários da Etapa 16.6 |
| --- | ---: | ---: | --- |
| `CS2Servers.Core.Tests` | 165 | 165 | Assinaturas ECDSA P-256, rejeição `IsTestKey` em produção, adulteração, rollback/anti-downgrade, `Stable` bloqueando prerelease, quarentena, migração irreversível, persistência atómica e leases `WatchdogSuspensionStore` (`Stage166ASecurityTests`) |
| `CS2Servers.Updater.Tests` | 11 | 11 | Verificação `.zip.part`/SHA-256, espaço em disco, `ArchiveSecurity`, troca feliz sem matar `cs2.exe`, preservação de `ManuallyStopped` e `unins000.*`, rollback automático + quarentena, recuperação em estados `Downloading`/`Applying`/`Validating`, Watchdog sob suspensão, parser JSON `StringEnum` de backup e staging `--shadow-runner` (`Stage166B*`, `Stage166C*`) |
| `CS2Servers.Worker.Tests` | 12 | 12 | Arranque Worker, IPC, Watchdog e coordenação existente sem regressões |
| `CS2Servers.Desktop.Tests` | 68 | 68 | `ManagerUpdateView` em todos os estados (`Idle`, `Available`, `Prepared`, `Quarantined`, `RolledBack`, `RecoveryRequired`), badges de assinatura, bloqueio de `Automatic` sem canal autenticado, eventos de ação, layout responsivo `800×600`/`1366×768` e `PanelViewModel` (`Stage166DManagerUpdateUiTests`) |

## 2. Ensaio Real no Laboratório Permanente (`cs2.exe` × 2)

Executado com perfil isolado em `%LOCALAPPDATA%\CS2Servers\V2\Laboratory` (instâncias `lab-01` porta `27115` em `de_mirage` e `lab-02` porta `27125` em `de_dust2`), servidor HTTP loopback efémero (`127.0.0.1`), pacotes reais publicados `2.2.0-lab.1`, `2.2.0-lab.2` e pacote defeituoso `2.2.0-lab.3` (stub `CS2Servers.Worker.exe` retornando código `42`), assinados apenas em memória com chave efémera de laboratório (`--test-key-file` apenas com chave pública SPKI, removida no fim do ensaio):

| Cenário | Resultado observado | Métricas medidas |
| --- | --- | --- |
| **Controlos negativos (`check`/`prepare`)** | `ProdDefault` rejeitou chave de teste (`exit 2`); assinatura inválida (`exit 2`), manifesto adulterado (`exit 2`), SHA-256 inválido (`exit 1`), espaço insuficiente e download cancelado foram rejeitados sem corromper estado | — |
| **Arranque inicial (`2.2.0-lab.1 --watchdog`) + 2 `cs2.exe`** | Worker `2.2.0-lab.1` online; `lab-01` (`PID 13612`) e `lab-02` (`PID 29924`) atingiram `Ready` com resposta RCON (`status`: `22` e `24` linhas) | Worker `PID 22792`: **`19,4 MiB`** RAM privada |
| **Atualização real `2.2.0-lab.1 -> 2.2.0-lab.2`** | `Completed` (`exit 0`); `CS2Servers.Updater.exe` substituído via `--shadow-runner`; `unins000.exe`/`unins000.dat` preservados; backup pré-atualização criado; RCON OK após troca | Duração **`9,25 s`**; Worker `PID 7408` (**`22,5 MiB`**); **`lab-01` (`13612`) e `lab-02` (`29924`) inalterados** |
| **Falha e rollback `2.2.0-lab.2 -> 2.2.0-lab.3`** | Worker `2.2.0-lab.3` falhou validação (`8 s`); rollback automático concluiu para `2.2.0-lab.2` (`exit 3`, `RolledBack`); `2.2.0-lab.3` em quarentena bloqueada na repetição (`exit 2`) | Duração **`19,50 s`**; Worker `PID 22484` (**`23,6 MiB`**); **`lab-01` (`13612`) e `lab-02` (`29924`) inalterados** |
| **Recuperação (`Updater recover`) e auditoria** | Estado `Applying` corrompido recuperado (`exit 0`, `RolledBack` para `2.2.0-lab.2`, alvo em quarentena); zero `+rcon_password` em `Win32_Process.CommandLine`; `updater.log` (`403` carateres) sem segredos; encerramento limpo sem órfãos | Todos os processos encerrados no fim |

## 3. Problemas Descobertos e Corrigidos durante o Ensaio Real

1. **Desserialização de resposta JSON do pré-backup:** `DefaultUpdaterWorkerControl.TryCreatePreUpdateBackupAsync` desserializava `BackupCatalogEntry` sem `JsonStringEnumConverter`, falhando em `$.Mode` contra o `BackupService` real. Corrigido e coberto por teste de regressão em `Stage166COperationalTests`.
2. **Lock de `clrjit.dll` durante substituição in-place:** o `Updater` externo aguardava sincronamente o `--shadow-runner`, mantendo a diretoria de instalação bloqueada. Alterado para handoff imediato desacoplado (`--wait-parent-pid`) com `WaitForInstallDirManagerProcessesToExitAsync`, recuo do `WorkerWatchdogSupervisor` sob lease ativa e cópia com retentativas (`CopyFileWithRetry`).
3. **Herança de pipe handles (`--recover` e `apply`):** lançamentos com `UseShellExecute = false` herdavam stdout/stderr redirecionado para o novo `CS2Servers.Worker.exe`, bloqueando clientes CLI que capturam saída. Resolvido com `UseShellExecute = true, WindowStyle = Hidden` em `LaunchDetachedShadowRunner` e `DefaultUpdaterWorkerControl.LaunchWorkerAsync`.

## 4. Limitações Conhecidas

- **Canal oficial de produção não aprovisionado:** não existe repositório/release pública publicada nem chave pública de produção embutida; por desenho, o canal de produção permanece em estado passivo (`ChannelNotConfigured`) e a política `Automatic` bloqueada até ao aprovisionamento oficial na entrega final.
- **Reinício físico do Windows:** a recuperação `--recover` foi validada sobre estado `Applying` persistido com ficheiro corrompido em disco, sem reinício completo do sistema operativo durante esta subetapa.
- **Chaves e canal de laboratório:** todos os ensaios assinados utilizaram servidor HTTP loopback local (`127.0.0.1`) e chave efémera de teste explicitamente autorizada por `--allow-loopback` + `--test-key-file`.
