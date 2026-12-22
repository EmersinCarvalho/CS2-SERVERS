# Entrega Instalável — CS2 Servers V2.2.3 (Reinstalação e Base Protegida)

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md) · [Diagnóstico técnico `v2.2.2`](reinstalacao-e-reparacao.md)

## Artefacto publicado

| Campo | Valor |
| --- | --- |
| **Versão** | `2.2.3` (`2.2.3.0`) |
| **Instalador** | `C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS\artifacts\releases\v2.2.3\CS2Servers-v2.2.3-win-x64-setup.exe` |
| **Tamanho** | `93 850 324` bytes |
| **SHA-256** | `109f2618d9e3d72fd5e9ccc0b65d1f857b162b48aa2bdf416068e4e936716c6a` |
| **Manifesto de checksums** | [`artifacts/releases/v2.2.3/SHA256SUMS.txt`](../artifacts/releases/v2.2.3/SHA256SUMS.txt) |
| **Desktop (`CS2Servers.Desktop.exe`)** | `2.2.3.0` (`134 711 484` bytes) |
| **Worker (`CS2Servers.Worker.exe`)** | `2.2.3.0` (`77 624 502` bytes) |
| **Updater (`CS2Servers.Updater.exe`)** | `2.2.3.0` (`75 339 975` bytes) |
| **Versões anteriores preservadas** | `v2.0.0`, `v2.1.0`, `v2.2.0`, `v2.2.1`, `v2.2.2` |

## Alterações incluídas na `v2.2.3`

### 1. Correções da `v2.2.2` confirmadas no instalador

Confirmado em [`installer/CS2ServersV2.iss`](../installer/CS2ServersV2.iss):

- `DirExistsWarning=no`, permitindo reinstalar na mesma pasta sem aviso enganador.
- `[UninstallDelete]` limitado exclusivamente a ficheiros/pastas residuais conhecidos da V2 (`current-version.json`, `.cs2servers-v2-install.json`, `*.tmp`, `.updater`, `logs`, `staging`, `Demo`), preservando sempre dados do utilizador e pastas desconhecidas.
- `ClassifyTargetDirectory` distinguindo instalação V2 válida (atualização), incompleta (reparação), resíduos V2 (reinstalação segura), pasta V1 (`C:\CS2Manager`, bloqueada) e ficheiros desconhecidos (bloqueados com listagem).
- Snapshot, verificação de paridade dos três executáveis e rollback em caso de falha.
- `ReconcileAutostartRegistry` mantendo `HKCU\...\Run\CS2ServersV2_Worker_Autostart` alinhado com o executável instalado.

### 2. Correção do estado contraditório na página **Base CS2**

- Em [`src/CS2Servers.Desktop/Views/Cs2BaseView.xaml.cs`](../src/CS2Servers.Desktop/Views/Cs2BaseView.xaml.cs), `AssessSafety()` passou a ser avaliado **antes** de preencher `StatusKpiCard` e `InstallStateText`:
  - Quando o caminho configurado pertence à V1 (`BlockedV1Path`), o estado principal apresenta **`Caminho protegido`** com subtítulo **`Operações bloqueadas (pasta da V1)`**, o aviso `BaseSafetyBanner` fica visível e o botão **Instalar / atualizar e verificar** fica desativado.
  - Quando a pasta tem propriedade incerta (`UncertainOwnership`), o estado principal apresenta **`Propriedade incerta`** e bloqueia operações.
  - A deteção de ficheiros (`cs2.exe`, manifesto AppID 730, SteamCMD) continua disponível apenas como informação secundária/informativa.
- Em [`src/CS2Servers.Core/Operations/Installation.cs`](../src/CS2Servers.Core/Operations/Installation.cs), `InspectAsync()` impede que `IsBaseVerified` seja `true` para qualquer caminho V1.

### 3. Correção de lock órfão (`worker.lock` / `maintenance.lock`) no instalador

Durante a validação real da `v2.2.3`, detetou-se que a versão anterior de `HasActiveWorkerLock()` e `HasActiveInstallOperation()` verificava apenas a existência do ficheiro (`FileExists`) ou texto em `operation.json` — o que bloquearia desinstalação/reinstalação caso um Worker ou SteamCMD fosse interrompido abruptamente e deixasse um ficheiro órfão no disco.

Em [`installer/CS2ServersV2.iss`](../installer/CS2ServersV2.iss), foi adicionado `IsFileWriteLocked(const FilePath: string): Boolean`, que tenta abrir o ficheiro com `TFileStream.Create(FilePath, fmOpenReadWrite)`:

- Se o processo estiver realmente ativo (`WorkerSingleInstanceGuard` com `FileShare.Read` ou `Installation.AcquireMaintenance()` com `FileShare.None`), o ficheiro está bloqueado e a operação é recusada.
- Se o ficheiro for apenas um resíduo órfão após falha/encerramento forçado, o instalador/desinstalador prossegue com segurança.

Este comportamento ficou comprovado na prática durante os testes: a `v2.2.3` desinstalou e atualizou com `worker.lock` órfão presente (`ExitCode = 0`), enquanto o instalador antigo `v2.2.2` falhou com `ExitCode = 1` perante o mesmo ficheiro órfão.

## Comandos executados

```powershell
# Compilação Release (-warnaserror), testes completos, publicação autónoma sem PDB e geração do instalador
$env:DOTNET_ROOT = 'C:\Program Files\Epic Games\UE_5.8\Engine\Binaries\ThirdParty\DotNet\10.0\win-x64'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
powershell -ExecutionPolicy Bypass -File scripts/build-release.ps1 -Version "2.2.3" -NumericVersion "2.2.3.0"

# Validação real dos cenários do instalador e abertura isolada da aplicação instalada
powershell -ExecutionPolicy Bypass -File verify-v223.ps1 -RepoRoot "C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS"
```

## Resultados da compilação e testes automatizados

- `dotnet build CS2Servers.sln -c Release -warnaserror`: **0 avisos, 0 erros**.
- `CS2Servers.Core.Tests`: **197/197 aprovados** (inclui `InstallationInspectAsync_NeverMarksV1PathAsVerified`).
- `CS2Servers.Desktop.Tests`: **85/85 aprovados** (inclui `Cs2BaseView_BlocksV1PathAndUnknownFiles_ShowingSafetyBanner` verificando `Caminho protegido`, `Propriedade incerta` e ficheiros como informação secundária).
- `CS2Servers.Worker.Tests`: **22/22 aprovados**.
- `CS2Servers.Updater.Tests`: **13/13 aprovados**.
- **Total:** **317/317 testes aprovados**, `0` PDBs e `0` caminhos locais (`EmersonPc`) na publicação.

## Resultados dos testes reais do instalador e da aplicação instalada

Todos os testes foram executados em pastas descartáveis (`%TEMP%\cs2v2-verify-*`), com snapshot e restauro das chaves `HKCU\...\Uninstall` e `HKCU\...\Run`, e perfil isolado via `CS2SERVERS_V2_DATA_DIR`.

| Cenário | ExitCode | Resultado | Detalhes observados |
| --- | --- | --- | --- |
| 1. Instalação limpa | `0` | **PASS** | `Desktop=2.2.3.0`, `Worker=2.2.3.0`, `Updater=2.2.3.0`, `.cs2servers-v2-install.json` e `unins000.exe` presentes. |
| 2. Desinstalação + preservação de dados | `0` | **PASS** | Executáveis removidos; dados isolados preservados. |
| 3. Reinstalação na mesma pasta (com resíduos V2) | `0` | **PASS** | Pasta reutilizada com `.updater`, `current-version.json` e `leftover.tmp`; `Desktop/Worker/Updater = 2.2.3.0`; dados preservados. |
| 3b. Desinstalação com `worker.lock` órfão | `0` | **PASS** | `worker.lock` órfão presente; `v2.2.3` validou ausência de bloqueio ativo e permitiu desinstalar. |
| 4. Atualização `2.2.2 → 2.2.3` (mesma pasta) | `0` | **PASS** | Atualização direta sem desinstalar antes; `Desktop/Worker/Updater = 2.2.3.0`; sem pastas de backup residuais; dados preservados. |
| 5. Reparação (`CS2Servers.Worker.exe` ausente) | `0` | **PASS** | `Worker.exe` restaurado com `2.2.3.0`; paridade total dos 3 executáveis. |
| 6. Rejeição de pasta com ficheiros desconhecidos | `1` | **PASS** | `meu-ficheiro-importante.txt` preservado; `0` executáveis criados. *(Nota: em `/VERYSILENT` o `MsgBox` com os nomes dos ficheiros é suprimido por design; no modo interativo o instalador lista os ficheiros bloqueadores.)* |
| 7. Rejeição do caminho V1 (`C:\CS2Manager`) | `1` | **PASS** | Bloqueado antes de qualquer escrita; V1 intacta. |
| 8. Abertura real da app instalada (`v2.2.3`, perfil isolado) | `0` | **PASS** | `instances.json` carregado (`Servidor Guardado Teste` visível), `Worker` `2.2.3.0` (`PID=27168`), página **Base CS2** apresentou `BaseStatusKpi = "Caminho protegido"`, banner V1 visível, `StartInstall` desativado e `crash.log` ausente. |

### Integridade do ambiente real após os testes

- Instalação real do utilizador: `2.2.1.0` (inalterada; `HKCU DisplayVersion = 2.2.1`).
- Perfil real (`%LOCALAPPDATA%\CS2Servers\V2`): `25` ficheiros antes / `25` depois.
- Instalação V1 (`C:\CS2Manager`): `6` entradas antes / `6` depois.
- Pasta temporária descartável removida (`TempRoot removed: True`).
- Nenhuma base CS2 foi copiada, movida, eliminada ou descarregada.

## Como instalar sobre a versão atual (`v2.2.1`)

Pode executar [`CS2Servers-v2.2.3-win-x64-setup.exe`](../artifacts/releases/v2.2.3/CS2Servers-v2.2.3-win-x64-setup.exe) **diretamente por cima da instalação atual**, sem desinstalar antes:

1. Feche o **CS2 Servers V2** e pare o **Worker** (se estiver ativo nas **Definições → Autonomia**), garantindo que não existe nenhuma operação SteamCMD em curso.
2. Execute o instalador `v2.2.3` mantendo a pasta atual da aplicação.
3. O instalador deteta a instalação V2 existente, atualiza Desktop, Worker e Updater para `2.2.3.0`, preserva `%LOCALAPPDATA%\CS2Servers\V2` e reconcilia o arranque automático no registo.
