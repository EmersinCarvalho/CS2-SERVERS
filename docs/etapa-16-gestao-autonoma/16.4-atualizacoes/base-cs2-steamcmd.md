# Base CS2 e SteamCMD — Atualizações Automáticas

[Voltar ao índice modular](README.md)

## Verificação periódica da Base CS2 (`15 min`)

Implementada em `Cs2AndSteamCmdUpdateService.CheckCs2BaseAsync` (`src/CS2Servers.Core/Updates/Cs2AndSteamCmdUpdateService.cs`):

1. Lê o estado local em `steamapps/appmanifest_730.acf` e valida o executável `cs2.exe` via `Installation.InspectAsync`.
2. Consulta a build pública da Valve com `steamcmd.exe +@ShutdownOnFailedCommand 1 +@NoPromptForPassword 1 +login anonymous +app_info_update 1 +app_info_print 730 +quit`.
3. **Nunca** executa `+app_update 730` ou `validate` durante uma verificação periódica, evitando tráfego de rede ou leitura de disco desnecessários.
4. Compara o `BuildId` remoto com o `BuildId` local:
   - Iguais e base verificada → `UpToDate`.
   - Diferentes ou base incompleta → `UpdateAvailable` (`LatestAvailableVersion = remoteBuild`).
   - Falha de SteamCMD/rede → `Unknown` + backoff exponencial (`5m → 15m → 30m → 60m → 180m → 360m`).

## Aplicação coordenada da Base CS2

Executada exclusivamente sob o `MaintenanceOrchestratorService` (`MaintenanceOperationKind.Cs2BaseUpdate`):

1. Valida espaço livre em disco antes de qualquer alteração.
2. Gera ponto de recuperação automático via `BackupService` (`BackupComponents.DefaultFull`) preservando perfis, CFGs, extensões, rotações e automatizações — **sem nunca duplicar os ~67 GiB da pasta `cs2-base`**.
3. Executa `+app_update 730 validate` através de `Installation.InstallAsync(..., acquireMaintenanceLock: false)` dentro do lock físico temporário do lote.
4. Se `addons/metamod` existir no disco, confirma e repara automaticamente `gameinfo.gi` caso a atualização da Valve tenha restaurado o ficheiro original.
5. Após o reinício coordenado das instâncias que estavam ativas, executa `ValidatePostCs2BaseUpdateAsync` via RCON; caso algum framework falhe ou permaneça preso em `LOADING`, marca `Incompatible`, ativa alerta prioritário na base e bloqueia ciclos automáticos de reinício.

## SteamCMD (`24 h` / `1440 min`)

- `CheckSteamCmdAsync` verifica a presença, o tamanho não nulo e o estado de ocupação (`maintenance.lock` / leases ativos).
- `Installation.SelfUpdateSteamCmdAsync` executa a auto-atualização oficial `+quit` (ou prepara o pacote oficial `steamcmd.zip` a partir do `steamcdn-a.akamaihd.net` se ausente).
- Se outra operação detiver o lock de manutenção, o componente reporta `WaitingForMaintenance` e recusa execução concorrente.
- **Limitação explícita:** `ComponentUpdateLabels.SupportsPinning` retorna `false` para `Cs2Base` e `SteamCmd`, pois a Valve não disponibiliza fixação ou downgrade oficial via SteamCMD anónimo.
