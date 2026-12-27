# Entrega Instalável — CS2 Servers V2.2.5

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Sincronização dos estados](sincronizacao-estados-atualizacao.md) · [Correção do menu](correcao-menu-dashboard.md)

## Artefacto publicado

| Campo | Valor |
| --- | --- |
| **Versão** | `2.2.5` (`2.2.5.0`) |
| **Instalador** | `C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS\artifacts\releases\v2.2.5\CS2Servers-v2.2.5-win-x64-setup.exe` |
| **Tamanho** | `93 884 932` bytes |
| **SHA-256** | `97215f0f4d006e809167da34f83b5d636d75aefd3b6a5f32761456f611182173` |
| **Manifesto de checksums** | [`artifacts/releases/v2.2.5/SHA256SUMS.txt`](../artifacts/releases/v2.2.5/SHA256SUMS.txt) |
| **Desktop (`CS2Servers.Desktop.exe`)** | `2.2.5.0` (`134 807 228` bytes · SHA-256 `715fe7c3333d2c1fddddf0b97360a27b5fd8e0fe0b10def5d8df215a28e8f5c9`) |
| **Worker (`CS2Servers.Worker.exe`)** | `2.2.5.0` (`77 666 998` bytes · SHA-256 `818f535216aac4bea63d5553937693eeb7e9fd6ee16012776b90484daa30e03b`) |
| **Updater (`CS2Servers.Updater.exe`)** | `2.2.5.0` (`75 378 375` bytes · SHA-256 `1a0902b0a99e49eafa79d8ddf35e78971e740060b2924b801a68328d777ea02f`) |
| **Instalador (`FileVersion`)** | `2.2.5.0` |
| **Manifesto interno** | `.cs2servers-v2-install.json` (`version = "2.2.5"`, `numericVersion = "2.2.5.0"`) |
| **PDBs / caminhos locais na publicação** | `0` / `0` |

## Correções confirmadas no código incluído

- **Sincronização dos estados de atualização** ([`sincronizacao-estados-atualizacao.md`](sincronizacao-estados-atualizacao.md)):
  - `CentralUpdateCoordinatorService.SyncFromPersistedVerificationAsync()` (sem chamadas de rede, reconciliação unificada de Frameworks, Plugins, Base CS2, SteamCMD e Workshop).
  - `WorkerRuntimeEngine.GetUpdatesWithFreshSyncAsync()` e ação IPC `SyncFromDisk` em `NamedPipeIpcServer.cs`.
  - `CS2Fixes` opcional não instalado deixa de contaminar **Frameworks** para `?`; falhas de verificação passam a `Failed` com `UpdatePending = false`; indicador `Busy` rotativo.
  - Corrida de subscrição de eventos corrigida em `InstanceLifecycleManager.StartAsync`.
- **Correção visual dos menus de contexto** ([`correcao-menu-dashboard.md`](correcao-menu-dashboard.md)):
  - `OverridesDefaultStyle="True"` e template escuro próprio para `ContextMenu`, `MenuItem` e `{x:Static MenuItem.SeparatorStyleKey}` em `Controls.xaml` (sem faixa branca vertical Aero2).
  - Alinhamento `HorizontalOffset = -6` e `ContextMenuOpening` em `ServerCardControl` e `MainWindow` (`DetailMoreMenuBtn`), preservando todas as ações e confirmações.
- **Versionamento atualizado para `2.2.5` (`2.2.5.0`):** `Directory.Build.props`, `AppMetadata.cs`, `MainWindow.xaml.cs`, `installer/CS2ServersV2.iss`, `scripts/build-release.ps1`, `Stage14MetadataTests.cs` e `Stage156ReleaseTests.cs`.

## Comandos executados

```powershell
$env:DOTNET_ROOT = 'C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\ThirdParty\DotNet\10.0\win-x64'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
powershell -ExecutionPolicy Bypass -File scripts/build-release.ps1 -Version "2.2.5" -NumericVersion "2.2.5.0"
```

## Resultados dos testes automatizados

- `dotnet build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros** (`13,15 s`).
- `CS2Servers.Core.Tests`: **`202/202` aprovados** (`18 s`).
- `CS2Servers.Desktop.Tests`: **`98/98` aprovados** (`3 s`).
- `CS2Servers.Worker.Tests`: **`22/22` aprovados** (`7 s`).
- `CS2Servers.Updater.Tests`: **`13/13` aprovados** (`3 s`).
- **Total:** **`335/335` testes aprovados**, `0` falhas, `0` ignorados.

## Testes reais do instalador e da app instalada no Windows

Executados em diretórios descartáveis isolados (`AppInstall` e `CS2SERVERS_V2_DATA_DIR`), com cópia de segurança e restauro da chave `HKCU` de desinstalação para preservar intacta a instalação real (`%LOCALAPPDATA%\Programs\CS2 Servers V2\`):

| Cenário | Resultado |
| --- | --- |
| Instalação base `v2.2.4` em pasta descartável | Exit `0`, `Desktop`/`Worker`/`Updater` em `2.2.4.0` |
| **Atualização `v2.2.4 → v2.2.5` na mesma pasta** | Exit `0`, `Desktop`/`Worker`/`Updater` em **`2.2.5.0`**, SHA-256 de `instances.json` preservado (`True`) |
| **Desinstalação da `v2.2.5`** | Exit `0`, dados/configurações em `CS2SERVERS_V2_DATA_DIR` preservados (`True`) |
| **Reinstalação da `v2.2.5` na mesma pasta** | Exit `0`, `Desktop`/`Worker`/`Updater` em **`2.2.5.0`**, SHA-256 de `instances.json` preservado (`True`) |
| **Abertura da app instalada + versão em Sobre / Configurações** | `SettingsAppVersionText` = **`CS2 Servers V2 · v2.2.5 (Windows x64)`** · `AboutVersionText` = **`Versão 2.2.5 · Windows x64 · C# WPF · .NET 10`** |
| **Indicadores Dashboard ↔ Plugins e Extensões** | Semeado com `Plugins = UpdateAvailable (+1 pendente)` obsoleto e `Cs2Fixes = Unknown`; reconciliado automaticamente para `Plugins = UpToDate` (`Pending=False`, `1 instalado(s)`), `RightUpdPending` oculto (`0` pendências) |
| **Menu de três pontos (maximizada `1920×1032`)** | `Btn=537,369,32,32` → `Menu=531,401,196,200`, fundo escuro limpo, sem faixa branca |
| **Menu de três pontos (reduzida `960×640` junto às bordas)** | `Btn=1488,903,32,32` → `Menu=1482,703,196,200` (`InsideWorkArea=True`), invertido para cima sem cortes |
| **Estabilidade** | `crash.log` ausente (`CRASH_LOG_EXISTS=False`) |

O diretório temporário de teste foi removido e a entrada de registo `HKCU` original (`2.2.4`) foi restaurada com êxito.

## Verificações pendentes

- Validação visual nativa em monitores reais configurados a **125%** e **150%** de escala Windows (na sessão atual, a escala nativa é **100% / 96 DPI**, tendo **100% / 125% / 150%** sido validadas por renderização WPF STA `RenderTargetBitmap` em `ContextMenuStyleTests`).
- Ensaio prolongado de execução real sobre a instalação definitiva após o utilizador executar a atualização para `v2.2.5`.

## Posso instalar sobre a instalação atual?

**Sim.** Pode executar diretamente `C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS\artifacts\releases\v2.2.5\CS2Servers-v2.2.5-win-x64-setup.exe` sobre a sua instalação atual na mesma pasta (`%LOCALAPPDATA%\Programs\CS2 Servers V2`), garantindo previamente que o **CS2 Servers V2** e o **Worker** estão fechados (o `AppMutex` bloqueia a instalação enquanto a app estiver aberta). Todas as configurações, perfis, backups e bases CS2 são preservados. Após instalar, abra **`CS2Servers.Desktop.exe`** pelo atalho **CS2 Servers V2**.
