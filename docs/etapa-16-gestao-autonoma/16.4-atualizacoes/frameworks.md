# Frameworks (`Metamod:Source`, `CounterStrikeSharp`, `CS2Fixes`)

[Voltar ao índice modular](README.md)

## Adaptadores unificados e intervalo (`60 min`)

Implementados em `FrameworkAutoUpdateService.cs` sobre a interface interna `IFrameworkUpdateAdapter` para:

- `MetamodSource` (`alliedmodders/metamod-source`)
- `CounterStrikeSharp` (`roflmuffin/CounterStrikeSharp`)
- `Cs2Fixes` (`Source2ZE/CS2Fixes`, extensão opcional)

### Otimização HTTP e Rate Limit

`FrameworkManagerService.GetJsonAsync` mantém cache condicional em memória por URL com suporte a **`ETag` / `If-None-Match`**:

- Respostas `304 Not Modified` reutilizam o payload em cache e contabilizam `CacheHits304` (confirmado no laboratório: `6` hits `304` em `319 ms`).
- Códigos `429` ou `403` com `X-RateLimit-Remaining: 0` são registados em `RateLimitHits`, encaminhando o componente para `Unknown` com backoff exponencial sem bloquear a UI nem propagar exceções não tratadas.
- Timeouts `HttpClient` distinguem cancelamento externo (`token.IsCancellationRequested`) de expiração de pedido.

### Deteção de variante CounterStrikeSharp (`with-runtime` vs `without-runtime`)

- `FrameworkManagerService.DetectCssRuntimeVariant` inspeciona `addons/counterstrikesharp/dotnet/host/fxr` e `dotnet.exe`.
- Quando a instalação atual usa variante sem runtime embutido e `IsSystemDotNetRuntimePresent()` confirma runtime `.NET` no sistema, o adaptador seleciona `counterstrikesharp-windows-*.zip`; caso contrário, garante o pacote `counterstrikesharp-with-runtime-windows-*.zip`.

### Preservação de conteúdo do utilizador e desambiguação de `Metamod`

- `ApplyCssPreservingUserContent` garante que atualizações do CounterStrikeSharp atualizam `bin/`, `api/`, `dotnet/` e `gamedata/` sem sobrescrever plugins existentes em `addons/counterstrikesharp/plugins/` nem configurações personalizadas como `addons/counterstrikesharp/configs/core.json`.
- As builds 2.x do Metamod:Source publicadas pela AlliedModders no GitHub trazem a flag `prerelease`; durante a validação real em laboratório confirmou-se a necessidade de aceitar essas builds 2.x não-rascunho na seleção de release do `MetamodRepo`, mantendo o filtro estrito contra pré-lançamentos para CounterStrikeSharp e CS2Fixes.

### Snapshot SHA-256, validação RCON e rollback determinístico

1. Antes da escrita, `CreateVerifiableSnapshotAsync` copia os ficheiros atuais e gera `snapshot-manifest.json` com os hashes **SHA-256** de todos os ficheiros protegidos.
2. Após o reinício coordenado das instâncias que estavam ativas, o gestor consulta `meta version`, `meta list` e `css_plugins list`.
3. Estados `LOADING`, `INITIALIZING` ou `RELOADING` **não são aceites como operacionais** (`PluginManagerService.ParseServerLoadStates` atualizado também para `meta list`).
4. Em falha de carregamento ou timeout sem confirmação `LOADED`, as instâncias afetadas são paradas, `RestoreVerifiableSnapshotAsync` valida os hashes SHA-256 e repõe a versão anterior (`ComponentUpdateState.Restored`), a versão problemática entra em quarentena (`quarantinedVersions`) e é emitido alerta prioritário sem ciclo infinito de reinícios.
