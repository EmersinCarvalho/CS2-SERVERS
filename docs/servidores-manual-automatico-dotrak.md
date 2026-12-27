# Servidores Manuais e Automáticos no Dotrak (integração CS2 Servers V2)

[Voltar ao índice](README.md) · [Integração Dotrak](integracao-dotrak.md) · [ID único de 4 dígitos](integracao-dotrak-id-4-digitos.md)

## Objetivo

Alinhar o **CS2 Servers V2** com a nova distinção **Manual** vs **Automático** do Dotrak: apenas servidores **Automáticos** não arquivados possuem ID de integração (`1000–9999`) e aceitam heartbeats. Servidores **Manuais**, **Arquivados** ou com IDs **reservados/desassociados** (ex.: **`1290`** do `SERVER#2`) são rejeitados de forma estruturada sem afetar os servidores válidos (`4976` e `7633`).

## Alterações no CS2 Servers V2

- **Tratamento de rejeições estruturadas (`409` / `404`) em [`SiteIntegrationSyncService.cs`](../src/CS2Servers.Core/Integrations/SiteIntegrationSyncService.cs):**
  - Quando o Dotrak devolve `results[]` com `SERVER_DISASSOCIATED`, `SERVER_NOT_AUTOMATIC`, `SERVER_ARCHIVED`, `UNKNOWN_SERVER_ID` ou `ENDPOINT_CONFLICT`, o serviço regista o motivo exato no `LastError` do mapeamento afetado e coloca o estado da integração em `Degraded` (em vez de marcar erroneamente todo o site como `Offline`), preservando `401`/`403` (`AuthError`) e falhas de rede (`Offline` + backoff limitado).
  - Uma falha temporária na descoberta do IP público mantém o último endereço público válido no payload de sincronização.
- **Aviso explícito em [`SiteIntegrationDialog.cs`](../src/CS2Servers.Desktop/SiteIntegrationDialog.cs):**
  - Esclarece que o ID de 4 dígitos deve ser copiado de um servidor **Automático** em *Dotrak → Rede → Servidores*, e que servidores Manuais ou Arquivados não aceitam sincronização.
- **Nenhuma alteração silenciosa ao perfil real:** os mapeamentos em `%LOCALAPPDATA%\CS2Servers\V2` não foram alterados automaticamente.

## Mapeamentos de referência (produção)

| ID interno Dotrak | Tipo após migration | ID de integração | Instância CS2 Servers V2 observada | Porta |
|---:|---|---:|---|---:|
| `1` (`FR`) | **Automático** | `4976` | `server-2b67eb61538f` | `27019` |
| `2` (`SERVER#3`) | **Automático** | `7633` | `server-71070503d9d8` | `27015` |
| `3` (`SERVER#2`) | **Manual** | *(removido; `1290` reservado)* | *(não sincronizado)* | `27016` |

## Ordem segura de publicação e reversão

1. Pausar a integração Dotrak em **Integrações → Dotrak**.
2. Fazer backup de `servidores` no Dotrak e executar a migration `20261227_04_servidores_tipo_manual_automatico.up.sql` (que aborta automaticamente se `#1`, `#2` ou `#3` divergirem).
3. Publicar o Dotrak (backend + frontend).
4. Atualizar o Worker e Desktop do CS2 Servers V2.
5. Retomar a integração, verificar em `/health` que apenas `4976` e `7633` constam em `known_server_ids`, e confirmar que cada instância atualiza somente o seu servidor.
6. **Rollback:** pausar integração → reverter deploy do Dotrak → executar `20261227_04_servidores_tipo_manual_automatico.down.sql`.

## Verificações executadas

- `.\.dotnet\dotnet.exe build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros**.
- `.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build`: **`420/420` aprovados** (`242` Core, `138` Desktop, `27` Worker, `13` Updater).
  - Inclui testes novos em [`SiteIntegrationTests.cs`](../tests/CS2Servers.Core.Tests/SiteIntegrationTests.cs): tratamento de `409 SERVER_DISASSOCIATED` (`1290`) com preservação do último IP válido e isolamento entre `4976` (`:27019`) e `7633` (`:27015`).
