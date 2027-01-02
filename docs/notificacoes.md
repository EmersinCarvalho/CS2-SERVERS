# Sistema de Notificações e Deduplicação (`v2.2.16`)

[Voltar ao índice](README.md) · [Entrega `v2.2.16`](entrega-v2.2.16.md)

## Objetivo

Eliminar a acumulação de centenas de notificações repetidas (ex.: `203` alertas idênticos de `SERVER_ARCHIVED` no sino) mantendo diagnóstico completo, estado de leitura persistente e resolução automática real.

## Regras de Deduplicação

Cada problema recorrente utiliza uma **chave estável** (`DeduplicationKey`) baseada em:
- Categoria / Origem (`NotificationSource.Integrations`, `Worker`, `Cs2Server`, `AutoRecovery`, etc.)
- ID da integração (`site-mixcs2`)
- ID da instância (`srv-main`, `srv-5`, ...)
- Código do erro (`SERVER_ARCHIVED`, `INVALID_TOKEN`, `STALE_STATE`, ...)

> **Nunca** é usado o horário nem o texto variável da mensagem como chave principal.

Quando o mesmo problema ocorre novamente:
- Atualiza a notificação existente em vez de criar outra.
- Incrementa `OccurrenceCount` (apresentado como **`× 203`**).
- Atualiza `LastOccurrenceUtc` e preserva `FirstOccurrenceUtc`.
- **Preserva `IsRead`** (um heartbeat repetido nunca volta a marcar como não lida).
- Não reproduz outro som, não dispara novo popup externo e não incrementa o contador do sino.
- O mesmo erro em **instâncias diferentes** cria notificações separadas.
- Erros **diferentes na mesma instância** criam notificações separadas.

## Resolução Automática e Contador do Sino

- **Marcar como lida** retira o item do contador do sino, mas **não** resolve o problema (ele continua em **`Ativas`**).
- **Resolução automática (`ResolveByKeyAsync` / `ResolveByPrefixAsync`):** quando a causa desaparece com confirmação real de recuperação, a notificação passa a **`Resolved`**, regista `ResolvedAtUtc`, sai dos **problemas ativos** e do contador do sino e fica disponível no filtro **`Resolvidas`** (até o utilizador clicar em **`Limpar resolvidas`**).
- Se o mesmo erro voltar *depois* de resolvido, é criada uma nova ocorrência independente.
- Quando não existem notificações não lidas, o badge numérico no sino fica oculto.

## Limpeza Idempotente de Notificações Antigas (`SchemaVersion 1 → 2`)

Na primeira inicialização da `v2.2.16`:
1. Copia o ficheiro existente para `notifications.pre-v2.2.16.bak.json`.
2. Consolida duplicados equivalentes não resolvidos (somando `OccurrenceCount`, preservando `FirstOccurrenceUtc`/`LastOccurrenceUtc` e o estado de leitura quando todas as ocorrências agrupadas já estavam lidas).
3. Normaliza chaves legadas `worker-startup-<runId>` para `worker-startup`.
4. Grava `SchemaVersion = 2` para não repetir a consolidação em arranques seguintes.

## Interface (`NotificationCenterView`)

- Cabeçalho **Notificações** com contadores separados (`N não lidas` e `M problemas ativos`).
- Barra horizontal em 1 linha: **`[Todas]` `[Não lidas]` `[Ativas]` `[Resolvidas]`** + **`Limpar resolvidas`**.
- Cartões em largura total com ícone colorido (`Verde` sucesso/recuperação, `Azul` info, `Amarelo` aviso, `Vermelho` erro/crítico, `Cinzento` resolvida), chip `× N`, servidor/origem, tempo relativo e ações **`Ver detalhes`**, **`Abrir integração`** (ou módulo correspondente) e **`Marcar lida`**.
