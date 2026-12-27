# Entrega Instalável — CS2 Servers V2.2.8

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Notas de lançamento v2.2.8](release/v2.2.8.md) · [Abertura e DPI](janela-startup-dpi-multimonitor.md) · [Configurações → Geral](configuracoes-geral-refinamento.md)

## Artefactos publicados

| Campo | Valor |
| --- | --- |
| **Versão** | `2.2.8` (`2.2.8.0`) |
| **Instalador** | `C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS\artifacts\releases\v2.2.8\CS2Servers-v2.2.8-win-x64-setup.exe` |
| **Tamanho do instalador** | `93 916 704` bytes |
| **SHA-256 do instalador** | `c4ff15090173a9e66eef702803a78b48344fed0f64caa6b83d3808e17fb33384` |
| **Manifesto de checksums** | [`artifacts/releases/v2.2.8/SHA256SUMS.txt`](../artifacts/releases/v2.2.8/SHA256SUMS.txt) |
| **Desktop (`CS2Servers.Desktop.exe`)** | `2.2.8.0` · `134 868 668` bytes · SHA-256 `6362dc03c1cb9816c50cd83afdc5d7c3369a84730d54e5eb922994905249a362` |
| **Worker (`CS2Servers.Worker.exe`)** | `2.2.8.0` · `77 666 998` bytes · SHA-256 `5f7ec1ca4d8f74208b4b1b2fe175c66c0d89c870c6e31666c32518c0228ca395` |
| **Updater (`CS2Servers.Updater.exe`)** | `2.2.8.0` · `75 378 375` bytes · SHA-256 `47dfca76a7bcefd2956a74ba0b171ebdb362c6660603a96634e38155fa304c7e` |
| **Instalador (`FileVersion`)** | `2.2.8.0` |
| **Manifesto interno** | `.cs2servers-v2-install.json` (`version = "2.2.8"`, `numericVersion = "2.2.8.0"`) |
| **PDBs / caminhos locais (`EmersonPc`)** | `0` / `0` |
| **Versões anteriores preservadas** | `v2.0.0`, `v2.1.0`, `v2.2.0`, `v2.2.1`, `v2.2.2`, `v2.2.3`, `v2.2.4`, `v2.2.5`, `v2.2.6`, `v2.2.7` (SHA-256 `v2.2.7`: `065d8b5b678275f81bd30dd5be39a92c7ce4a4324ff8c78a1ed2d3537c6f9959`) |

## Causa raiz e correção (`installer/CS2ServersV2.iss`)

Ao tentar instalar a `v2.2.7` num computador com `v2.2` instalada sobre `v2.0.0`/`v2.1.0`, o instalador recusava a pasta com:

> `Destino recusado: ficheiros desconhecidos encontrados (Accessibility.dll, clretwrc.dll, clrgc.dll, clrgcexp.dll, clrjit.dll, coreclr.dll, createdump.exe, cs, CS2Servers.Core.dll, CS2Servers.Desktop.deps.json (+241 mais)). Escolha outra pasta.`

As versões `v2.0.0` e `v2.1.0` eram distribuídas como pastas multi-ficheiro self-contained `.NET 10` (`260` entradas). Quando `v2.2.0`/`v2.2.1` passaram a single-file, os `251` ficheiros legados (DLLs `.NET`, `createdump.exe`, `*.deps.json`, `*.runtimeconfig.json` e 13 pastas de satélite de idioma) permaneceram no diretório.

Alterações aplicadas em [`installer/CS2ServersV2.iss`](../installer/CS2ServersV2.iss):

- `IsLegacyMultiFileV2Directory`: identifica diretórios legados pela presença de `CS2Servers.Core.dll`, `CS2Servers.Desktop.deps.json` ou `CS2Servers.Desktop.runtimeconfig.json`.
- `IsRecognizedLegacyMultiFileV2Entry`: reconhece exclusivamente as 13 pastas de satélite (`cs`, `de`, `es`, `fr`, `it`, `ja`, `ko`, `pl`, `pt-br`, `ru`, `tr`, `zh-hans`, `zh-hant`), `runtimes`, `createdump.exe`, `*.deps.json`/`*.runtimeconfig.json` conhecidos do CS2 Servers e ficheiros `.dll`.
- `ClassifyTargetDirectory`: aceita esses resíduos apenas quando `IsLegacyMultiFileV2Directory` é verdadeiro e classifica `IsLegacyMultiFile and HasDesktop` como `upgrade`. Ficheiros desconhecidos continuam a bloquear a operação.
- `CleanupLegacyMultiFileEntries`: chamado em `CurStepChanged(ssPostInstall)` **apenas após** verificar paridade `2.2.8.0` dos 3 executáveis e do manifesto `.cs2servers-v2-install.json`, recolhendo as entradas para remoção segura após fechar `FindRec`.

## Conteúdo consolidado nesta entrega

1. **Correção de atualização a partir de instalações legadas multi-ficheiro** (`v2.0.0`, `v2.1.0`, `v2.2.0`/`v2.2.1` sobre `v2.0.0`/`v2.1.0`).
2. **Abertura da janela, DPI Per-Monitor V2 e multi-monitor** ([`docs/janela-startup-dpi-multimonitor.md`](janela-startup-dpi-multimonitor.md)).
3. **Refinamento visual de Configurações → Geral** ([`docs/configuracoes-geral-refinamento.md`](configuracoes-geral-refinamento.md)).

## Comandos executados

```powershell
$env:DOTNET_ROOT = 'C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\ThirdParty\DotNet\10.0\win-x64'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
powershell -NoProfile -ExecutionPolicy Bypass -File "scripts\build-release.ps1" -Version "2.2.8" -NumericVersion "2.2.8.0"
```

## Resultados dos testes automatizados

- `dotnet build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros** (`22,27 s`).
- `CS2Servers.Core.Tests`: **`204/204` aprovados** (`23 s`).
- `CS2Servers.Desktop.Tests`: **`122/122` aprovados** (`11 s`).
- `CS2Servers.Worker.Tests`: **`26/26` aprovados** (`12 s`).
- `CS2Servers.Updater.Tests`: **`13/13` aprovados** (`6 s`).
- **Total:** **`365/365` testes aprovados**, `0` falhas, `0` ignorados.
- Publicação autónoma single-file + Inno Setup `6.7.3` (`61,750 s`): `0` PDBs, `0` caminhos `EmersonPc`.

## Validação real do instalador no Windows (isolada)

Executada em pasta descartável (`%TEMP%\cs2v2-rel228-*`) com `CS2SERVERS_V2_DATA_DIR` apontado para perfil temporário, backup/restauro automático de `HKCU Uninstall` e `HKCU Run`, sem tocar em `C:\CS2Manager`, `%LOCALAPPDATA%\CS2Servers\V2`, `%LOCALAPPDATA%\Programs\CS2 Servers V2` ou nos processos Worker ativos do utilizador (`PIDs 6444, 7324`).

| Cenário | Passos e resultado |
| --- | --- |
| **1. `v2.1.0 → v2.2.0 → v2.2.8` + ciclo completo** | `v2.1.0` (`ExitCode=0`, `260` entradas) → `v2.2.0` (`ExitCode=0`, `262` entradas residuais) → `v2.2.8` (`ExitCode=0`, `12` entradas limpas, `2.2.8.0`, dados preservados byte-a-byte) → uninstall (`ExitCode=0`, `0` entradas restantes, dados preservados) → reinstall `v2.2.8` (`ExitCode=0`, `12` entradas limpas) → uninstall final (`ExitCode=0`, dados preservados). |
| **2. `v2.0.0 → v2.2.8` direto** | `v2.0.0` (`ExitCode=0`, `260` entradas) → `v2.2.8` (`ExitCode=0`, `12` entradas limpas, `2.2.8.0`, dados preservados byte-a-byte) → uninstall (`ExitCode=0`, dados preservados). |
| **3. Guarda de segurança (`v2.1.0` + `minhas-notas.txt`)** | `v2.1.0` (`ExitCode=0`) + ficheiro desconhecido `minhas-notas.txt` → `v2.2.8` **recusou (`ExitCode=1`)** (`InitializeSetup returned False; aborting.`) e deixou `minhas-notas.txt` intacto. |

As 12 entradas finais limpas em `v2.2.8` são: `.cs2servers-v2-install.json`, `CS2Servers.Desktop.exe`, `CS2Servers.Updater.exe`, `CS2Servers.Worker.exe`, `D3DCompiler_47_cor3.dll`, `Demo`, `PenImc_cor3.dll`, `PresentationNative_cor3.dll`, `unins000.dat`, `unins000.exe`, `vcruntime140_cor3.dll`, `wpfgfx_cor3.dll`.

## Como atualizar

1. Feche o **CS2 Servers V2** e pare o **Worker** (se estiver ativo).
2. Execute `artifacts\releases\v2.2.8\CS2Servers-v2.2.8-win-x64-setup.exe` escolhendo a mesma pasta de instalação existente (mesmo com resíduos de `v2.0.0`/`v2.1.0`).
3. Todos os servidores, configurações, plugins, perfis, históricos e base CS2 em `%LOCALAPPDATA%\CS2Servers\V2` são preservados.
