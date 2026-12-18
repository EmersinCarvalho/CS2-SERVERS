# Matriz de Compatibilidade, Dependências e Ordem em Lote

[Voltar ao índice modular](README.md)

## Cadeia de dependências (`DependencyCompatibilityEvaluator`)

A hierarquia modelada em `src/CS2Servers.Core/Updates/DependencyCompatibilityEvaluator.cs` segue a arquitetura real da base partilhada:

- **SteamCMD** (independente na camada de preparação)
- **Base CS2** (raiz partilhada) → **Metamod:Source** (`gameinfo.gi`) → **CounterStrikeSharp** (`METAMOD_PLAPI_VERSION`) → **Plugins**
- **Base CS2** → **Metamod:Source** → **CS2Fixes** (extensão opcional)
- **Base CS2 + SteamCMD** → **Steam Workshop**

## Comparação de versões e filtros

- `CompareVersions` interpreta versões semânticas e numéricas (`v1.0.381`, `2.0.0.1494`, `2.0.0-beta.1`, sufixos `-gitN`), **evitando ordenação lexicográfica simples**.
- Pré-lançamentos (`alpha`, `beta`, `rc`, `preview`, `dev`) são classificados abaixo da versão estável equivalente e ignorados por padrão em atualizações automáticas (exceto quando explicitamente fixados ou no canal 2.x de builds AlliedModders).
- `IsNewerVersion` impede downgrades acidentais quando a política é `Manual` ou `Automatic`.
- Para o CounterStrikeSharp, `EvaluateFramework` valida compatibilidade da API **`METAMOD_PLAPI_VERSION`** com a versão atual ou pendente do Metamod:Source no mesmo lote antes de copiar ficheiros.

## Ordenação em lote e cancelamento em cascata no Orquestrador

`MaintenanceCompatibilityMatrix.GetBatchOrderingRank(MaintenanceOperationRecord)` e `MaintenanceOrchestratorService.ExecuteBatchAsync` aplicam estritamente a sequência:

1. `SteamCmdUpdate` (`10`)
2. `Cs2BaseUpdate` (`20`) / `Cs2IntegrityCheck` (`25`)
3. `FrameworkInstall` / `FrameworkUpdate`: **`MetamodSource` (`30`) → `CounterStrikeSharp` (`33`) → `Cs2Fixes` (`36`)**
4. `PluginInstall` (`40`) → `PluginUpdate` (`45`) → `PluginRemove` (`48`)
5. `WorkshopUpdate` (`50`)
6. `Backup` (`60`) → `ScheduledRestart` (`70`) → Reinício único das instâncias ativas afetadas → Validação pós-reinício (`RegisterPostRestartValidator`) dentro do `ActiveBaseLease`.

Se uma etapa upstream falhar (ex.: `MetamodSource` ou `Cs2Base`), `IsDependentOn` cancela automaticamente na mesma execução as etapas dependentes (`CounterStrikeSharp`, `Plugins`), sem aplicar binários sobre uma base inconsistente, enquanto componentes independentes seguem o seu tratamento isolado.
