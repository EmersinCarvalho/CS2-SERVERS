# Etapa 05 — Base CS2 e SteamCMD

[Índice das etapas](README.md) · Concluída (simulação + validação real completa do AppID `730` na [Etapa 13.1](etapa-13-validacao-integrada/13.1-instalacao-real.md)) · 13/12/2026

## O que foi implementado

1. **Validação e isolamento de caminhos (`Installation`)**
   - [Installation.cs](../src/CS2Servers.Core/Operations/Installation.cs) exige caminho local absoluto (recusa relativos, UNC `\\...` e raízes de disco como `C:\`) e rejeita ligações/reparse points na cadeia de diretórios.
   - `PrepareRoot()` nunca adota silenciosamente uma pasta não vazia preexistente: apenas aceita pastas vazias ou já marcadas com `.cs2servers-v2`. Isto impede interferência com a instalação V1 (`C:\CS2Manager`).
   - `AcquireMaintenance()` obtém bloqueio exclusivo em `maintenance.lock` e `AcquireRuntime()` obtém bloqueio partilhado de leitura, impedindo atualizar ou validar a base enquanto instâncias estiverem em execução e vice-versa.
   - `InspectAsync()` verifica preparação V2, `steamcmd.exe`, `cs2.exe` (`game/bin/win64/cs2.exe`), manifesto `steamapps/appmanifest_730.acf` (`buildid` positivo e `StateFlags` igual a `4` quando presente), espaço livre e estado em `operation.json`.

2. **Preparação do SteamCMD e instalação/atualização CS2**
   - Quando `steamcmd.exe` está ausente ou vazio, `InstallAsync()` transfere `https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip` e extrai para `<Root>\steamcmd`.
   - Executa `steamcmd.exe` através de [ProcessRunner.cs](../src/CS2Servers.Core/Operations/ProcessRunner.cs) com `+@ShutdownOnFailedCommand 1`, `+@NoPromptForPassword 1`, `+force_install_dir <BaseDirectory>`, `+login anonymous`, `+app_update 730 validate`, `+quit`.
   - Valida espaço livre antes de avançar: mínimo de **80 GiB** para instalação nova e **10 GiB** para atualização de uma base já verificada (alinhado com a V1 e injetável para testes).
   - Aceita apenas conclusão com código de saída `0`, confirmação explícita do SteamCMD (`Success! App '730' fully installed` ou `Success! App '730' already up to date`), `cs2.exe` não vazio e manifesto 730 válido.

3. **Progresso, erros, cancelamento e histórico**
   - A drenagem assíncrona em `ProcessRunner` limita linhas a 4096 caracteres e mata a árvore de processos (`process.Kill(true)`) no cancelamento.
   - O progresso apresentado na interface reporta apenas fase/percentagem numérica do SteamCMD, nunca saída arbitrária do processo.
   - `operation.json` é atualizado atomicamente antes (`Em curso…`) e depois (`Concluída`, `Cancelada` ou `Falha`). Se o gestor fechar abruptamente, `StatusAsync()` deteta `"Em curso"` com `maintenance.lock` livre e reporta `"Operação anterior interrompida. A base necessita de nova verificação."`.
   - `history.json` regista até 100 execuções (`InstallResult` com início, fim, estado e mensagem) com escrita atómica.
   - [InstallationWindow.cs](../src/CS2Servers.Desktop/InstallationWindow.cs) permite escolher pasta, verificar caminho imediatamente, iniciar instalação/atualização, cancelar operação (incluindo proteção ao fechar a janela enquanto corre) e consultar o histórico. A raiz escolhida é guardada em `%LOCALAPPDATA%\CS2Servers\V2\installation-path.txt`.

## Decisões tomadas

- **Sem adoção automática da V1:** recusar pastas não vazias sem `.cs2servers-v2` garante que `C:\CS2Manager` nunca é modificado por engano.
- **Limiar duplo de espaço livre:** 80 GiB na instalação inicial (o depósito CS2 ocupa ~67 GiB + área temporária) e 10 GiB em atualizações incrementais de base já validada.
- **Confirmação dupla de sucesso:** não basta `exitCode == 0`; exige-se mensagem de sucesso do SteamCMD, binário `cs2.exe` presente e `buildid`/`StateFlags` válidos no `appmanifest_730.acf`.

## Ficheiros relevantes

- [Installation.cs](../src/CS2Servers.Core/Operations/Installation.cs)
- [ProcessRunner.cs](../src/CS2Servers.Core/Operations/ProcessRunner.cs)
- [InstallationWindow.cs](../src/CS2Servers.Desktop/InstallationWindow.cs)
- [ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs) e [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml) (botão **Base CS2**)
- [InstallationTests.cs](../tests/CS2Servers.Core.Tests/InstallationTests.cs)

## Comandos executados e resultados reais

```powershell
.\.dotnet\dotnet.exe build CS2Servers.sln -c Release
.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build --no-restore
```

| Verificação | Tipo | Resultado observado |
| --- | --- | --- |
| Compilação Release (`CS2Servers.sln`) | Build | 0 erros, 0 avisos (SDK 10.0.405). |
| Testes automatizados (`Core.Tests` + `Desktop.Tests`) | Simulação | 60 aprovados (47 Core, 13 Desktop), 0 falhas. `InstallationTests` cobriu instalação, base já atualizada, falha, cancelamento, executável/manifesto inválidos, espaço insuficiente (80 GiB / 10 GiB), bloqueio de runtime vs manutenção, operação interrompida e rejeição de caminhos inválidos/não vazios. |
| Interface Windows (`Base CS2` → `Base CS2 e SteamCMD`) com `C:\CS2Manager` | UI real (só leitura) | Recusa confirmada: `pasta não vazia sem marca V2 (recusada na preparação)`, sem alterar a V1. |
| Interface Windows com diretório isolado `.local\lab-etapa05` | Real (SteamCMD) + UI | Descarregou e extraiu `steamcmd.exe` real de `steamcdn-a.akamaihd.net`, iniciou a verificação/atualização SteamCMD, aceitou **Cancelar operação**, apresentou `Cancelada — Operação cancelada. Base parcial ou anterior exige nova verificação.`, registou 1 entrada no histórico na UI e terminou com código `0`. Pasta temporária removida após o ensaio. |

## Pendências

- Validada na íntegra com SteamCMD e AppID `730` reais na [Etapa 13.1](etapa-13-validacao-integrada/13.1-instalacao-real.md) (`buildid 27215354`, `66,98 GiB`, cancelamento/retoma, `cs2.exe` e segunda verificação em `134,6 s`). Na [Etapa 13.8](etapa-13-validacao-integrada/13.8-estabilidade-otimizacao.md), adicionaram-se partilha de `HttpClient`, extração SteamCMD segura via `ArchiveSecurity.ExtractZipSafely`, cache em `InstallationWindow.SelectedRoot` e alinhamento visual ao tema escuro.
