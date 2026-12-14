# Etapa 06 — Ciclo de vida das instâncias

[Índice das etapas](README.md) · Concluída (validada por simulação, processo filho Windows real e UI; teste com `cs2.exe` real pendente da base de laboratório) · 13/12/2026

## O que foi implementado

1. **Geração de configuração e segredos (`ServerConfigGenerator`)**
   - [ServerConfigGenerator.cs](../src/CS2Servers.Core/Operations/ServerConfigGenerator.cs) extrai o perfil de arranque a partir do JSON validado da V2 (`ProfileStore`), incluindo `password` e `customOptions` sem expor segredos no modelo de lista (`CatalogInstance`).
   - Gera e persiste um segredo RCON de 64 hexadecimais por instância em `<Root>\instances\<id>\.rcon.protected`, cifrado em repouso via Windows DPAPI (`ProfileProtection`).
   - Escreve atomicamente `<BaseDirectory>\game\csgo\cfg\servermaster-<id>.cfg` com escaping de aspas/barras/quebras de linha, valores base (`sv_cheats 0`, `sv_lan 0`, `sv_hibernate_when_empty 0`, `mp_overtime_enable 1`) e `customOptions` filtradas contra diretivas reservadas (`maxplayers`, `mp_maxplayers`, `rcon_password`, `mm_extra_addons`, `mm_addon_mount_download`).
   - Constrói os argumentos de arranque por modo (`casual`, `competitive`, `wingman`, `deathmatch`, `retakes`) alinhados com a V1 e mascara `+rcon_password`/`+sv_password` em qualquer registo através de `MaskSensitiveArguments`.

2. **Estados distintos, identidade por execução e controlo de concorrência (`InstanceLifecycleManager`)**
   - [RuntimeContracts.cs](../src/CS2Servers.Core/Operations/RuntimeContracts.cs) e [InstanceLifecycleManager.cs](../src/CS2Servers.Core/Operations/InstanceLifecycleManager.cs) definem os estados distintos `Parado` (`Stopped`), `Pedido aceite` (`StartRequested`), `Processo criado` (`ProcessCreated`), `Servidor pronto` (`Ready`), `A parar` (`Stopping`), `Falha` (`Failed`), `Conflito externo` (`ExternalConflict`) e `Desconhecido` (`Unknown`).
   - Cada arranque recebe `Guid RunId` único e `long Generation` monotónico; eventos atrasados de gerações anteriores são descartados.
   - Um bloqueio síncrono por instância + `SemaphoreSlim ActionGate` serializam as transições e impedem arranques duplicados e ações concorrentes incompatíveis (`InvalidOperationException`).
   - Enquanto um processo está ativo, a instância mantém `Installation.AcquireRuntime()`, impedindo manutenção concorrente da base CS2.

3. **Tratamento de falhas, porta ocupada e reabertura**
   - Verifica conflitos de porta entre instâncias V2 e no sistema (`SystemPortProbe` via UDP e TCP), ausência ou tamanho zero de `cs2.exe`, saída precoce antes de prontidão, incompatibilidade de vagas confirmadas vs configuradas e timeout de prontidão (com encerramento da árvore do processo e transição para `Falha`).
   - `StopAsync` envia `quit` pelo `stdin` e, após o período de graça, termina a árvore de processos (`KillTree`).
   - Persiste a identidade ativa em `<Root>\runtime-runs\<id>.json` (`PID`, `ProcessStartTimeUtc`, `ExecutablePath`, `Port`, `RunId`). Na reabertura do gestor (`ReconcileInstanceAsync`), só confirma identidade quando `PID`, hora de arranque e caminho do executável coincidem; se detetar porta ocupada ou processo `cs2.exe` da base V2 sem identidade confirmada, marca `Conflito externo` e recusa iniciar, parar ou reiniciar sem assumir controlo.

4. **Interface e confirmação de reinício**
   - [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml), [InstanceViewModel.cs](../src/CS2Servers.Desktop/ViewModels/InstanceViewModel.cs) e [ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs) acrescentam os botões **Iniciar**, **Parar** e **Reiniciar** no modo Perfil V2, desativam ações incompatíveis, mostram a mensagem de estado no cartão e atualizam apenas a instância afetada por evento.
   - Ao guardar alterações em **Editar** para uma instância ativa que afetam o arranque, o gestor exige confirmação explícita do utilizador antes de guardar e reiniciar. Ao fechar o gestor com instâncias ativas, pergunta se pretende pará-las.

## Decisões tomadas

- **Identidade rigorosa na reabertura:** em vez de assumir controlo apenas por nome de processo ou PID (sujeito a reciclagem do Windows ou processos externos como a V1), exigem-se simultaneamente `RunId` persistido, caminho exato do executável V2 e tolerância de 2 s na hora de arranque.
- **Proteção de RCON em repouso:** o ficheiro auxiliar `.rcon.protected` usa DPAPI, tal como `instances.json`.
- **Contratos testáveis:** `IManagedProcessLauncher`, `IPortProbe` e `IProcessInspector` permitem testar todas as transições no Core sem dependência de UI ou binário CS2.

## Ficheiros relevantes

- [ServerConfigGenerator.cs](../src/CS2Servers.Core/Operations/ServerConfigGenerator.cs)
- [RuntimeContracts.cs](../src/CS2Servers.Core/Operations/RuntimeContracts.cs)
- [InstanceLifecycleManager.cs](../src/CS2Servers.Core/Operations/InstanceLifecycleManager.cs)
- [InstanceViewModel.cs](../src/CS2Servers.Desktop/ViewModels/InstanceViewModel.cs)
- [PanelViewModel.cs](../src/CS2Servers.Desktop/ViewModels/PanelViewModel.cs)
- [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml), [MainWindow.xaml.cs](../src/CS2Servers.Desktop/MainWindow.xaml.cs), [ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs), [PanelStyles.xaml](../src/CS2Servers.Desktop/PanelStyles.xaml)
- [InstanceLifecycleManagerTests.cs](../tests/CS2Servers.Core.Tests/InstanceLifecycleManagerTests.cs)
- [PanelViewModelTests.cs](../tests/CS2Servers.Desktop.Tests/PanelViewModelTests.cs)

## Comandos executados e resultados reais

```powershell
.\.dotnet\dotnet.exe build CS2Servers.sln -c Release
.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build --no-restore
```

| Verificação | Tipo | Resultado observado |
| --- | --- | --- |
| Compilação Release (`CS2Servers.sln`) | Build | 0 erros, 0 avisos (SDK 10.0.405). |
| Testes automatizados (`Core.Tests` + `Desktop.Tests`) | Simulação + processo Windows real | 66 aprovados (52 Core, 14 Desktop), 0 falhas. Inclui geração de CFG/argumentos mascarados, transições de ciclo de vida, rejeição de duplicados, geração atrasada ignorada, executável ausente, porta ocupada (fake e socket UDP real), saída precoce, timeout, reconciliação de reabertura confirmada vs conflito externo, e ciclo completo com processo filho real `powershell.exe` no Windows (`ProcessCreated` → `Ready` → `quit` → `Stopped`). |
| Interface Windows (`MainWindow` em Perfil V2) | UI real | Verificados botões `Iniciar` (ativo), `Parar` (desativado em `Parado`), `Reiniciar` (ativo); erro claro de executável ausente em falta; erro de porta ocupada com socket UDP real ligado na porta `27015`; saída limpa com código `0`. |

## Pendências

- **Ensaio inicial (Etapa 06):** inicialmente pendente por falta de instalação do AppID 730 no laboratório V2.
- **Validação real concluída na Etapa 13.2 (13/12/2026):** ver [13.2 — Ciclo de vida real de instâncias](etapa-13-validacao-integrada/13.2-ciclo-de-vida-real.md). Confirmados com `cs2.exe` real (`AppID 730`, `build 27215354`): arranque até `Servidor pronto` em `~3,7 s`, RCON `status` e paragem graciosa via RCON `quit` (`0,26–0,65 s`, com deteção do IPv4 local onde o `cs2.exe` vincula o RCON), reinício (`~4,0 s`), execução simultânea de `lab-01` (`:27115`, `de_mirage`) e `lab-02` (`:27125`, `de_dust2`) sobre `cs2-base` partilhada sem conflitos, escolhas de fecho (`Cancelar`/`Não`/`Sim`), reconciliação em duas fases após reabertura normal ou terminação forçada, proteção de processos externos e falha controlada por porta ocupada/crash/executável ausente. Permanece por simulação apenas o caminho determinístico de cancelamento/timeout de `60 s` durante o arranque (o `cs2.exe` real arranca em `~3,7 s`).
