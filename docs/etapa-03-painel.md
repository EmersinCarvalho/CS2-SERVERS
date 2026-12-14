# Etapa 03 — Painel de instâncias em modo de leitura

[Índice](README.md) · [Medições](benchmark-painel.md) · 13/12/2026

## Implementação

1. Reutilizei o [leitor e o modelo da Etapa 02](etapa-02-catalogo.md). A [janela WPF](../src/CS2Servers.Desktop/MainWindow.xaml) inicia a demonstração no primeiro `ContentRendered`. A compilação e a publicação copiam o catálogo de quatro instâncias para `Demo/instances-4.json`. O caminho parte de `AppContext.BaseDirectory` e independe do diretório de trabalho.
2. O [PanelViewModel](../src/CS2Servers.Desktop/ViewModels/PanelViewModel.cs) abre o caminho escolhido em segundo plano, cancela o pedido anterior e confirma a identidade do pedido antes de aplicar o resultado. O fecho cancela a leitura e a simulação.
3. A lista virtualizada recicla os elementos visuais. A pesquisa filtra por nome, ID ou mapa e conserva a seleção enquanto corresponder. Abaixo de 880 unidades WPF, a pesquisa e a lista ficam acima dos detalhes. O painel mostra nome, estado, mapa, modo, porta e lotação configurada. Não mede jogadores ligados.
4. A demonstração emite uma alteração a cada seis segundos. Uma pesquisa por ID no dicionário encontra a única linha a notificar. Não se volta a ler o catálogo. A indicação **Estados simulados** desaparece ao abrir um ficheiro. Mesmo uma cópia da demonstração aberta manualmente apresenta **Desconhecido**.

## Estados e utilização

**Abrir catálogo** seleciona um JSON e mostra a origem, com o caminho completo na sugestão. **Usar demonstração** recupera os exemplos. O painel distingue carregamento, lista vazia, pesquisa sem resultados, ficheiro em falta, erro de leitura, JSON inválido, formato incorreto e rejeição total. Numa leitura parcial, as instâncias aceites continuam disponíveis. **Ver diagnósticos** mostra o índice original a partir de zero, o campo e a causa de cada rejeição.

## Validação

Com o SDK local 10.0.405, na raiz da solução, executei os comandos seguintes.

```powershell
.\.dotnet\dotnet.exe build CS2Servers.sln -c Release
.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build --no-restore
.\.dotnet\dotnet.exe publish src/CS2Servers.Desktop -c Release -r win-x64 --self-contained true -o artifacts/CS2Servers-win-x64
```

Release terminou com 0 erros e 0 avisos. Passaram os 35 testes do Core e os 13 [testes do painel](../tests/CS2Servers.Desktop.Tests/PanelViewModelTests.cs), incluindo uma leitura cancelada que devolve dados depois da leitura seguinte.

No Windows 11, executei a publicação autónoma com um diretório de trabalho diferente. Verifiquei por automação do Windows e captura da janela a disposição empilhada a 800×600 e em colunas a 1366×768, a 100% de escala. Testei a pesquisa por mapa, pesquisa sem resultados, setas, tecla End até à 16.ª entrada, troca pelo diálogo de ficheiros e regresso à demonstração. Observei apenas a terceira linha passar de «A iniciar» para «Online» no primeiro evento.

Abri cópias com 0, 1, 4 e 16 instâncias, JSON truncado e o [exemplo parcial](../samples/catalogs/instances-partial.json). Neste último, ficaram duas entradas e surgiram diagnósticos para ID repetido e porta inválida. Os hashes SHA-256 dos seis ficheiros mantiveram-se iguais.

Os ensaios usaram exclusivamente dados locais e um proxy HTTP/HTTPS indisponível definido só para o processo. A rede do Windows permaneceu ligada. Fica pendente o ensaio com isolamento total de rede. Não houve acesso a dados de produção, controlo de servidores ou integração com SteamCMD.
