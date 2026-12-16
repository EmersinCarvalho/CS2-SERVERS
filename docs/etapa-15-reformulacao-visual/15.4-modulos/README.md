# Etapa 15.4 — Módulos Integrados, Diálogos e Configurações

[Voltar ao índice da Etapa 15](../README.md)

**Data de conclusão:** 16/12/2026  
**Estado:** Concluída e validada (`artifacts/dev/v2.1-ui-preview-win-x64/`)

---

## 1. Subetapas concluídas

| Subetapa | Módulo / Escopo | Ficheiros principais | Documento |
| --- | --- | --- | --- |
| **15.4.1** | Contrato `IModuleView`, `InstallationPathStore`, shell lazy-in-memory e **Base CS2 e SteamCMD** | `IModuleView.cs`, `InstallationPathStore.cs`, `Cs2BaseView.xaml(.cs)` | [15.4.1 — Base CS2](15.4.1-base-cs2.md) |
| **15.4.2** | **Mapas e Steam Workshop** (Instalados, Workshop, Rotações + ordenação e progresso) | `MapsWorkshopView.xaml(.cs)` | [15.4.2 — Mapas e Workshop](15.4.2-mapas-workshop.md) |
| **15.4.3** | **Plugins e Extensões** (Frameworks, Plugins, Histórico + `PluginConfigEditorWindow` e RCON real) | `ExtensionsView.xaml(.cs)`, `PluginConfigEditorWindow.cs` | [15.4.3 — Plugins e Extensões](15.4.3-plugins-extensoes.md) |
| **15.4.4** | **Automatizações e Agendador** (4 KPIs, Tarefas, Monitorização/Recuperação, Histórico + `AutomationTaskDialog`) | `AutomationsView.xaml(.cs)`, `AutomationTaskDialog.cs` | [15.4.4 — Automatizações](15.4.4-automatizacoes.md) |
| **15.4.5** | **Backups e Recuperação** (4 KPIs, Backups, Agendamento, Histórico + assistentes em 3 passos) | `BackupsView.xaml(.cs)`, `BackupWizardDialog.cs` | [15.4.5 — Backups e Recuperação](15.4.5-backups-recuperacao.md) |
| **15.4.6** | **Configurações** em 6 grupos, diálogos secundários (`About`, `FirstRun`, `Diagnostics`, `InstanceEditor`) e validação integrada | `MainWindow.xaml(.cs)`, `AboutWindow.cs`, `FirstRunWindow.cs`, `DiagnosticsWindow.xaml`, `InstanceEditor.cs`, `Stage154ModulesTests.cs` | [15.4.6 — Configurações e Validação](15.4.6-configuracoes-gerais.md) |

---

## 2. Consolidação da arquitetura nesta etapa

- **Zero janelas paralelas para módulos principais:** os cinco módulos de gestão (*Base CS2*, *Mapas e Workshop*, *Plugins e Extensões*, *Automatizações* e *Backups e Recuperação*) correm embutidos no `ContentHost` da janela principal (`TopWindows = 1`), preservando as `Window` antigas removidas (`InstallationWindow`, `MapsWorkshopWindow`, `ExtensionsWindow`, `AutomationsWindow`, `BackupsWindow`) sem duplicação funcional.
- **Preservação de operações em curso ao trocar de secção:** as views implementam `IModuleView`, permanecem vivas em memória enquanto a janela principal está aberta e continuam transferências, verificações ou criação de backups ao navegar para outras páginas; ao fechar a janela principal, há aviso quando existem operações ativas.
- **`CS2Servers.Core` preservado:** nenhuma lógica de negócio ou segurança DPAPI/SHA-256 foi alterada no Core.

---

## 3. Validação integrada final no laboratório permanente (`task-4710`)

Executada sobre a publicação autónoma de desenvolvimento `artifacts/dev/v2.1-ui-preview-win-x64/CS2Servers.Desktop.exe` apontada ao laboratório permanente em `%LOCALAPPDATA%\CS2Servers\V2\Laboratory` (sem descarregar os ~70 GiB do AppID 730 e sem tocar em `C:\CS2Manager`, `artifacts/releases/v2.0.0/` ou `artifacts/CS2Servers-win-x64/`):

| Verificação | Resultado observado |
| --- | --- |
| Compilação Release (`CS2Servers.sln -c Release`) | **`0` erros, `0` avisos** |
| Suíte automatizada completa | **`150/150` aprovados** (`106` Core + `44` Desktop, `0` falhas, `0` ignorados) |
| Navegação embutida nos 6 módulos (`TopWindows` / títulos reais) | Todos em **`TopWins=1`** com títulos exatos (`Base CS2 e SteamCMD`, `Mapas e Steam Workshop`, `Plugins e Extensões`, `Automatizações e Agendador`, `Backups e Recuperação`, `Configurações`) |
| Diálogos modernizados abertos a partir das Configurações | `Sobre — CS2 Servers V2` e `Bem-vindo ao CS2 Servers V2` verificados via UIA |
| **Base CS2 (`NavBaseCs2Btn`)** | Estado `Verificada`, `Build=27215354`, `Size=67,20 GiB`, `Free=345,9 GiB`, inspeção SteamCMD concluída |
| **Arranque e paragem reais (`lab-01`)** | Arranque confirmado (`PID: 10160`, `Servidor pronto (12 vagas confirmadas).`) e paragem limpa (`RemainingCs2AfterStop: 0`, `FinalProcessCheck: Desktop=0 \| cs2=0`) |
| **Plugins e Extensões RCON (`OpenExtensionsBtn`)** | `CheckFrameworksRconBtn` atualizou o estado real dos frameworks a partir de `'Laboratório editado'` |
| **Mapas e Workshop (`OpenMapsBtn`)** | Troca real via RCON confirmada no servidor (`Mapa atual confirmado no servidor: de_inferno`) com `lab-02` preservado |
| **Automatizações (`OpenAutomationsBtn`)** | Tarefa temporária `CheckCs2Updates` criada, executada manualmente (`SucceededBefore=98 -> SucceededAfter=99`) e removida após o ensaio |
| **Backups e navegação (`OpenBackupsBtn`)** | Backup `"Backup Validacao 15.4"` criado após navegar imediatamente para o Dashboard e regressar (operação preservada), validado por SHA-256 (`Verified — Íntegro (5 ficheiros SHA-256 confirmados)`) e removido (`Before=8 -> AfterCleanup=8`, preservando os `3` backups protegidos) |
| **10 ciclos completos entre os 6 módulos (sem `GC.Collect`)** | `148,8 MiB -> 150,8 MiB` (`Delta = +2,0 MiB`) |
| **Auditoria de clipping horizontal (`HClip`) nas 5 resoluções** | `800×600`: **`0`** · `1024×768`: **`0`** · `1366×768`: **`0`** · `1920×1080`: **`0`** · `2560×1440`: **`0`** |
| **Telemetria (`CS2SERVERS_METRICS_LOG`, `105` amostras)** | CPU média **`2,28%`**, RAM privada máx. **`158,0 MiB`**, Working Set máx. **`239,3 MiB`**, Dispatcher Normal média **`0,56 ms`** (máx. `33,77 ms`), Dispatcher Input média **`0,15 ms`** |
| **Inspeção visual das 6 vistas em sessão ativa (`Distinct=20`)** | Todas as 6 imagens reais confirmadas sem sobreposição, texto cortado ou contraste deficiente |

> [!NOTE]
> Na [Etapa 15.5](../15.5-responsividade-acessibilidade.md), estas vistas integradas passaram também a implementar libertação sob demanda via `ModuleUiStateCache` + `ActiveOperationCompleted`, placeholders (`TextBoxAssist.Placeholder`) e contentores `EmptyStateBorder`/`*BannerBorder` centralizados em `Themes/Controls.xaml`.
