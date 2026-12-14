# Validação Integrada — Etapas 05, 06 e 07

[Índice das etapas](README.md) · Interrompida a pedido do utilizador (`finalize`) durante a transferência real do AppID 730 · 13/12/2026

## Ambiente observado antes do ensaio

- **Sistema:** Windows 11 Pro x64, `15,63 GiB` de RAM total (`5,57 GiB` livres antes do ensaio), `411,25 GiB` livres em `C:\`.
- **Isolamento da V1 (`C:\CS2Manager`):** intacta no início e no fim (`instances.json` de `24/10/2026 19:59:09`, `cs2.exe` de `29/11/2026 23:58:02`).
- **Diretório exclusivo V2 previsto:** `%LOCALAPPDATA%\CS2Servers\V2\Laboratory`.

## O que foi executado e verificado

1. **Cliente RCON no Core (`RconClient`)**
   - Adicionado [RconClient.cs](../src/CS2Servers.Core/Operations/RconClient.cs) seguindo o protocolo Source RCON TCP utilizado pela V1 (`-usercon` / `+rcon_password`), com tratamento de pacotes vazios de autenticação e mensagens de erro sem exposição da palavra-passe.
   - Validado em [RconClientTests.cs](../tests/CS2Servers.Core.Tests/RconClientTests.cs) com servidor TCP local simulado (autenticação válida + comando `status`, rejeição de palavra-passe inválida sem expor segredos).

2. **Início da instalação real via interface (`artifacts\CS2Servers-win-x64\CS2Servers.Desktop.exe`)**
   - O executável autónomo abriu `Base CS2 e SteamCMD`, verificou `%LOCALAPPDATA%\CS2Servers\V2\Laboratory` (`411,2 GiB` livres, mínimo `80 GiB`) e iniciou a preparação/execução real do SteamCMD (`SteamCMD a verificar e instalar a base CS2…`).
   - A execução em curso (`task-243`) foi cancelada após o pedido `finalize` do utilizador. Os processos temporários (`CS2Servers.Desktop`, `steamcmd`) e a pasta parcial `Laboratory` foram limpos.

3. **Compilação, testes e publicação finais**
   - `.\.dotnet\dotnet.exe build CS2Servers.sln -c Release` → `0` avisos, `0` erros.
   - `.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build --no-restore` → **72 testes aprovados** (`57` em `CS2Servers.Core.Tests`, `15` em `CS2Servers.Desktop.Tests`), `0` falhas.
   - `.\.dotnet\dotnet.exe publish src/CS2Servers.Desktop -c Release -r win-x64 --self-contained true -o artifacts/CS2Servers-win-x64` → publicação concluída com sucesso.

## O que ficou pendente (não validado com CS2 real)

Por interrupção da transferência do AppID 730, permanecem pendentes de validação com `cs2.exe` real em laboratório V2:

- Transferência completa do AppID 730 via SteamCMD, cancelamento a meio da descarga com retoma e validação final de `cs2.exe` e `appmanifest_730.acf`.
- Arranque, paragem, reinício, falha por encerramento inesperado, reconciliação após reabertura e execução simultânea de duas instâncias com `cs2.exe` real.
- Leitura de logs reais do `cs2.exe`, métricas de CPU/RAM com 1 e 2 servidores CS2 ativos, comunicação RCON TCP contra `cs2.exe` real e ensaio prolongado de 30 minutos.
