# Validação da Experiência do Utilizador e Interface (Fase 16.8E)

[Voltar ao índice 16.8](README.md)

## Percurso de Utilizador Novo (14 Passos) — Ambiente Isolado

Executado com binários preview (`CS2Servers.Desktop.exe` + `CS2Servers.Worker.exe` em `--watchdog`) usando `CS2SERVERS_V2_DATA_DIR` isolado e base permanente `%LOCALAPPDATA%\CS2Servers\V2\Laboratory`:

1. Perfil vazio verificado com `ShouldShowFirstRun == true`.
2. Caminho da base CS2 configurado e verificado (`BuildId 27459479`).
3. Instância criada em `ProfileStore` (`ux-test-01`, porta `27135`, `de_mirage`).
4. Frameworks detetados (`Metamod:Source 2.0.0.1494`, `CounterStrikeSharp v1.0.381`).
5. Inspeção real de plugin GitHub (`https://github.com/abnerfs/cs2-rockthevote.git` → release estável `v1.8.5`).
6. Aplicação do perfil `ConservativeAutonomous` e criação de backup automático diário (`ux-daily-bk`).
7. Teste completo do arranque automático `HKCU Run` (`EnableAsync` → verificação → `DisableAsync` limpo).
8. Arranque real do servidor `ux-test-01` (`cs2.exe` PID `476`, porta `27135`, estado `Ready`).
9. Abertura do Desktop, fecho do Desktop com preservação contínua do Worker e do `cs2.exe` (`headlessWorkerOnline = true`, `headlessCs2StillReady = true`), reabertura com reconexão IPC (`reopenedDesktopSubscribers = 1`) e paragem completa final sem processos órfãos (`ResidualCs2Processes: []`).

## Capturas Reais Verificadas (`12` PNGs Não Brancos)

Capturadas sobre a aplicação real ligada ao Worker e `cs2.exe` em sessão Windows desbloqueada (`1920×1200`):

- Resoluções Dashboard: `01-800x600-dashboard.png` (`36 458 B`), `02-1024x768-dashboard.png` (`55 966 B`), `03-1366x768-dashboard.png` (`105 748 B`), `04-1920x1080-dashboard.png` (`121 761 B`).
- Vistas principais em `1920×1080`: `05-servers` (`71 562 B`), `06-cs2base` (`122 918 B`), `07-maps` (`180 802 B`), `08-extensions` (`118 632 B`), `09-automations` (`94 269 B`), `10-backups` (`91 831 B`), `11-history` (`130 740 B`), `12-settings` (`138 096 B`).
- **Limitação explícita:** `2560×1440` não foi validada fisicamente porque o monitor disponível tem área máxima de `1920×1200`.
