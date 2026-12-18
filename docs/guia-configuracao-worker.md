# Guia de Configuração do Worker — CS2 Servers V2

[Voltar ao índice](README.md) · [Funcionamento Autónomo](guia-funcionamento-autonomo.md)

## Parâmetros e Arranque Automático Windows

- O **Worker (`CS2Servers.Worker.exe`)** executa sempre sob a conta Windows atual (`CurrentUser`) para aceder às credenciais cifradas com Windows DPAPI (`RCON`, `instances.json`, webhooks Discord) sem exigir privilégios administrativos nem contas `LocalSystem`.
- **Flags suportadas:**
  - `--watchdog`: inicia o supervisor de recuperação automática do processo Worker.
  - `--data-dir "<diretório>"` (ou variável `CS2SERVERS_V2_DATA_DIR`): isola um diretório alternativo de perfis, logs e pipes IPC.
  - `--diagnostic` / `--console`: anexa consola para diagnóstico local.
  - `--stop-servers-on-exit`: termina os processos CS2 geridos se o processo anfitrião receber encerramento direto.
- **Arranque automático por utilizador:** em **Configurações → 3. Autonomia**, ativar *Iniciar com o Windows* escreve exclusivamente em `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (`CS2ServersV2_Worker_Autostart`) utilizando `--watchdog` — aplica-se quando o utilizador atual inicia sessão no Windows.
- **Comunicação IPC:** `Named Pipes` com scope por diretório + SID do utilizador e `PipeOptions.CurrentUserOnly`.
