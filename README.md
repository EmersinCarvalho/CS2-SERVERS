# CS2 Server Manager V2

Aplicação Windows em C# e WPF para gerir localmente várias instâncias de servidores dedicados de CS2. A V2 é independente do MasterServer em produção.

O painel abre o perfil próprio da V2 com o Dashboard atualizado da **Etapa 17.1**. Permite gerir instâncias ([Etapa 04](docs/etapa-04-configuracao-instancias.md)), preparar a base CS2 e o SteamCMD ([Etapa 05](docs/etapa-05-base-cs2.md) · validada com AppID 730 real na [Etapa 13.1](docs/etapa-13-validacao-integrada/13.1-instalacao-real.md)), controlar o ciclo de vida dos processos ([Etapa 06](docs/etapa-06-ciclo-de-vida.md) · validada com `cs2.exe` real na [Etapa 13.2](docs/etapa-13-validacao-integrada/13.2-ciclo-de-vida-real.md)), observar métricas, registos e ligações ([Etapa 07](docs/etapa-07-observacao.md) · validada com `cs2.exe` real na [Etapa 13.3](docs/etapa-13-validacao-integrada/13.3-monitorizacao-rcon-real.md)), operar consola RCON, ações rápidas e jogadores ([Etapa 08](docs/etapa-08-gestao-servidores.md) · validada com `cs2.exe` real/bots na [Etapa 13.3](docs/etapa-13-validacao-integrada/13.3-monitorizacao-rcon-real.md)), gerir mapas, Steam Workshop e rotações por instância ([Etapa 09](docs/etapa-09-gestao-mapas-workshop.md) · validada com `cs2.exe` e `steamcmd.exe` reais na [Etapa 13.4](docs/etapa-13-validacao-integrada/13.4-mapas-workshop-real.md)), gerir frameworks, plugins e configurações ([Etapa 10](docs/etapa-10-plugins-extensoes.md) · validada com Metamod, CounterStrikeSharp, CS2Fixes e plugins reais na [Etapa 13.5](docs/etapa-13-validacao-integrada/13.5-frameworks-plugins-real.md)), agendar automatizações e recuperação automática ([Etapa 11](docs/etapa-11-automatizacoes-agendador.md) · validada com `cs2.exe` e SteamCMD reais na [Etapa 13.6](docs/etapa-13-validacao-integrada/13.6-automatizacoes-real.md)) e criar, verificar e restaurar backups ([Etapa 12](docs/etapa-12-backups-recuperacao.md) · validada com `cs2.exe` e base reais na [Etapa 13.7](docs/etapa-13-validacao-integrada/13.7-backups-recuperacao-real.md)). A validação integrada (`13.1`–`13.8`) encontra-se concluída em [Etapa 13](docs/etapa-13-validacao-integrada/README.md), a versão inicial `v2.0.0` em [Etapa 14](docs/etapa-14-instalador-distribuicao.md) e a reformulação visual + publicação pública `v2.1.0` na [Etapa 15](docs/etapa-15-reformulacao-visual/README.md).

Os dados ficam em `%LOCALAPPDATA%/CS2Servers/V2/instances.json`, protegidos por Windows DPAPI (`CurrentUser`), incluindo cópias `.bak` e rejeitadas. Usa **Criar** ou abre um catálogo externo e escolhe **Importar cópia** para o tornar editável no perfil. **Editar** conserva o ID e pede confirmação de reinício quando altera uma instância em execução. **Arquivar** conserva a configuração, acessível em **Restaurar**. **Recuperar backup** repõe a gravação anterior.

### Base CS2, ciclo de vida e observação

- **Base CS2:** escolhe uma pasta vazia ou já marcada pela V2 (por omissão `%LOCALAPPDATA%/CS2Servers/V2/Laboratory`), verifica espaço livre (80 GiB para instalação inicial, 10 GiB para atualização), descarrega/executa o SteamCMD e consulta o histórico de operações. Pastas não vazias sem marca V2 (como a instalação V1) são recusadas.
- **Controlo de instâncias:** **Iniciar**, **Parar** e **Reiniciar** geram `servermaster-<id>.cfg` e segredo RCON protegido em DPAPI, validam porta e executável, impedem arranques duplicados e assinalam `Conflito externo` se existir processo ou porta sem identidade V2 confirmada.
- **Observação e ligação:** mostra tempo ativo, CPU, RAM e jogadores distinguindo dados confirmados, estimados e desconhecidos; apresenta registos limitados por instância com pesquisa, pausa, indicador de descartes em rajada e rotação em ficheiro (`logs\server.log`); permite **Copiar ligação local** (`connect <ip>:<porta>`) offline e executar **Verificar ligação externa** separadamente.
- **Gestão RCON:** organiza o painel da instância nas abas **Visão geral**, **Consola**, **Jogadores** e **Configurações**, com consola RCON assíncrona, histórico navegável pelas setas, ações rápidas (`changelevel`, `mp_restartgame 1`, `status`, `exec`, `say`) e listagem/expulsão/banimento de jogadores (`kickid`/`banid`) usando credenciais protegidas por DPAPI.
- **Mapas e Steam Workshop:** em **Mapas e Workshop**, lista e classifica mapas oficiais, personalizados e Workshop da base partilhada (incluindo addons runtime do `cs2.exe`), consulta metadados e coleções na Steam Web API, instala/atualiza itens via `workshop_download_item 730` e configura rotações dinâmicas por instância (`rotations.json`, `nextlevel`, `+host_workshop_map`, `+host_workshop_collection`), com aviso de referências em rotações e bloqueio de mapas oficiais ou ativos.
- **Plugins e Extensões:** em **Plugins e Extensões**, deteta e gere Metamod:Source, CounterStrikeSharp e CS2Fixes na base partilhada (com verificação SHA-256, `gameinfo.gi`, rollback e bloqueio enquanto existirem servidores ativos), importa plugins por ZIP/GitHub com validação anti-Zip Slip, permite definir o **âmbito** de cada plugin (**Global** ou **Por instância** com isolamento real em `cs2.exe` via `+css_basepath` e NTFS Junctions, mantendo plugins antigos como **Legado** até migração explícita; frameworks ficam fora desta escolha), diferencia instalação em disco de carregamento confirmado via RCON (`meta list`/`css_plugins list`) e edita ficheiros JSON/CFG/INI/TOML com backup automático. Ver [Âmbito de plugins](docs/plugins-ambito-por-instancia.md).
- **Automatizações e agendador:** em **Automatizações**, configura tarefas por horário fixo/dias da semana ou intervalo (arranque/paragem/reinício, reinício sem jogadores, verificações/atualização segura CS2, limpeza de logs rodados e comandos RCON), define recuperação automática por instância após crashes inesperados (com backoff progressivo e bloqueio após falhas consecutivas) e consulta monitorização e histórico persistido em `automations.json` enquanto o gestor estiver aberto.
- **Perfis de operação (`Manual`, `Semiautomático`, `Automático`):** em **Definições → 3. Perfis de operação**, escolhe o nível de autonomia partilhado entre a interface e o Worker (mesmo com a janela fechada), pré-visualiza exatamente o que será automático antes de guardar, configura arranque automático/janela/política de jogadores/notificações por instância e pausa ou retoma automações temporariamente. Ver [Perfis de Operação](docs/perfis-de-operacao.md).
- **Backups e recuperação:** em **Backups e Recuperação**, cria backups completos, individuais ou personalizados (excluindo por padrão os ficheiros oficiais do CS2 recuperáveis pelo SteamCMD), verifica integridade SHA-256 por ficheiro, exporta cópias portáteis sem credenciais ou cifradas com AES-256-GCM, restaura com pré-visualização, deteção de conflitos e rollback transacional, e configura retenção e pontos de recuperação automáticos.
- **Integrações (MixCS2.pt / Dotrak e outros sites):** em **Integrações**, o **MixCS2.pt** vem pré-configurado nativamente (`60 s` heartbeat, `180 s` expiração, credenciais protegidas por Windows DPAPI `CurrentUser` via provisionamento privado único ou **Configurações avançadas `⚙`**). Permite editar IDs Dotrak (`1000–9999`) diretamente na tabela com mensagens de erro específicas (incluindo botão **Abrir Painel DEV** para `SERVER_ARCHIVED`). A automação de Retake foi retirada do gestor na `v2.2.16` (planeada futuramente no `BricsPlugin`). Ver [Integração MixCS2.pt](docs/integracao-dotrak.md) e [Notificações](docs/notificacoes.md).

## Versão `v2.2.16` (pronta para aprovação; sem instalador gerado)

- Versão **`2.2.16`** (`2.2.16.0`) preparada no código fonte sobre a base estável `v2.2.14` (preservando os fixes `v2.2.12`/`v2.2.13`), com integração nativa **MixCS2.pt** e **notificações deduplicadas**. Ver [Entrega `v2.2.16`](docs/entrega-v2.2.16.md), [Changelog](CHANGELOG.md), [Notificações](docs/notificacoes.md) e [Integração MixCS2.pt](docs/integracao-dotrak.md).
- Os instaladores anteriores (`v2.2.14`, `v2.2.15`, etc.) permanecem preservados em `artifacts/releases/`.
- **Atualizar ou reparar (incluindo legadas `v2.0.0`/`v2.1.0`):** execute o instalador sobre a mesma pasta de uma instalação V2 existente (mesmo com resíduos multi-ficheiro de `v2.0.0`/`v2.1.0`, incompleta ou com versões incompatíveis) para atualizar e limpar ficheiros obsoletos preservando `%LOCALAPPDATA%\CS2Servers\V2`.
- **Reinstalar após desinstalar:** pode escolher a mesma pasta anterior — resíduos reconhecidos da V2 são tratados com segurança; pastas com ficheiros desconhecidos ou pertencentes à V1 (`C:\CS2Manager`) são recusadas sem apagar nenhum ficheiro.
- **Arranque automático:** após reparação ou mudança de pasta, a entrada `HKCU\...\Run\CS2ServersV2_Worker_Autostart` é atualizada para o executável atual sem criar entradas duplicadas.
- [Entrega `v2.2.16`](docs/entrega-v2.2.16.md) · [Changelog](CHANGELOG.md) · [Notificações](docs/notificacoes.md) · [Integração MixCS2.pt](docs/integracao-dotrak.md) · [Entrega `v2.2.14`](docs/entrega-v2.2.14.md) · [Correção de plugins (`v2.2.12`)](docs/correcao-reconhecimento-plugins.md) · [Entrega `v2.2.11`](docs/entrega-v2.2.11.md) · [Entrega `v2.2.9`](docs/entrega-v2.2.9.md) · [Notas da versão 2.2.9](docs/release/v2.2.9.md) · [Âmbito de plugins](docs/plugins-ambito-por-instancia.md) · [Grelha de cartões](docs/plugins-grelha-de-cartoes.md) · [Abertura e DPI](docs/janela-startup-dpi-multimonitor.md) · [Configurações → Geral](docs/configuracoes-geral-refinamento.md) · [Correção da CPU](docs/correcao-monitorizacao-cpu.md) · [Reinstalação e reparação](docs/reinstalacao-e-reparacao.md) · [Instalação](docs/guia-instalacao.md) · [Utilizador](docs/guia-utilizador.md) · [Atualização](docs/guia-atualizacao.md) · [Desinstalação](docs/guia-desinstalacao.md)

### Funções rápidas do painel

- Escolhe **Abrir catálogo** ou **Ctrl+O** em **Configurações → Perfil e modo de dados** para abrir uma [amostra JSON](samples/catalogs/) em leitura (**Desconhecido**), ou usa **Usar demonstração** para regressar aos exemplos simulados.
- Usa **Ctrl+F** para pesquisar por nome, ID ou mapa no Dashboard ou Servidores e **Esc** nos diálogos/modais para fechar rapidamente.

Para recriar o instalador da versão 2.2.1, usa o SDK .NET 10 e o Inno Setup 6.

```powershell
powershell -File scripts/build-release.ps1
```

## Pré-requisitos de desenvolvimento

- Windows 11 x64 com sessão gráfica.
- [SDK .NET 10 LTS para Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0), que inclui o runtime de ambiente de trabalho para WPF.

## Compilar e executar

Na raiz da solução, em PowerShell, usa estes comandos se o SDK 10 estiver no `PATH`.

```powershell
dotnet build CS2Servers.sln -c Release
dotnet run --project src/CS2Servers.Desktop -c Release --no-build
```

Nesta máquina, o SDK 10 está em `.dotnet\` e o `dotnet` do sistema aponta para o SDK 8. Para usar a instalação local, executa estes comandos na raiz.

```powershell
.\.dotnet\dotnet.exe build CS2Servers.sln -c Release
.\.dotnet\dotnet.exe run --project src/CS2Servers.Desktop -c Release --no-build
```

A pasta `.dotnet\` é ignorada pelo Git. Numa nova cópia do repositório, instala o SDK 10 para usar o primeiro conjunto de comandos.

## Executar os testes

Após compilar em Release, executa na raiz com o SDK local.

```powershell
.\.dotnet\dotnet.exe test CS2Servers.sln -c Release --no-build --no-restore
```

Com o SDK 10 no `PATH`, usa `dotnet test CS2Servers.sln -c Release --no-build --no-restore`. A primeira compilação pode precisar de Internet para obter os pacotes de teste do NuGet. O leitor funciona offline. Os testes usam [catálogos fictícios](samples/catalogs/) e ficheiros temporários isolados.

## Documentação

Consulta o [índice das etapas em docs](docs/README.md) para ver o estado, as decisões e os resultados de cada entrega.

- [Etapa 17.1 — Refinamento visual da versão 2.2.1](docs/etapa-17-refinamento-visual/README.md)
