# Entrega Instalável — CS2 Servers V2.2.9

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Notas de lançamento v2.2.9](release/v2.2.9.md) · [Âmbito de plugins](plugins-ambito-por-instancia.md) · [Grelha de cartões](plugins-grelha-de-cartoes.md)

## Artefactos publicados

| Campo | Valor |
| --- | --- |
| **Versão** | `2.2.9` (`2.2.9.0`) |
| **Instalador** | `C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS\artifacts\releases\v2.2.9\CS2Servers-v2.2.9-win-x64-setup.exe` |
| **Tamanho do instalador** | `93 978 823` bytes |
| **SHA-256 do instalador** | `e7a7f696a9c5228acd5572786357a9c59da362d49f7689aac1afe176a6c6b4a9` |
| **Manifesto de checksums** | [`artifacts/releases/v2.2.9/SHA256SUMS.txt`](../artifacts/releases/v2.2.9/SHA256SUMS.txt) |
| **Desktop (`CS2Servers.Desktop.exe`)** | `2.2.9.0` · `134 987 452` bytes · SHA-256 `a60df88a7633c2421bb0e773f87a2c2b9fb9432dddda6f573b4ed88883c7dfa3` |
| **Worker (`CS2Servers.Worker.exe`)** | `2.2.9.0` · `77 728 438` bytes · SHA-256 `2d28761812cbe910fc6005d151170b0673cd723e5b959a4cd8d8dabe77e1771c` |
| **Updater (`CS2Servers.Updater.exe`)** | `2.2.9.0` · `75 439 815` bytes · SHA-256 `f19c21e85eaef4057f6d1ff2a3ed7c86639e35d913116dbf6cc0a185dcd9333c` |
| **Instalador (`FileVersion`)** | `2.2.9.0` |
| **Manifesto interno** | `.cs2servers-v2-install.json` (`version = "2.2.9"`, `numericVersion = "2.2.9.0"`) |
| **PDBs / caminhos locais (`EmersonPc`)** | `0` / `0` |
| **Versões anteriores preservadas** | `v2.0.0`, `v2.1.0`, `v2.2.0`, `v2.2.1`, `v2.2.2`, `v2.2.3`, `v2.2.4`, `v2.2.5`, `v2.2.6`, `v2.2.7`, `v2.2.8` |

## Conteúdo consolidado nesta entrega

1. **Isolamento real de plugins por instância (`+css_basepath` + NTFS Directory Junctions)** ([`docs/plugins-ambito-por-instancia.md`](plugins-ambito-por-instancia.md)):
   - Âmbitos `Global`, `Por instância (N)` e `Legado (por migrar)` com migração explícita, backup e rollback; frameworks **Metamod:Source**, **CounterStrikeSharp** e **CS2Fixes** permanecem na **Base partilhada**.
   - Validado anteriormente com duas instâncias `cs2.exe` reais simultâneas (`lab-scope-a:27115` e `lab-scope-b:27125`).
2. **Nova página Plugins e Extensões em grelha de cartões e janela larga de configuração** ([`docs/plugins-grelha-de-cartoes.md`](plugins-grelha-de-cartoes.md)):
   - Grelha responsiva de **3 / 2 / 1 colunas**, faixa mínima de dependências sem repetição, ação principal **`Detalhes`** / **`Configurar`** / **`Instalar`**, janela modal larga de 2 colunas (`860×680`) com escolha inline de âmbito e apenas configurações reais descobertas.
   - Inclui os ajustes da última revisão visual: filtro `"Todas as categorias"` sem corte, `RadioButton` teal escuro dedicado, mensagem `"Nenhuma alteração pendente nas instâncias afetadas."`, eliminação da repetição de rótulo na linha `Âmbito` e enquadramento completo de `RECURSOS E RECUPERAÇÃO`.
3. **Todas as correções da `v2.2.8`** ([`docs/entrega-v2.2.8.md`](entrega-v2.2.8.md)):
   - Atualização limpa sobre instalações legadas multi-ficheiro (`v2.0.0`/`v2.1.0`/`v2.2.0`), bloqueio de ficheiros desconhecidos, abertura da janela com DPI `PerMonitorV2` multi-monitor e refinamento de **Configurações → Geral**.

## Ficheiros de versionamento atualizados

- `Directory.Build.props` (`2.2.9` / `2.2.9.0`)
- `src/CS2Servers.Core/AppMetadata.cs` (fallback `2.2.9`; lido automaticamente por **Sobre** / `AboutWindow.cs`)
- `src/CS2Servers.Desktop/MainWindow.xaml.cs` (sufixo de preview `2.2.9`)
- `installer/CS2ServersV2.iss` (`2.2.9` / `2.2.9.0`, origem `CS2Servers-v2.2.9-win-x64`, saída `releases\v2.2.9`)
- `scripts/build-release.ps1` (parâmetros padrão `2.2.9` / `2.2.9.0`)
- `tests/CS2Servers.Core.Tests/Stage14MetadataTests.cs`
- `tests/CS2Servers.Desktop.Tests/Stage156ReleaseTests.cs`

## Comandos executados

```powershell
$env:DOTNET_ROOT = 'C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\ThirdParty\DotNet\10.0\win-x64'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\build-release.ps1" -Version "2.2.9" -NumericVersion "2.2.9.0"
```

## Resultados dos testes automatizados

- `dotnet build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros** (`15,11 s`).
- `CS2Servers.Core.Tests`: **`213/213` aprovados** (`18 s`).
- `CS2Servers.Desktop.Tests`: **`133/133` aprovados** (`5 s`).
- `CS2Servers.Worker.Tests`: **`26/26` aprovados** (`8 s`).
- `CS2Servers.Updater.Tests`: **`13/13` aprovados** (`3 s`).
- **Total:** **`385/385` testes aprovados**, `0` falhas, `0` ignorados.
- Compilação Inno Setup `6.7.3`: sucesso em **`57,531 s`** (`FileVersion=2.2.9.0`), `0` PDBs, `0` caminhos `EmersonPc`.

## Validação real no Windows e limitações

1. **Guarda `AppMutex` do instalador (`CS2Servers-v2.2.9-win-x64-setup.exe`):**
   - Durante os testes, a instalação real do utilizador encontrava-se aberta (`CS2Servers.Desktop.exe` `PID 15324` e `CS2Servers.Worker.exe` `PIDs 6444, 7324`), mantendo ativo `Local\CS2ServersV2_AppRunning`. Nenhum processo ou dado do utilizador foi encerrado ou alterado.
   - Executado o instalador em pasta descartável (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR="..." /LOG="..."`): **`ExitCode=1`**, **`0` ficheiros criados**, log Inno Setup registou `InitializeSetup returned False; aborting.` / `Got EAbort exception.`, confirmando a proteção contra substituição enquanto a aplicação está em execução.
2. **Paridade dos executáveis publicados (`artifacts/CS2Servers-v2.2.9-win-x64/`):**
   - `CS2Servers.Desktop.exe`, `CS2Servers.Worker.exe`, `CS2Servers.Updater.exe` e `CS2Servers-v2.2.9-win-x64-setup.exe`: todos com `FileVersion = 2.2.9.0`.
3. **Verificação da aplicação `2.2.9` em perfil e espelho temporários isolados (`VerifyApp` sobre o build Release `2.2.9`):**
   - **Sobre (`AboutWindow`):** `Versão 2.2.9 · Windows x64 · C# WPF · .NET 10`.
   - **Plugins e Extensões:** grelha em **3 colunas** (`1366×768`), 5 cartões (`CounterStrikeSharp`, `Metamod:Source`, `AdminTools`, `Brics`, `MapVotes`), faixa de dependências sem repetição e janela larga `Configurar · MapVotes` (`860×680`, `GlobalChecked=False`, `PerInstChecked=True`, `[lab-01] plugins\MapVotes\MapVotes.json`).
   - **Persistência de âmbito ao reabrir:** `MapVotes` migrado de `Por instância (2)` → `Global` → `MainWindow` fechado e reaberto → cartão apresentou **`Global`**.
   - Limpeza automática das pastas temporárias confirmada (`tempProfile=True`, `tempLab=True`).
4. **Limitações honestas:**
   - O ensaio completo de instalação sobre versão anterior, desinstalação e reinstalação em disco **não foi executado nesta rodada** porque `Local\CS2ServersV2_AppRunning` estava ativo na aplicação aberta do utilizador (`PID 15324`) e não deve ser contornado. A lógica do instalador (`installer/CS2ServersV2.iss`) não sofreu alterações funcionais desde a `v2.2.8` (onde os 3/3 cenários — `v2.1.0→v2.2.0→v2.2.8`, `v2.0.0→v2.2.8` e recusa de `minhas-notas.txt` — foram validados com sucesso).
   - O teste real com `cs2.exe` e RCON para isolamento de plugins não foi repetido nesta etapa de empacotamento; encontra-se registado em [`docs/plugins-ambito-por-instancia.md`](plugins-ambito-por-instancia.md).

## Como atualizar sobre a instalação atual

1. Feche o **CS2 Servers V2** e pare o **Worker** (se estiver ativo).
2. Execute:
   `C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS\artifacts\releases\v2.2.9\CS2Servers-v2.2.9-win-x64-setup.exe`
3. Mantenha a mesma pasta de instalação existente (incluindo instalações vindas de `v2.0.0`/`v2.1.0`/`v2.2.x`). Todos os servidores, configurações, plugins, perfis, históricos e base CS2 em `%LOCALAPPDATA%\CS2Servers\V2` serão preservados.
