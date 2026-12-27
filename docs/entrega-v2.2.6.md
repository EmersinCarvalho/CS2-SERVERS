# Entrega Instalável — CS2 Servers V2.2.6

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Notas de lançamento v2.2.6](release/v2.2.6.md) · [Configurações (menu direito)](configuracoes-menu-lateral-direito.md)

## Artefactos publicados

| Campo | Valor |
| --- | --- |
| **Versão** | `2.2.6` (`2.2.6.0`) |
| **Instalador** | `C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS\artifacts\releases\v2.2.6\CS2Servers-v2.2.6-win-x64-setup.exe` |
| **Tamanho do instalador** | `93 909 191` bytes |
| **SHA-256 do instalador** | `d14ad4383231f49a70a88706534fbfe2e333f5824b0ae3cee2934030aa4ea3e5` |
| **Manifesto de checksums** | [`artifacts/releases/v2.2.6/SHA256SUMS.txt`](../artifacts/releases/v2.2.6/SHA256SUMS.txt) |
| **Desktop (`CS2Servers.Desktop.exe`)** | `2.2.6.0` · `134 844 092` bytes · SHA-256 `a70fa04b19e003dd9e33772632facbaf2712d4afbe429beb198742b38f079498` |
| **Worker (`CS2Servers.Worker.exe`)** | `2.2.6.0` · `77 666 998` bytes · SHA-256 `69f677efc6459ba4cac6e20afc539a571b39376b7b7f36f7a51d7fb643f2605e` |
| **Updater (`CS2Servers.Updater.exe`)** | `2.2.6.0` · `75 378 375` bytes · SHA-256 `cf4c78aca8d100ddf76170c802bd3e2f1177b8242fc7a6b5cccc5aba3618ab62` |
| **Instalador (`FileVersion`)** | `2.2.6.0` |
| **Manifesto interno** | `.cs2servers-v2-install.json` (`version = "2.2.6"`, `numericVersion = "2.2.6.0"`) |
| **PDBs / caminhos locais (`EmersonPc`)** | `0` / `0` |
| **Versões anteriores preservadas** | `v2.0.0`, `v2.1.0`, `v2.2.0`, `v2.2.1`, `v2.2.2`, `v2.2.3`, `v2.2.4`, `v2.2.5` (`SHA-256` `97215f0f...1182173` confirmado) |

### Conteúdo da publicação `artifacts/CS2Servers-v2.2.6-win-x64/`

A pasta publicada contém exclusivamente os 10 ficheiros de runtime necessários (zero ficheiros de desenvolvimento, zero `.pdb`, zero `.cs`/`.xml` de SDK):

- `CS2Servers.Desktop.exe`, `CS2Servers.Worker.exe`, `CS2Servers.Updater.exe`
- `.cs2servers-v2-install.json`
- `Demo\instances-4.json`
- Bibliotecas nativas WPF runtime: `D3DCompiler_47_cor3.dll`, `PenImc_cor3.dll`, `PresentationNative_cor3.dll`, `vcruntime140_cor3.dll`, `wpfgfx_cor3.dll`

## Alterações consolidadas desde a `v2.2.5`

- **Reformulação da página Configurações** ([`configuracoes-menu-lateral-direito.md`](configuracoes-menu-lateral-direito.md)):
  - Menu lateral direito recolhível (`☰`) com 10 secções (`220 DIP` aberta / `54 DIP` recolhida, `10/10` botões acessíveis por teclado e tooltip).
  - Pesquisa real central (`SettingsSearchCatalog`, `Ctrl+F` / `Escape`) com salto direto para a secção correspondente.
  - Três cartões selecionáveis em **Perfis de operação** (**Manual**, **Semiautomático**, **Automático**), separação **Arranque e Worker** / **Diagnóstico** (`Detalhes técnicos`), barra contextual **Guardar alterações / Descartar** e confirmação ao sair com rascunho.
  - Cinco correções visuais e funcionais detetadas durante a inspeção das capturas reais (`AutonomousModeView` em `TechnicalDiagnosticsOnly`, `SyncGovernanceControlsFromPanel()` offline, margens empilhadas em `800×600`, `ToString()`/`MinHeight` no `ComboBox` **Jogadores** e quebra de linha no cabeçalho da **Central de Diagnósticos**).
- **Atualização de versão para `2.2.6` (`2.2.6.0`):** `Directory.Build.props`, `installer/CS2ServersV2.iss`, `scripts/build-release.ps1`, `src/CS2Servers.Core/AppMetadata.cs`, `src/CS2Servers.Desktop/MainWindow.xaml.cs`, `tests/CS2Servers.Core.Tests/Stage14MetadataTests.cs` e `tests/CS2Servers.Desktop.Tests/Stage156ReleaseTests.cs`.

## Comandos executados

```powershell
$env:DOTNET_ROOT = 'C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\ThirdParty\DotNet\10.0\win-x64'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
powershell -ExecutionPolicy Bypass -File scripts/build-release.ps1 -Version "2.2.6" -NumericVersion "2.2.6.0"
```

## Resultados dos testes automatizados

- `dotnet build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros** (`12,64 s`).
- `CS2Servers.Core.Tests`: **`202/202` aprovados** (`19 s`).
- `CS2Servers.Desktop.Tests`: **`103/103` aprovados** (`4 s`).
- `CS2Servers.Worker.Tests`: **`22/22` aprovados** (`8 s`).
- `CS2Servers.Updater.Tests`: **`13/13` aprovados** (`3 s`).
- **Total:** **`340/340` testes aprovados**, `0` falhas, `0` ignorados.

## Validação real do instalador e da app instalada no Windows

Executada em diretórios descartáveis isolados (`CleanInstall`, `UpgradeInstall` e `CS2SERVERS_V2_DATA_DIR`), com cópia de segurança e restauro da chave `HKCU` de desinstalação e da entrada `Run` (preservando intacta a instalação real do utilizador e `C:\CS2Manager`).

Dados semeados no perfil de teste (8 ficheiros): `first-run-completed.txt` (`2.2.5`), `autonomous-settings.json`, `instances.json` (servidor ativo `Meu Servidor CS2` + arquivado `Servidor Arquivo Lab`), `governance-settings.json`, `plugins-metadata.json`, `extensions-verification-state.json`, `notifications-history.json` e `Backups\sample-backup.json`.

| Cenário | Resultado |
| --- | --- |
| **Instalação limpa `v2.2.6`** | Exit `0`, Desktop/Worker/Updater em **`2.2.6.0`**, manifesto `2.2.6.0`, `PDBs=0` |
| **Desinstalação limpa `v2.2.6`** | Exit `0` |
| **Instalação base `v2.2.5`** | Exit `0`, Desktop/Worker/Updater em `2.2.5.0`, manifesto `2.2.5.0`, `PDBs=0` |
| **Atualização `v2.2.5 → v2.2.6` na mesma pasta** | Exit `0`, Desktop/Worker/Updater em **`2.2.6.0`**, manifesto `2.2.6.0`, `PDBs=0`, **`8/8` ficheiros preservados byte a byte** |
| **Abertura real do `CS2Servers.Desktop.exe` instalado** | Servidor `Meu Servidor CS2` visível, **Configurações** exibe `CS2 Servers V2 · v2.2.6 (Windows x64)`, secção **Perfis de operação**, barra lateral direita recolhe/expande (`OpenBtnW=202 → CollapsedBtnW=36`), **Sobre** exibe `Versão 2.2.6 · Windows x64 · C# WPF · .NET 10`, fecho limpo e `crash.log` ausente |
| **Integridade de dados após abertura ao vivo** | `instances.json` migrado automaticamente para **`CS2V2-DPAPI-1`** (DPAPI `CurrentUser`), restantes **`7/7` ficheiros preservados byte a byte** |
| **Proteção de desinstalação com Worker ativo** | `unins000.exe` abortou corretamente (`InitializeUninstall returned False`) enquanto o Worker/Watchdog de teste segurava `worker.lock` |
| **Desinstalação após parar Worker de teste** | Exit `0` (mesmo com `worker.lock` órfão em disco), **`8/8` ficheiros preservados byte a byte** |
| **Reinstalação `v2.2.6` na mesma pasta** | Exit `0`, Desktop/Worker/Updater em **`2.2.6.0`**, manifesto `2.2.6.0`, `PDBs=0`, **`8/8` ficheiros preservados byte a byte** |
| **Desinstalação final `v2.2.6`** | Exit `0`, **`8/8` ficheiros preservados byte a byte** |

A chave `HKCU` de desinstalação original (`DisplayVersion=2.2.5`) e a entrada `HKCU\...\Run` foram restauradas no bloco `finally`, e os diretórios temporários de teste foram removidos.

## Observações

- Durante a validação foi detetada uma entrada pré-existente em `HKCU\...\Run\CS2ServersV2_Worker_Autostart` a apontar para uma pasta temporária antiga de teste de UI (`cs2v2-cfg-ui-4d02299d5b6b4523bd67bfb0a04eb5e6`); foi preservada e restaurada intacta pela validação. Ao abrir a `v2.2.6` instalada e ativar/desativar o arranque com o Windows em **Configurações → Arranque e Worker**, o registo é reconciliado automaticamente para o executável oficial.
- Como nas versões anteriores, o instalador e os executáveis não possuem assinatura digital Authenticode; o Windows SmartScreen pode pedir confirmação na primeira execução.
- Para atualizar a partir da `v2.2.5`, feche previamente o **CS2 Servers V2** e o **Worker** e execute `CS2Servers-v2.2.6-win-x64-setup.exe` mantendo a mesma pasta de instalação (`%LOCALAPPDATA%\Programs\CS2 Servers V2`).
