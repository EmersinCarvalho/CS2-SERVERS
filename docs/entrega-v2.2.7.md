# Entrega Instalável — CS2 Servers V2.2.7

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Correção da CPU](correcao-monitorizacao-cpu.md) · [Notas de lançamento v2.2.7](release/v2.2.7.md)

## Artefactos publicados

| Campo | Valor |
| --- | --- |
| **Versão** | `2.2.7` (`2.2.7.0`) |
| **Instalador** | `C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS\artifacts\releases\v2.2.7\CS2Servers-v2.2.7-win-x64-setup.exe` |
| **Tamanho do instalador** | `93 915 196` bytes |
| **SHA-256 do instalador** | `065d8b5b678275f81bd30dd5be39a92c7ce4a4324ff8c78a1ed2d3537c6f9959` |
| **Manifesto de checksums** | [`artifacts/releases/v2.2.7/SHA256SUMS.txt`](../artifacts/releases/v2.2.7/SHA256SUMS.txt) |
| **Desktop (`CS2Servers.Desktop.exe`)** | `2.2.7.0` · `134 848 188` bytes · SHA-256 `47858fa9c110e23a9310e6ba4536e90740e9ed8d4c7114749f1e206ab2fba0a8` |
| **Worker (`CS2Servers.Worker.exe`)** | `2.2.7.0` · `77 666 998` bytes · SHA-256 `c42becba080320b8fb8d49430c5beee01bed13407cbe240cd1cf0a126ccafdb3` |
| **Updater (`CS2Servers.Updater.exe`)** | `2.2.7.0` · `75 378 375` bytes · SHA-256 `cf3b1b341dfb20706755dc93264109e8d221308a8cefd906480b6f3ec31855fd` |
| **Instalador (`FileVersion`)** | `2.2.7.0` |
| **Manifesto interno** | `.cs2servers-v2-install.json` (`version = "2.2.7"`, `numericVersion = "2.2.7.0"`) |
| **PDBs / caminhos locais (`EmersonPc`)** | `0` / `0` |
| **Versões anteriores preservadas** | `v2.0.0`, `v2.1.0`, `v2.2.0`, `v2.2.1`, `v2.2.2`, `v2.2.3`, `v2.2.4`, `v2.2.5`, `v2.2.6` (SHA-256 `v2.2.6`: `d14ad4383231f49a70a88706534fbfe2e333f5824b0ae3cee2934030aa4ea3e5`) |

## Comandos executados

```powershell
$env:DOTNET_ROOT = 'C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\ThirdParty\DotNet\10.0\win-x64'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
powershell -ExecutionPolicy Bypass -File scripts/build-release.ps1 -Version "2.2.7" -NumericVersion "2.2.7.0"
```

## Resultados dos testes automatizados

- `dotnet build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros** (`11,22 s`).
- `CS2Servers.Core.Tests`: **`204/204` aprovados** (`18 s`).
- `CS2Servers.Desktop.Tests`: **`106/106` aprovados** (`3 s`).
- `CS2Servers.Worker.Tests`: **`26/26` aprovados** (`8 s`).
- `CS2Servers.Updater.Tests`: **`13/13` aprovados** (`3 s`).
- **Total:** **`349/349` testes aprovados**, `0` falhas, `0` ignorados.

## Validação real no Windows

### 1. Monitorização da CPU/RAM/IPC (`artifacts\CS2Servers-v2.2.7-win-x64\`)

Validada em perfis temporários isolados (`CS2SERVERS_V2_DATA_DIR`), comparando diretamente com medição independente via `Get-Process` (`ΔTotalProcessorTime / (ΔWallTime × ProcessorCount) × 100` e `PrivateMemorySize64`):

- **Manual:** `Scope='Gestor · Worker (PID 13032)'` · `FirstCPU='1,0%'` · `CPU_After='0,0%'` · `RAM='23,8 MiB'` · `Lat='7,4 ms'` (`Get-Process`: `0,05%` / `23,8 MiB`).
- **Reinício do Desktop (Worker ativo):** `CPU='0,0%'` em `0,0 s` (imediato).
- **Paragem do Worker:** `Scope='Gestor · Worker offline'` · `CPU='Offline'`.
- **Semiautomático (`Assisted`):** `FirstCPU='1,1%'` · `CPU_After='0,0%'` · `RAM='23,7 MiB'` · `Lat='6,7 ms'` (`Get-Process`: `0,08%` / `23,8 MiB`).
- **Automático (`ConservativeAutonomous`):** `FirstCPU='1,0%'` · `CPU_After='0,0%'` · `RAM='23,6 MiB'` · `Lat='7,0 ms'` (`Get-Process`: `0,02%` / `23,6 MiB`).
- **Modo local (`CS2SERVERS_V2_DISABLE_WORKER=1`):** `Scope='Gestor · Modo local'` · `CPU='0,8%'` · `RAM='93,8 MiB'` (`Get-Process`: `0,19%` / `93,8 MiB`).

### 2. Verificação pendente do `setup.exe` em disco

A receita Inno Setup (`installer/CS2ServersV2.iss`) não foi alterada desde a validação completa da `v2.2.6` e compilou com êxito (`41,14 s`, `FileVersion=2.2.7.0`, SHA-256 verificado em `SHA256SUMS.txt`).

O ensaio descartável de execução do `CS2Servers-v2.2.7-win-x64-setup.exe` em disco **não foi executado** porque a instalação real do utilizador se encontrava aberta durante a validação (`CS2Servers.Desktop.exe` PID `10264`, Watchdog PID `23152`, Worker PID `3000` em `%LOCALAPPDATA%\Programs\CS2 Servers V2\`), mantendo ativo o mutex `Local\CS2ServersV2_AppRunning`. Nenhum processo ou dado do utilizador foi tocado.

## Como atualizar

1. Feche o **CS2 Servers V2** e pare o **Worker** (se estiver ativo).
2. Execute `artifacts\releases\v2.2.7\CS2Servers-v2.2.7-win-x64-setup.exe` mantendo a mesma pasta de instalação (`%LOCALAPPDATA%\Programs\CS2 Servers V2`).
3. Todos os servidores, configurações, plugins, perfis, históricos e base CS2 em `%LOCALAPPDATA%\CS2Servers\V2` são preservados.
