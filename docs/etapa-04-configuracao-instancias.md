# Etapa 04 — Criação e configuração de instâncias

[Índice](README.md)

Implementação limitada ao catálogo e à configuração. Foram consultados o índice, as etapas 02 e 03, a proposta V2 e `MasterServer/src/main/server/instanceStore.ts`, incluindo os valores predefinidos, normalização e regras numéricas. O MasterServer foi apenas consultado.

## Utilização e dados

A aplicação abre agora o perfil em `%LOCALAPPDATA%/CS2Servers/V2/instances.json`. O caminho e o modo editável aparecem no painel. **Perfil V2** regressa a esse catálogo. **Abrir catálogo** mantém o ficheiro externo em consulta. **Importar cópia** acrescenta as entradas ao perfil, preservando a origem. A importação é integral e falha perante entradas inválidas ou conflitos, sem gravar uma parte.

**Criar** apresenta valores predefinidos, incluindo de_mirage, casual, 12 vagas, tickrate 64 e a primeira porta livre a partir de 27015. O formulário inclui nome, hostname, mapa, modo, porta, lotação, tickrate, palavra-passe, opções adicionais, Workshop e indicadores de arranque e download. Estes indicadores são apenas guardados nesta etapa.

**Editar** conserva o ID e as propriedades que o formulário não apresenta. **Arquivar** marca a entrada sem eliminar a configuração. **Restaurar** permite escolher um ID arquivado e verifica novamente a porta. Se existir conflito, é necessário libertar a porta na instância ativa antes de restaurar.

## Formato e validação

O documento contém `schemaVersion: 1` e `instances`, uma lista de objetos no formato V1 com o indicador opcional `archived`. As propriedades adicionais são preservadas através de cópias da árvore JSON. Nomes e mapas seguem as regras da V1. Portas admitem 1–65535, vagas 1–64 e tickrate 1–1000. Os cinco modos e os IDs positivos de Workshop são validados pelo Core.

O ID proposto na criação contém um sufixo aleatório e pode ser alterado antes da primeira gravação. Na edição é fixo. A V2 reserva IDs também para arquivadas e compara sem distinguir maiúsculas, para evitar colisões futuras em caminhos Windows. Portas só têm de ser únicas nas entradas não arquivadas. «Ativa» neste contexto significa não arquivada, sem inferir se existe um servidor em execução.

## Gravação e recuperação

`ProfileStore` valida antes de escrever, usa um bloqueio exclusivo e compara o hash da versão lida para evitar sobrescrever alterações de outra janela. Escreve um temporário no mesmo diretório, descarrega os dados para disco e substitui o catálogo com `File.Replace`, mantendo a versão anterior em `instances.json.bak`. Um temporário abandonado é ignorado na leitura.

**Recuperar backup** valida a cópia anterior e conserva o catálogo atual num ficheiro com sufixo `.rejected-`. O formulário mantém os valores introduzidos se a gravação falhar. Leitura e gravação são assíncronas. A aplicação atualiza o painel sem reiniciar.

Antes da Etapa 05 foi implementada a proteção do documento completo por Windows DPAPI (`CryptProtectData`/`CryptUnprotectData`, âmbito `CurrentUser` com `CRYPTPROTECT_UI_FORBIDDEN`). Isto abrange os campos sensíveis identificados na V2: `config.password`, `config.customOptions` e quaisquer campos desconhecidos importados que possam conter tokens ou chaves. A extensão `instances.json` é mantida, mas o ficheiro passa a ter o cabeçalho `CS2V2-DPAPI-1\n` seguido de conteúdo binário protegido. O esquema JSON interno mantém `schemaVersion: 1`.

Na leitura, os ficheiros antigos do perfil criados em texto simples (catálogo, backup `.bak`, temporários e cópias rejeitadas `.rejected-*`) são migrados automaticamente por substituição atómica sob bloqueio exclusivo (`instances.json.lock`). Não se cria uma cópia em texto simples e a conversão é repetível após interrupção. Só o perfil V2 é migrado, nunca o ficheiro externo importado. As mensagens de falha DPAPI, diagnósticos de validação (`CatalogEntryParser`) e erros de JSON são genéricos e nunca expõem valores sensíveis; os ficheiros de demonstração em `samples/catalogs/` não contêm palavras-passe nem segredos. O perfil protegido exige a mesma identidade Windows e as respetivas chaves DPAPI. Ver [documentação Microsoft](https://learn.microsoft.com/en-us/dotnet/standard/security/how-to-use-data-protection).

Validação adicional em Release com SDK local 10.0.405: 57 testes aprovados no total da solução (44 no Core, 13 no Desktop). Os testes de proteção (`ProfileProtectionTests`) leram registos legados em texto simples com `password`, `customOptions` e campo extra desconhecido, migraram e protegeram catálogo, `.bak` e `.rejected-test`, confirmaram ausência dos segredos em claro nos bytes em disco, recuperaram o backup e verificaram que cargas DPAPI corrompidas e tipos inválidos não expõem valores nas exceções nem nos diagnósticos. O perfil local `%LOCALAPPDATA%\CS2Servers\V2\instances.json` foi confirmado com o cabeçalho `CS2V2-DPAPI-1`. Não foram colocados segredos reais nos exemplos.

## Validação realizada

Com SDK local 10.0.405, foram executados os comandos seguintes.

```powershell
.\.dotnet\dotnet.exe build CS2Servers.sln -c Release
.\.dotnet\dotnet.exe test CS2Servers.sln -c Release
.\.dotnet\dotnet.exe publish src/CS2Servers.Desktop -c Release -r win-x64 --self-contained true -o artifacts/CS2Servers-win-x64
```

Compilação e publicação Release concluídas. 51 testes aprovados, incluindo os 48 existentes. Os novos testes verificam criação, edição, arquivo, restauro, reabertura do armazenamento, IDs e portas repetidos, campos inválidos, bloqueio de ficheiro, versões desatualizadas, temporário incompleto, recuperação após corrupção e conservação de propriedades desconhecidas e bytes da origem.

No Windows foram confirmados criar, editar, arquivar e restaurar pelo painel. As capturas a 800×600 e 1366×768 mostram as ações acessíveis. O formulário usa deslocamento vertical com Guardar e Cancelar fixos. Foi criada uma instância fictícia «Laboratório editado» no perfil para esse ensaio.

Ficam pendentes a simulação de corte real de energia durante a substituição e o ensaio de todas as mensagens de falha através da interface. As falhas de persistência e conflitos foram exercitados nos testes automatizados.
