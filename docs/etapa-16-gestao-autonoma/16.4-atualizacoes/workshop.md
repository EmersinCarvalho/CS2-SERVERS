# Steam Workshop — Verificação e Atualização Automática

[Voltar ao índice modular](README.md)

Implementada em `WorkshopAutoUpdateService.cs` reutilizando `SteamWorkshopService` (`src/CS2Servers.Core/Maps/SteamWorkshopService.cs`) e `MapRotationStore`.

## Consulta em lote e deteção sem transferências redundantes

- `SteamWorkshopService.FetchPublishedFileQueryAsync` consulta `GetPublishedFileDetails/v1/` em lotes até `50` IDs por pedido e separa claramente itens válidos (`Found`) de itens indisponíveis/removidos (`result != 1` ou omissos, em `UnavailableIds`).
- Para coleções conhecidas, `FetchCollectionChildrenAsync` consulta `GetCollectionDetails/v1/` para identificar novos mapas adicionados à coleção que ainda não existem no disco.
- A necessidade de atualização é avaliada comparando:
  1. Presença efetiva de ficheiros `.vpk` em disco (`MapCatalogService.IsWorkshopItemInstalled`);
  2. Timestamp `time_updated` remoto contra o último timestamp instalado guardado (`installedTs:{id}` e `workshop-library.json`).
- Quando os ficheiros estão presentes e os timestamps coincidem, **nenhuma execução do SteamCMD é iniciada**.

## Proteção de mapas ativos, itens indisponíveis e rotações

- **Mapas atualmente em uso:** `GetActiveWorkshopMapUsageByInstanceAsync` verifica as instâncias em execução (mapa configurado e consulta RCON `status`).
  - Chamadas diretas fora de manutenção adiam automaticamente itens em uso ativo (`WaitingForMaintenance`).
  - Dentro do `MaintenanceOrchestratorService`, apenas as instâncias que utilizam o mapa alvo são paradas de forma segura (com `AuthorizeInstanceStart` no lease), atualizadas e reiniciadas após a transferência, mantendo servidores noutros mapas sem interrupções desnecessárias.
- **Itens removidos ou privados no Steam:** emitem aviso (`ComponentCompatibilityState.Warning`) e alerta prioritário na base, **sem eliminar os `.vpk` locais nem remover entradas das rotações ou perfis**.
- **Preservação de configurações:** os IDs Workshop, identificadores de coleção (`WorkshopCollectionId`), listas de rotação (`rotations.json`) e mapas iniciais das instâncias são preservados antes e depois das atualizações.
