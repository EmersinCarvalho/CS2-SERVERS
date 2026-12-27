# Integração Dotrak — ID único de 4 dígitos (`1000–9999`)

[Voltar ao índice](README.md) · [Integração Dotrak geral](integracao-dotrak.md)

## Objetivo

Alinhar o **CS2 Servers V2** com o novo identificador de integração público de **4 algarismos (`1000–9999`)** de cada servidor no **Dotrak**, impedindo associações duplicadas, adivinhação por nome ou sincronização de mapeamentos legados (`#1`/`#2`) para o servidor errado.

## Regras de validação e segurança

Implementado em [`src/CS2Servers.Core/Integrations/SiteIntegrationIdValidator.cs`](../src/CS2Servers.Core/Integrations/SiteIntegrationIdValidator.cs) e aplicado tanto na camada Core como na UI Desktop:

- **Intervalo obrigatório:** apenas inteiros de 4 algarismos entre `1000` e `9999`.
- **Rejeição explícita de IDs legados (`1–999`):** associações antigas como `#1` e `#2` são sinalizadas como `ID legado (#N): informe o novo ID Dotrak de 4 dígitos (1000–9999).`
- **Sem duplicados na mesma integração:** duas instâncias dentro do mesmo site não podem apontar para o mesmo ID Dotrak (validação aplicada antes de guardar e em runtime antes de transmitir).
- **Sem sugestão automática legada:** novas instâncias começam com o campo **ID Dotrak** vazio em `SiteIntegrationDialog`, nunca pré-preenchido com `1, 2, ...`.
- **Segurança mantida:** HTTPS obrigatório, credenciais protegidas via Windows DPAPI (`CurrentUser`), `X-CS2-Installation-Id`, anti-replay por `sequence`/`observed_at_utc`, heartbeat e backoff exponencial preservados.

## Transição segura dos mapeamentos legados (`#1` e `#2`)

Sem alterar automaticamente o perfil real `%LOCALAPPDATA%\CS2Servers\V2`:

- Ao carregar qualquer associação ativa com `SiteServerId` fora de `1000–9999`, o `SiteIntegrationSyncService`:
  - Marca `RequiresIdMigration = true` no DTO (`SiteInstanceMappingDto`).
  - Exibe `ConnectionState = Degraded` e o rótulo **`Requer migração de ID`**.
  - **Bloqueia completamente o envio** dessa instância em `/sync` e em `dry_run` (nenhum pedido `/sync` é enviado se todas as associações ativas forem legadas).
- O método `ApplyExplicitLegacyTransitionAsync` permite aplicar transições **apenas** com confirmação explícita por `ManagerInstanceId` (+ `ExpectedLegacySiteServerId` opcional), validando `1000–9999` e ausência de duplicados. Associações não confirmadas mantêm-se bloqueadas.
- **Nunca** existe associação ou migração automática baseada em nome de servidor ou instância (existem duas instâncias `Meu Servidor CS2` no V2 e dois registos `SERVER#3` no Dotrak).

### Estado atual encontrado (aguarda confirmação explícita)

| Instância V2 | Nome V2 | Porta V2 | ID legado atual no V2 | Registo Dotrak com mesmo `id` interno | Novo ID previsto pela migration | Estado da correspondência |
|---|---|---:|---:|---|---:|---|
| `server-2b67eb61538f` | `Meu Servidor CS2` | `27019` | `#1` | `id=1` (`FR`, `brics.ggwp.cc:25020`, `offline`) | `4976` | **Incerta** — portas diferentes (`27019` vs `25020`), sem confirmação anterior (`lastPublishedIp=null`). |
| `server-71070503d9d8` | `Meu Servidor CS2` | `27015` | `#2` | `id=2` (`SERVER#3`, `2.80.83.29:27016`, `online`) | `7633` | **Incerta** — portas diferentes (`27015` vs `27016`), dois registos `SERVER#3` no Dotrak. |
| *(nenhuma)* | — | — | — | `id=3` (`SERVER#3`, `82.155.73.190:27016`, `manutencao`) | `1290` | **Sem associação** — confirmar se alguma instância deve atualizar este servidor. |

## Alterações na interface (**Integrações → Dotrak**)

- **`IntegrationsView`** ([`IntegrationsView.xaml`](../src/CS2Servers.Desktop/Views/IntegrationsView.xaml) / [`.xaml.cs`](../src/CS2Servers.Desktop/Views/IntegrationsView.xaml.cs)):
  - Mostra claramente para cada associação: **nome da instância**, **ID interno da instância**, **porta** (`Porta 27019`) e **`ID Dotrak: XXXX`** (ou badge de aviso `ID legado #1 — migrar`).
  - Exibe banner de aviso quando existem associações legadas bloqueadas.
- **`SiteIntegrationDialog`** ([`SiteIntegrationDialog.cs`](../src/CS2Servers.Desktop/SiteIntegrationDialog.cs)):
  - Lista cada instância com nome, ID interno, porta e campo **ID Dotrak** (`MaxLength = 4`, hint `1000–9999`).
  - Validação inline ao lado/abaixo de cada campo para ID vazio, não numérico, legado (`1–999`), fora da faixa ou duplicado entre duas instâncias, bloqueando **Guardar integração** até corrigir.

## Ordem segura de publicação e rollback

1. Pausar a integração Dotrak em **Integrações → Dotrak**.
2. Fazer backup de `servidores` no Dotrak e aplicar a migration `20261227_02_servidores_integration_id.up.sql`.
3. Publicar o backend e frontend do Dotrak (verificando `known_server_ids` com 4 dígitos em `/health`).
4. Atualizar o Worker e Desktop do CS2 Servers V2.
5. Em **Integrações → Dotrak → Editar**, introduzir explicitamente os IDs de 4 dígitos confirmados a partir de **Dotrak → Rede → Servidores** (sem adivinhar por nome) e guardar.
6. Executar **Testar ligação** e **Sincronizar agora**, confirmando que apenas os servidores corretos foram atualizados.
7. **Rollback:** pausar a integração no V2, reverter o deploy do Dotrak para a revisão anterior (que usa `servidores.id`) e, se necessário, aplicar `20261227_02_servidores_integration_id.down.sql`.

## Verificação realizada

- `.\.dotnet\dotnet.exe build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros**.
- `.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build`: **`418/418` aprovados** (`240` Core, `138` Desktop, `27` Worker, `13` Updater).
  - Inclui testes de validação `1000–9999`, bloqueio de duplicados na mesma integração, transição isolada dos mapeamentos reais `#1`/`#2` sem tocar em `%LOCALAPPDATA%`, erros inline no `SiteIntegrationDialog` e banner de migração no `IntegrationsView`.
