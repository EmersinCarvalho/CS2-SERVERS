# Guia de Atualização Automática de Plugins — CS2 Servers V2

[Voltar ao índice](README.md) · [Funcionamento Autónomo](guia-funcionamento-autonomo.md)

## Importação Segura via GitHub

Em **Plugins e Extensões**, cole qualquer formato suportado (`autor/repositorio`, URL do repositório, URL de release ou `.git`):

- O gestor consulta a API oficial do GitHub por releases compiladas e distingue repositórios Web/código-fonte de plugins compatíveis com CounterStrikeSharp / Metamod:Source.
- **Prereleases ignoradas por padrão:** apenas releases estáveis são propostas por defeito.
- **Validação de segurança:** arquivos com path traversal (`../`), symlinks ou executáveis/scripts não autorizados são bloqueados antes da extração.

## Políticas por Plugin e Ciclo de Rollback

- **Manual (predefinida):** verifica versões disponíveis (`Etag` / `If-None-Match` com respeito a rate limit) sem substituir ficheiros sem autorização.
- **Automatic:** descarrega e agenda atualização na janela de manutenção apenas para plugins explicitamente autorizados pelo administrador.
- **Pinned:** fixa uma versão específica impedindo atualizações automáticas.
- **Quarentena e rollback:** se após a atualização um plugin falhar ao carregar via RCON (`css_plugins list` / `meta list`) ou provocar instabilidade, é restaurado o snapshot anterior e a versão problemática entra em quarentena.
