# Etapa 01 — Fundação

[Índice das etapas](README.md) · Concluída em 13/12/2026

A aplicação abre uma janela WPF vazia com o título “CS2 Server Manager V2” e termina quando o utilizador a fecha. Toda a implementação ficou em `C:\Users\EmersonPc\Documents\GitHub\CS2-SERVERS\`.

## Referências consultadas

Os caminhos seguintes partem da pasta `C:\Users\EmersonPc\Documents\GitHub\`.

- `ServerMaster-CS2-Levantamento-v2\README.md` e `proposta-v2.md` orientaram a escolha de WPF, a separação da lógica e o isolamento da produção.
- `MasterServer\README.md` e código da cópia local de `MasterServer`, com HEAD em `fb41b9fe013ec6f0fdc6b477a21996384cd4fbce`. A consulta foi estática. Não se executou nem alterou a V1.

| Ficheiro em `MasterServer/src/main/` | Fluxos observados para referência futura |
| --- | --- |
| `main.ts` | Arranque automático, atualizações, reinício diário e composição do estado com dados locais, rede e firewall. |
| `server/instanceStore.ts` | Normalização de configurações e IDs. A leitura pode criar diretórios ou gravar uma instância predefinida quando o catálogo está vazio ou ilegível. |
| `server/cs2ServerService.ts` | Atualização da base partilhada, arranque e paragem por instância, saúde, métricas, logs e comandos pela ponte local. |

O arranque da V2 nesta etapa limita-se à janela. Não lê dados de produção, não inicia CS2 ou SteamCMD e não configura tarefas, rede ou firewall.

## Ambiente e decisões

1. Confirmei que a raiz continha apenas `.git`. O Windows local é o Windows 11 Pro x64, compilação 26300. O comando `dotnet --info` encontrou o SDK 8.0.423 e o runtime Windows Desktop 8.0.29.
2. Escolhi **.NET 10 LTS** para Windows 11 x64. Segundo a [política de suporte da Microsoft](https://dotnet.microsoft.com/platform/support/policy/dotnet-core), o suporte do .NET 8 terminou em 10/11/2026 e o do .NET 10 está previsto até 14/11/2028. Consultei também a [matriz de compatibilidade do Windows](https://learn.microsoft.com/dotnet/core/install/windows#supported-versions).
3. Obtive o [SDK 10.0.405 para Windows x64](https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-x64.zip), confirmei o SHA-512 com os [metadados da Microsoft](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json) e extraí o ZIP para `.dotnet\`. Confirmei o runtime `Microsoft.WindowsDesktop.App 10.0.16`. Mantive a instalação existente e o PATH permanente intactos.
4. Criei a solução no formato `.sln`, adicionei os dois projetos e configurei a referência de Desktop para Core. Retirei a classe de exemplo da biblioteca. O Core ainda não contém lógica de negócio nem referências a WPF.
5. Defini `StartupUri="MainWindow.xaml"` e `ShutdownMode="OnMainWindowClose"`. Configurei o título, a dimensão inicial de 800 × 450 e a abertura centrada. O `.gitignore` exclui os resultados de compilação, ficheiros de IDE, o SDK local e os temporários de `.local\`.

## Estrutura criada

```text
CS2-SERVERS/
├── .gitignore
├── CS2Servers.sln
├── README.md
├── docs/
│   ├── README.md
│   └── etapa-01-fundacao.md
└── src/
    ├── CS2Servers.Core/
    │   └── CS2Servers.Core.csproj          (net10.0)
    └── CS2Servers.Desktop/
        ├── CS2Servers.Desktop.csproj       (net10.0-windows, WPF)
        ├── App.xaml
        ├── App.xaml.cs
        ├── MainWindow.xaml
        └── MainWindow.xaml.cs
```

## Comandos de criação

Registo da criação inicial. Para compilar uma cópia existente, usar apenas os [comandos do README](../README.md#compilar-e-executar).

```powershell
dotnet --info
# Após a extração do SDK, selecionar o .NET 10 apenas nesta sessão.
$env:DOTNET_ROOT = (Resolve-Path .\.dotnet).Path
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
dotnet --version
dotnet new sln --name CS2Servers --format sln
dotnet new wpf --name CS2Servers.Desktop --output src/CS2Servers.Desktop --framework net10.0 --no-restore
dotnet new classlib --name CS2Servers.Core --output src/CS2Servers.Core --framework net10.0 --no-restore
dotnet sln CS2Servers.sln add src/CS2Servers.Desktop src/CS2Servers.Core
dotnet add src/CS2Servers.Desktop reference src/CS2Servers.Core
```

## Validação no Windows

```powershell
dotnet sln CS2Servers.sln list
dotnet list src/CS2Servers.Core reference
dotnet list src/CS2Servers.Desktop reference
dotnet build CS2Servers.sln -c Release
.\.dotnet\dotnet.exe run --project src/CS2Servers.Desktop -c Release --no-build
```

| Verificação | Resultado observado |
| --- | --- |
| Projetos e dependências | Dois projetos na solução. Desktop referencia Core. Core não referencia outros projetos. |
| Compilação Release | Restauro e compilação de ambos os projetos com 0 erros e 0 avisos. |
| Abertura do executável Release | A automação de interface do Windows identificou uma janela WPF visível de 800 × 450 com o título exato “CS2 Server Manager V2”. O processo respondia a mensagens. |
| Fecho normal | O pedido `CloseMainWindow()` foi aceite. `WaitForExit(10000)` confirmou o fim do processo com código 0, sem encerramento forçado. |
| Execução pelo SDK local | `dotnet run` abriu a janela com o mesmo título e terminou com código 0 após o fecho. |

Para repetir o teste manualmente, executar o último comando, conferir o título e fechar a janela com o botão **×**. Confirmar que o PowerShell recupera o controlo e que `$LASTEXITCODE` vale `0`.

**Verificações pendentes da Etapa 01** — nenhuma no Windows testado. O catálogo, o painel e as integrações com servidores ficam fora desta entrega.
