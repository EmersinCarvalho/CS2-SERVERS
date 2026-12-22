# Etapa 17 — Refinamento visual

A versão oficial 2.2.1 publica o Dashboard, o cabeçalho, o painel direito, os cards dos servidores e o ícone aprovados na preview da Etapa 17.1. [Notas da versão e instalador](../release/v2.2.1.md)

- [17.1 — Dashboard minimalista e validação](17.1-dashboard-minimalista.md)
- [Iconografia e estados](iconografia.md)
- [Capturas antes e depois](screenshots/)

## Preview aprovada

Executar `CS2Servers.Desktop.exe` em `artifacts/dev/v2.2.1-ui-preview-win-x64/` e escolher **Explorar em modo de demonstração** na primeira execução. O título da janela identifica a preview. O pacote é autónomo para Windows x64 e inclui o Desktop, o Worker, o Updater e o catálogo de demonstração.

O perfil predefinido da preview é `%LOCALAPPDATA%\CS2Servers\V2UiPreview`, com base CS2 própria e IPC associado a esse diretório. A compilação de preview usa um mutex e uma entrada predefinida de arranque automático próprios. Para ensaios com servidores, configurar uma base e portas de laboratório nesse perfil.

A publicação da preview usou `dotnet publish -c Release -r win-x64 --self-contained true -p:UiPreview=true -p:PublishSingleFile=true -p:DebugType=none -p:DebugSymbols=false` para cada executável. O pacote histórico da preview usa metadados 2.2.0. O instalador oficial usa os metadados Windows 2.2.1.0.

