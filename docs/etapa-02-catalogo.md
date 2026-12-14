# Etapa 02 — Catálogo de instâncias em modo de leitura

[Índice das etapas](README.md) · Concluída em 13/12/2026

O [leitor do Core](../src/CS2Servers.Core/Catalog/InstanceCatalogReader.cs) recebe o caminho de um único ficheiro JSON. Devolve instâncias utilizáveis, o resultado global e diagnósticos por entrada. A janela WPF mantém o comportamento da Etapa 01.

## Formato confirmado na V1

Consultei o [README](../README.md), a [fundação](etapa-01-fundacao.md) e a secção «Mapa de persistência» de `ServerMaster-CS2-Levantamento-v2/arquitetura-atual.md`. A verificação usou apenas documentação, código e exemplos de teste. Não abri dados de produção nem executei o MasterServer.

Fontes na árvore local de `MasterServer`, com HEAD em `fb41b9fe013ec6f0fdc6b477a21996384cd4fbce`.

| Caminho e linhas | Comportamento confirmado |
| --- | --- |
| `src/main/utils/appPaths.ts:13–14,23–39` | O catálogo chama-se `instances.json`. O ID é usado nos caminhos por instância. A normalização remove espaços exteriores e substitui caracteres fora de `[a-zA-Z0-9_-]` por `_`. |
| `src/main/server/instanceStore.ts:8–86` | Lista de objetos com `id`, `name` e `config`. Normalização de configurações parciais, limites, modos e valores por posição. |
| `src/main/server/instanceStore.ts:88–119,152–162,187–197` | A V1 atribui sufixos a colisões, pode criar diretórios e repor uma instância ao ler. Ao guardar uma configuração, copia o `hostname` para `name`. |
| `src/shared/ipc.ts:1–16` e `src/main/server/cs2ServerService.ts:556–580` | Campos da configuração e separação entre dados guardados e estado observado em memória. |
| `src/main/addons/multiAddonManager.ts:14–28` e `tests/addons.test.cjs:171–174` | Os IDs do Workshop admitem uma lista ou texto com vírgulas. A V1 remove espaços, elementos vazios e repetições. |

A raiz é um **array JSON**, sem objeto envolvente. O `config.json` mencionado no README antigo da V1 não é a fonte usada por `InstanceStore.loadAll`.

## Mapeamento e identidade

O [modelo para o painel](../src/CS2Servers.Core/Catalog/CatalogInstance.cs) separa `Name` de `Hostname`. Na tabela, `i` representa o índice original a partir de zero e `N = i + 1`. Rejeitar uma entrada não muda os valores por omissão das seguintes.

| Campo da V1 | Campo no Core | Regras e valores na ausência do campo |
| --- | --- | --- |
| `id` | `Id` | Obrigatório na V2. Preserva maiúsculas, minúsculas, algarismos, hífen e sublinhado. Remove espaços exteriores. |
| `name` | `Name` | Texto sem espaços exteriores. Ausente, nulo ou em branco dá `Servidor N`. |
| `config.hostname` | `Hostname` | Ausente ou igual ao valor base `Meu Servidor CS2` dá `Servidor CS2 N`. |
| `config.map` | `Map` | `de_mirage`. No mapa e no hostname, CR, LF e NUL tornam-se espaços. O texto fica limitado a 128 unidades UTF-16 antes de aparar os espaços exteriores. |
| `config.gameMode` | `GameMode` | `casual` por omissão. Aceita também `competitive`, `wingman`, `deathmatch` e `retakes`. |
| `config.port` | `Port` | Inteiro de 1 a 65535. Por omissão, `27015 + i`, dentro desse intervalo. |
| `config.maxPlayers` | `MaxPlayers` | Inteiro de 1 a 64, por omissão 12. |
| `config.tickrate` | `Tickrate` | Inteiro de 1 a 1000, por omissão 64. Os limites seguem o armazenamento da V1. |
| `config.startAutomatically`, `config.workshopForceDownload` | `StartAutomatically`, `WorkshopForceDownload` | Booleanos, ambos `false` por omissão. Não desencadeiam ações. |
| `config.workshopAddonIds` | `WorkshopAddonIds` | Lista vazia se ausente ou nulo. Aceita lista de IDs decimais ou texto separado por vírgulas. Preserva a primeira ocorrência de cada ID positivo sem zeros iniciais. |
| `config.password`, `config.customOptions` | Omitidos | Opcionais. Se presentes, valida-se o tipo de texto. O modelo e as mensagens de diagnóstico não incluem o conteúdo. |

Se `config` faltar ou for nulo aplicam-se os valores por omissão. Propriedades desconhecidas são ignoradas, incluindo um eventual `status`. **O estado operacional é sempre `Unknown`**. O catálogo não confirma se o servidor está online ou offline.

A V1 pode gerar `server-N` para IDs em falta e acrescentar `-2`, `-3` a IDs repetidos. Estas transformações dependem da ordem da lista. Para preservar a identidade, o [validador da V2](../src/CS2Servers.Core/Catalog/CatalogEntryParser.cs) rejeita IDs ausentes, vazios ou com caracteres inválidos. A primeira entrada utilizável com cada ID é conservada. A comparação é ordinal e distingue `A` de `a`. O painel deverá usar o ID como chave e reservar o índice para localizar erros no ficheiro.

## Leitura e resultados

```csharp
using CS2Servers.Core.Catalog;

var result = await InstanceCatalogReader.ReadAsync(caminhoEscolhido, cancellationToken);
```

O caminho é obrigatório. O leitor abre o ficheiro existente em `FileMode.Open` e `FileAccess.Read`, usa `JsonDocument.ParseAsync` e valida cada elemento pela ordem original. Não procura caminhos alternativos, cria pastas, grava valores, inicia processos ou consulta serviços de rede. O cancelamento propaga `OperationCanceledException`. Um caminho nulo ou em branco é um erro de utilização da API.

| `CatalogReadStatus` | Significado |
| --- | --- |
| `Success` | Todas as entradas foram aceites. |
| `Empty` | O ficheiro contém uma lista vazia `[]`. |
| `Partial` | Há entradas utilizáveis e entradas rejeitadas. |
| `AllEntriesRejected` | O array tinha elementos, todos rejeitados. |
| `FileNotFound` | Falta o ficheiro ou a pasta que o contém. |
| `ReadError` | Falha de acesso ou de leitura, incluindo bloqueio exclusivo. |
| `InvalidJson` | JSON malformado, truncado ou ficheiro sem conteúdo. |
| `InvalidFormat` | JSON válido cuja raiz não é uma lista. |

Cada diagnóstico contém `EntryIndex`, `Field` e `Message`. O índice começa em zero. O campo `$` identifica um elemento que não é um objeto. Um valor presente inválido gera a rejeição da entrada afetada, sem correção silenciosa. Pode haver vários diagnósticos para a mesma entrada. Para contar rejeições, contar índices distintos.

## Exemplo fictício de leitura parcial

```json
[
  { "id": "sala-A", "name": "Treino", "config": { "map": "de_nuke", "port": 27100 } },
  { "id": "sala-A", "name": "Cópia" },
  { "id": "sala-B", "config": { "port": 0 } },
  { "id": "sala-C", "config": { "workshopAddonIds": "101, 202,101" } }
]
```

O resultado é `Partial`. Ficam `sala-A` e `sala-C`. O índice 1 tem um ID repetido e o índice 2 tem uma porta inválida. A última entrada recebe a porta 27018 e os IDs de Workshop `101` e `202`.

Os catálogos de demonstração contêm [0](../samples/catalogs/instances-0.json), [1](../samples/catalogs/instances-1.json), [4](../samples/catalogs/instances-4.json) e [16](../samples/catalogs/instances-16.json) instâncias fictícias.

## Compilação e testes

Na raiz de `CS2-SERVERS`, em PowerShell, com Windows 11 Pro x64 e o SDK local da Etapa 01.

```powershell
.\.dotnet\dotnet.exe --version
.\.dotnet\dotnet.exe build CS2Servers.sln -c Release
.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build --no-restore
```

| Verificação | Resultado |
| --- | --- |
| SDK | 10.0.405 |
| Release | Core, Desktop e testes compilados. 0 erros, 0 avisos. |
| [Testes xUnit](../tests/CS2Servers.Core.Tests/InstanceCatalogReaderTests.cs) | 35 aprovados, 0 falhas, 0 ignorados. |
| Independência do Core | Sem referências a outros projetos ou pacotes NuGet. Os pacotes de teste pertencem apenas ao projeto de testes. |

Os testes verificaram dimensões, ordem, identidade após reordenação, campos antigos e opcionais, limites, duplicados, rejeições, cancelamento e erros de leitura. As leituras de cópias isoladas compararam bytes, data de modificação e conteúdo do diretório antes e depois. Também se testou um caminho escolhido ao lado de outro `instances.json`, com acesso partilhado apenas para leitura.

O primeiro restauro dos pacotes de teste usou o NuGet. A execução final dispensou restauro. Não se desligou a rede do computador. A validação ficou limitada a dados fictícios, sem painel, observação de processos, SteamCMD ou acesso à produção.
