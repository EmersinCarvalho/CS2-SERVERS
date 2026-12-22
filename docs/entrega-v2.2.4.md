# Entrega Instalável — CS2 Servers V2.2.4

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Persistência da verificação](plugins-persistencia-verificacao.md) · [Reformulação Base CS2](base-cs2-reformulacao-visual.md)

## Artefacto publicado

| Campo | Valor |
| --- | --- |
| **Versão** | `2.2.4` (`2.2.4.0`) |
| **Instalador** | `C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS\artifacts\releases\v2.2.4\CS2Servers-v2.2.4-win-x64-setup.exe` |
| **Tamanho** | `93 890 388` bytes |
| **SHA-256** | `2e80f5c4523334ee3636285bbd1439c13a336218bd74993a115567ab7e418566` |
| **Manifesto de checksums** | [`artifacts/releases/v2.2.4/SHA256SUMS.txt`](../artifacts/releases/v2.2.4/SHA256SUMS.txt) |
| **Desktop (`CS2Servers.Desktop.exe`)** | `2.2.4.0` (`134 789 820` bytes) |
| **Worker (`CS2Servers.Worker.exe`)** | `2.2.4.0` (`77 649 590` bytes) |
| **Updater (`CS2Servers.Updater.exe`)** | `2.2.4.0` (`75 365 063` bytes) |
| **Instalador (`FileVersion`)** | `2.2.4.0` |
| **PDBs / caminhos locais na publicação** | `0` / `0` |

## Confirmação das correções incluídas

- **Persistência da verificação de plugins e frameworks** ([`plugins-persistencia-verificacao.md`](plugins-persistencia-verificacao.md)): confirmada em `FrameworkManagerService.cs` (`extensions-verification-state.json`, `CheckAndPersistReleasesAsync`), `PluginManagerService.cs` (`CheckedBaseRoot`, `CheckedInstalledVersion`, gravação de falhas e correção em `RollbackMetadataAsync`), `BasePathSafetyValidator.cs`, `ExtensionModels.cs`, `ExtensionComponentItem.cs` e `ExtensionsView.xaml.cs`.
- **Reformulação visual da página Base CS2 e SteamCMD** ([`base-cs2-reformulacao-visual.md`](base-cs2-reformulacao-visual.md)).
- **Correções de reinstalação, reparação, base protegida (`Caminho protegido`) e locks órfãos (`IsFileWriteLocked`)** das entregas `v2.2.2` / `v2.2.3`.
- **Ajuste de teste:** em `tests/CS2Servers.Updater.Tests/Stage166COperationalTests.cs`, o fixture sintético de versão futura foi atualizado de `2.3.0-lab.5` para `9.0.0-lab.5`.

## Comandos executados

```powershell
# 1. Compilação Release (-warnaserror), suíte completa, publicação autónoma e instalador Inno Setup
$env:DOTNET_ROOT = 'C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\ThirdParty\DotNet\10.0\win-x64'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
powershell -ExecutionPolicy Bypass -File scripts/build-release.ps1 -Version "2.2.4" -NumericVersion "2.2.4.0"

# 2. Teste real na UI (Verificar atualizações -> sair -> voltar -> fechar -> reabrir) em perfil/base descartáveis
powershell -ExecutionPolicy Bypass -File verify-v224-live-check.ps1 -ExePath "C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS\artifacts\CS2Servers-v2.2.4-win-x64\CS2Servers.Desktop.exe"
```

## Resultados dos testes automatizados

- `dotnet build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros**.
- `CS2Servers.Core.Tests`: **`199/199` aprovados**.
- `CS2Servers.Desktop.Tests`: **`91/91` aprovados**.
- `CS2Servers.Worker.Tests`: **`22/22` aprovados**.
- `CS2Servers.Updater.Tests`: **`13/13` aprovados**.
- **Total:** **`325/325` testes aprovados**, `0` falhas, `0` ignorados.

## Resultado do teste real na interface Windows (`Verificar → sair → voltar → fechar → reabrir`)

Executado sobre os mesmos binários publicados incluídos no instalador (`artifacts\CS2Servers-v2.2.4-win-x64\CS2Servers.Desktop.exe`), com `CS2SERVERS_V2_DATA_DIR` e base CS2 descartáveis e consulta real ao GitHub através do botão **`Verificar atualizações`** (`ExtHeaderCheckUpdatesBtn`):

| Fase | Metamod:Source (faixa) | CounterStrikeSharp (faixa) | Hora exibida (detalhes) |
| --- | --- | --- | --- |
| `0_INITIAL` (sem verificação prévia) | `Não verificado` | `Não verificado` | *(vazio)* |
| `1_AFTER_REAL_CHECK` | **`Atualizado`** | `Falha` *(aviso de compatibilidade/PLAPI na base sintética)* | **`21/12/2026 23:04`** |
| `2_AFTER_LEAVE_RETURN` (Dashboard → voltar) | **`Atualizado`** | `Falha` | **`21/12/2026 23:04`** |
| `3_AFTER_RESTART` (fechar e reabrir) | **`Atualizado`** | `Falha` | **`21/12/2026 23:04`** |

- Ficheiro persistido criado: `extensions-verification-state.json` (`2 594` bytes).
- `CRASH_LOG_EXISTS=False`, `TMP_REMOVED=True`.

## Teste do instalador no Windows e limitação atual

- Durante esta execução, a sua aplicação **CS2 Servers V2** já estava em execução (`CS2Servers.Desktop.exe` `PID 28680`, `CS2Servers.Worker.exe` `PID 11212` e `20296`).
- Por segurança, o processo em execução **não foi fechado nem interrompido**, e `AppMutex` (`Local\CS2ServersV2_AppRunning`) não foi contornado.
- Confirmou-se que o instalador `v2.2.4` respeita corretamente o `AppMutex`: `SETUP_EXIT_WITH_APP_RUNNING=1`, `DIR_CREATED=False` (nenhum ficheiro escrito enquanto a app está aberta).
- **Limitação transparente:** os cenários de instalação/atualização/reinstalação em pastas descartáveis sobre a versão anterior (`v2.2.3 → v2.2.4`) **não puderam ser executados nesta sessão** enquanto a app esteve aberta. O script do instalador (`CS2ServersV2.iss`) manteve intacta toda a lógica de atualização/reinstalação/reparação/preservação de dados já validada em `9/9` cenários na [`v2.2.3`](entrega-reinstalacao-app.md).

## Qual executável abrir após instalar

Após fechar o CS2 Servers V2 (e o Worker, se ativo) e executar `CS2Servers-v2.2.4-win-x64-setup.exe` sobre a pasta atual, abra **`CS2Servers.Desktop.exe`** (através do atalho **CS2 Servers V2** no menu Iniciar ou no ambiente de trabalho). Não é necessário abrir `CS2Servers.Worker.exe` nem `CS2Servers.Updater.exe` manualmente.
