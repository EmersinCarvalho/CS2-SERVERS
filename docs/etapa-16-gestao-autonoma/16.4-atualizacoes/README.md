# Subdocumentação Modular — Etapa 16.4 (`Atualizações Automáticas`)

[Voltar ao resumo da Etapa 16.4](../16.4-atualizacoes-automaticas-componentes.md) · [Índice Etapa 16](../README.md)

| Módulo | Conteúdo principal | Ficheiro |
| --- | --- | --- |
| Base CS2 e SteamCMD | Consulta oficial Valve `BuildId`, verificação sem `validate`, auto-atualização `+quit` e reparação de `gameinfo.gi` | [base-cs2-steamcmd.md](base-cs2-steamcmd.md) |
| Frameworks | Adaptadores unificados (`Metamod`, `CSS`, `CS2Fixes`), `ETag`/`304`, variante `with/without-runtime`, preservação de configs e rollback SHA-256 | [frameworks.md](frameworks.md) |
| Steam Workshop | Consulta Steam Web API em lote, comparação por `time_updated`, proteção de mapas em uso, coleções e avisos para itens removidos | [workshop.md](workshop.md) |
| Compatibilidade | Cadeia de dependências (`CS2 -> Metamod -> CSS -> Plugins` e `CS2Fixes`), `PLAPI`, comparação semântica e abort em lote | [compatibilidade.md](compatibilidade.md) |
| Agendamento e Políticas | `CentralUpdateCoordinatorService`, `component-updates.json`, políticas `Manual`/`Automatic`/`Pinned`, aba *Atualizações automáticas* e Dashboard | [agendamento-politicas.md](agendamento-politicas.md) |
| Recuperação e Segurança | Pontos de recuperação pré-atualização sem copiar 67 GiB, quarentena, backoff exponencial, validação RCON e métricas reais | [recuperacao-seguranca.md](recuperacao-seguranca.md) |
