# Etapa 08 — Gestão e controlo dos servidores via RCON

[Índice das etapas](README.md) · Concluída (validada por simulação TCP, testes UI no Windows e compilação Release; validação contra `cs2.exe` real pendente das Etapas 05–07) · 13/12/2026

## Arquitetura e reutilização

A Etapa 08 assenta diretamente sobre os contratos criados nas etapas anteriores, sem introduzir dependências externas nem modificar a V1 (`C:\CS2Manager`):

- **Transporte RCON:** reutiliza [RconClient.cs](../src/CS2Servers.Core/Operations/RconClient.cs) através da interface `IRconClient` (`SystemRconClient` em produção), com protocolo Source RCON TCP sobre `127.0.0.1:<porta confirmada>`.
- **Identidade e credenciais:** reutiliza `InstanceLifecycleManager` (para confirmar `RunId`, `Generation`, `ConfirmedPort`, `IsIdentityConfirmed` e excluir instâncias paradas ou em `ExternalConflict`) e `ServerConfigGenerator.GetOrCreateRconPasswordAsync` (credencial persistida por instância em `.rcon.protected` cifrada com Windows DPAPI).

## Funcionalidades implementadas

### 1. Consola interativa (`RconService`)
- [RconService.cs](../src/CS2Servers.Core/Operations/RconService.cs) mantém uma sessão isolada por `instanceId`, com histórico de comandos limitado (`50` por omissão) e buffer de saída limitado (`250` entradas por omissão).
- Distingue visualmente na interface comandos enviados (`Command` em ciano), respostas (`Response`), erros (`Error` em coral) e avisos (`Info` em âmbar).
- Execução totalmente assíncrona com `SemaphoreSlim(1, 1)` por instância (impede comandos concorrentes na mesma instância sem bloquear as restantes).
- Suporta pesquisa por texto, limpeza da vista, cópia da consola filtrada e navegação pelo histórico com as setas **Cima/Baixo** (`PanelViewModel.NavigateHistoryUp/Down`, preservando o rascunho escrito).

### 2. Gestão rápida do servidor (`RconCommandBuilder`)
- Comandos CS2 Source 2 validados e gerados com sanitização de entrada:
  - **Alterar mapa:** `changelevel <mapa>` (com confirmação antes de executar).
  - **Reiniciar partida:** `mp_restartgame 1` (com confirmação).
  - **Consultar estado:** `status`.
  - **Executar CFG existente:** `exec <ficheiro.cfg>` a partir dos `.cfg` detetados em `game/csgo/cfg` (com confirmação).
  - **Enviar mensagem aos jogadores:** `say <mensagem>` (uma linha, até 200 caracteres).

### 3. Gestão de jogadores (`PlayerStatusParser`)
- [PlayerStatusParser.cs](../src/CS2Servers.Core/Operations/PlayerStatusParser.cs) tenta `status_json` e recorre a `status` em texto quando necessário.
- Suporta o formato JSON (`status_json`), o formato tabular atual do CS2 (`id time ping loss state rate adr 'name'`) e o formato `# userid "name" steamid ...`.
- Campos ausentes não são inventados: quando o texto de `status` não fornece `SteamID` ou duração (`[NoChan]`), apresenta `Desconhecido` (ou `BOT` para bots confirmados).
- Ações por linha na aba **Jogadores**: **Expulsar** (`kickid <userid> "<motivo>"`, com confirmação) e **Banir** (`banid <minutos> <userid|steamid> kick` + `writeid`, com seleção de duração e confirmação).

### 4. Segurança e isolamento
- Bloqueia envio RCON quando a instância está inativa, sem identidade confirmada (`ExternalConflict`) ou quando a porta esperada diverge da `ConfirmedPort`.
- Verifica `RunId` e `Generation` antes e depois do comando para descartar respostas se a execução mudar a meio.
- Proíbe comandos `rcon_password` / `sv_password` pela consola e aplica redação defensiva caso a resposta ou erro contenha o segredo RCON.
- Trata explicitamente timeout, falha de autenticação (`UnauthorizedAccessException`), perda de ligação e pacotes com tamanho inválido.

### 5. Interface organizada em 4 áreas
- [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml), [PanelStyles.xaml](../src/CS2Servers.Desktop/PanelStyles.xaml), [InstanceViewModel.cs](../src/CS2Servers.Desktop/ViewModels/InstanceViewModel.cs), [PanelViewModel.cs](../src/CS2Servers.Desktop/ViewModels/PanelViewModel.cs) e [ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs) organizam o painel individual da instância em quatro abas: **Visão geral**, **Consola**, **Jogadores** e **Configurações**.
- O modo de demonstração e os catálogos externos só de leitura mantêm apenas a **Visão geral** simples, ocultando as abas operacionais.

## Ficheiros relevantes

- [RconClient.cs](../src/CS2Servers.Core/Operations/RconClient.cs)
- [PlayerStatusParser.cs](../src/CS2Servers.Core/Operations/PlayerStatusParser.cs)
- [RconService.cs](../src/CS2Servers.Core/Operations/RconService.cs)
- [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml), [MainWindow.xaml.cs](../src/CS2Servers.Desktop/MainWindow.xaml.cs), [PanelStyles.xaml](../src/CS2Servers.Desktop/PanelStyles.xaml), [ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs)
- [InstanceViewModel.cs](../src/CS2Servers.Desktop/ViewModels/InstanceViewModel.cs), [PanelViewModel.cs](../src/CS2Servers.Desktop/ViewModels/PanelViewModel.cs)
- [RconServiceTests.cs](../tests/CS2Servers.Core.Tests/RconServiceTests.cs), [RconClientTests.cs](../tests/CS2Servers.Core.Tests/RconClientTests.cs), [PanelViewModelTests.cs](../tests/CS2Servers.Desktop.Tests/PanelViewModelTests.cs)

## Comandos executados, testes e resultados reais

```powershell
.\.dotnet\dotnet.exe build CS2Servers.sln -c Release
.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build --no-restore
.\.dotnet\dotnet.exe publish src/CS2Servers.Desktop -c Release -r win-x64 --self-contained true -o artifacts/CS2Servers-win-x64
```

| Verificação | Tipo | Resultado observado |
| --- | --- | --- |
| Compilação Release (`CS2Servers.sln`) | Build | `0` erros, `0` avisos (SDK 10.0.405). |
| Testes automatizados (`Core.Tests` + `Desktop.Tests`) | Simulação TCP + xUnit | **78 aprovados** (`62` Core, `16` Desktop), `0` falhas. `RconServiceTests` e `RconClientTests` validaram envio/receção TCP em duas instâncias simultâneas, isolamento de históricos e consolas, timeout, perda de ligação, pacote inválido, falha de autenticação, bloqueio concorrente, limites de memória (`10` entradas / `5` comandos), redação de segredos, builders de comandos seguros e parser de jogadores (`status_json`, CS2 texto, clássico, bots e resposta inválida). `PanelViewModelTests` validou isolamento de consola e navegação Up/Down no histórico com reposição do rascunho. |
| Interface publicada (`artifacts\CS2Servers-win-x64\CS2Servers.Desktop.exe`) | UI real (Windows 11) | Verificadas as 4 abas (`Visão geral`, `Consola`, `Jogadores`, `Configurações`), estado desativado dos controlos RCON com instância parada, palavra-passe apresentada sem exposição (`Não definida`), acessibilidade a `800×600` e `1366×768` (`IsOffscreen = False`), e fecho limpo com código `0`. |
| Consumo medido na UI publicada (5 s após redimensionamento para `1366×768`) | Medição real | CPU média: `1,867%`; RAM privada residente: `102,92 MiB`. |

## Limitações e pendências

- **Validação com `cs2.exe` real (Etapa 13.3 — 13/12/2026):** concluída para operação com servidor real e bots em [13.3 — Monitorização, consola e RCON real](etapa-13-validacao-integrada/13.3-monitorizacao-rcon-real.md), incluindo correções em `RconClient.cs` (pacotes `id=1003` agrupados do Source 2, limite `4 MiB` para `cvarlist` e resolução local estrita por `(PID, porta)` via `GetExtendedTcpTable`), `PlayerStatusParser.cs` (`status` bots e telemetria `status_json`), `RconService.cs` (`sv_setsteamaccount` e redação de `sv_password`), execução real das ações rápidas (`status`, `say`, `mp_restartgame 1`, `exec` CFG, `changelevel`) e expulsão real de bots (`kickid`).
- **Pendências explícitas:** sessão real com jogador humano e cliente CS2 ligado via `connect` (`SteamID`, latência, tempo humano, expulsão/banimento `banid` + `writeid`); timeouts/quedas abruptas a meio de pacote continuam cobertos por simulação TCP (`RconServiceTests`).
- **Instalação V1 (`C:\CS2Manager`):** intocada.
