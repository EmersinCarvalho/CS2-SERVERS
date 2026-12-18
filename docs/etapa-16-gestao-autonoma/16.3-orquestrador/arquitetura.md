# Etapa 16.3 — Arquitetura do Orquestrador Central de Manutenção

[Voltar ao relatório 16.3](../16.3-orquestrador-manutencao.md)

## 1. Visão geral

O serviço `MaintenanceOrchestratorService` (em `CS2Servers.Core.Maintenance`, sem dependências WPF) centraliza a receção de pedidos, normalização física de bases CS2, controlo de concorrência, agrupamento de lotes compatíveis, suspensão/retoma da recuperação automática e coordenação de paragens e arranques de instâncias.

Não substitui os serviços funcionais existentes:

- `PluginAutoUpdateService` mantém transferência/SHA-256, snapshots, merge de configurações, validação RCON de plugins (`css_plugins list`), rollback seletivo e quarentena.
- `BackupService` mantém empacotamento ZIP, SHA-256 e restauro transacional.
- `AutomationSchedulerService` mantém o temporizador central único e disparo de tarefas agendadas.
- `InstanceLifecycleManager` e `AutoRecoveryCoordinator` mantêm controlo direto de `cs2.exe`, `RunId`/`Generation` e política de recuperação.

## 2. Normalização física de bases (`BasePathNormalizer`)

`BasePathNormalizer.TryNormalize` converte qualquer caminho candidato em `NormalizedBasePath(CanonicalKey, PhysicalPath, HadReparsePoints)`:

1. Remove aspas e espaços e valida caracteres ilegais.
2. Resolve caminhos relativos (`Path.GetFullPath`), unifica separadores para `\` e remove barra final.
3. Percorre todos os segmentos existentes no sistema de ficheiros e resolve junctions, ligações simbólicas e reparse points via `DirectoryInfo.ResolveLinkTarget(returnFinalTarget: true)`.
4. Gera `CanonicalKey` em maiúsculas no Windows (`ToUpperInvariant()`), impedindo que aliases diferentes para a mesma instalação física (`C:\Lab\cs2-base`, `c:/lab/cs2-base/`, junction NTFS `mklink /J`) contornem o bloqueio mútuo.

## 3. Ordem fixa de locks e lease lógico vs. físico

Na Etapa 16.2, `maintenance.lock` (`FileShare.None`) precisava de ser libertado antes de reiniciar as instâncias (`AcquireRuntime()` usa `FileShare.Read`), abrindo uma janela entre `RestartingServers` e `Validating`. Na Etapa 16.3 esse problema foi resolvido separando dois níveis de bloqueio:

1. **Lease lógico por base (`ActiveBaseLease` em `activeLeases`):** adquirido antes de parar servidores e mantido continuamente até terminar `Validating` (ou `RolledBack` após falha). Impede qualquer operação incompatível e bloqueia arranques não autorizados em `InstanceLifecycleManager.SetMaintenanceStartGuard`.
2. **Gate de coordenação por base física (`baseCoordinatorGates[CanonicalKey]`):** serializa operações na mesma base CS2 permitindo paralelismo total entre bases fisicamente distintas. Antes de aguardar no gate, `ExecuteCoordinatedActionAsync` verifica `BlockedBasesRequiringRecovery` e `activeLeases` para adiar operações incompatíveis imediatamente sem deadlocks.
3. **Lock de estado em memória (`stateGate`):** protege exclusivamente `currentDoc` e chamadas atómicas ao `MaintenanceQueueStore`; nunca é mantido durante chamadas RCON, esperas de processos ou notificações `StateChanged`.
4. **Lock físico de disco (`Installation.AcquireMaintenance()`):** adquirido via `MaintenanceExecutionContext.AcquirePhysicalWriteLockAsync` apenas durante a escrita em disco após paragem das instâncias ativas, e libertado antes de `RestartingServers`.

## 4. Reentrância controlada (`MaintenanceAmbientScope`)

Operações internas invocadas explicitamente no mesmo contexto autorizado (como pontos de recuperação internos durante uma manutenção em curso) suportam reentrância explícita via `AllowNestedWithinActiveLease = true`. Pedidos externos disparados por callbacks de eventos (`StateChanged`) têm o contexto suprimido (`MaintenanceAmbientScope.Suppress()`), garantindo que chamadas externas concorrentes sejam sempre avaliadas pela matriz de compatibilidade e bloqueadas/adiadas em segurança.
