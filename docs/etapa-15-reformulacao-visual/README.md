# Etapa 15 — Reformulação Visual e Experiência do Utilizador (UI/UX)

[Voltar ao índice de etapas](../README.md)

Esta etapa reformula a apresentação e organização da interface WPF do **CS2 Servers V2** em .NET 10 puro (sem Electron, WebView ou bibliotecas visuais pesadas), preservando integralmente toda a arquitetura funcional do `CS2Servers.Core`, proteção DPAPI, fluxos validados nas Etapas 01–14 e o pacote estável `v2.0.0`.

## Arquitetura visual adotada

- **Estrutura em 3 áreas (`MainWindow`):**
  1. **Sidebar esquerda recolhível (`228 px` expandida / `64 px` recolhida, `#101722`)** organizada em **Principal** (*Dashboard*, *Servidores*), **Gestão** (*Base CS2*, *Mapas e Workshop*, *Plugins e Extensões*, *Automatizações*, *Backups e Recuperação*) e **Sistema** (*Configurações*, *Sobre*).
  2. **Área central de conteúdo (`#0B1018`)** com cabeçalho contextual limpo (título da secção, badge de modo/origem, ações contextuais apenas quando aplicável e toggle do painel direito).
  3. **Painel contextual direito (`272 px`, `#101722`)** com estado do sistema em tempo real, desempenho do gestor, alertas do catálogo, atividade recente real da sessão e atalhos rápidos — ocultado automaticamente abaixo de `1100 px` de largura.
- **Identidade visual e Design System (`src/CS2Servers.Desktop/Themes/`):**
  - Fundo principal `#0B1018` · Sidebar `#101722` · Cards `#141E2C` · Bordas `#263344`
  - Cor principal `#5EEAD4` · Texto `#F1F5F9` / `#94A3B8`
  - Estados: Sucesso `#34D399` · Erro `#F87171` · Aviso `#FBBF24`
- **Responsividade alvo:** `800×600`, `1024×768`, `1366×768`, `1920×1080` e `2560×1440`.

## Subetapas da Etapa 15

| Subetapa | Escopo | Estado | Documento |
| --- | --- | --- | --- |
| **15.1** | Design System modular, nova shell de 3 áreas, navegação lateral, Configurações e persistência de preferências UI | Concluída e aprovada em 16/12/2026 | [15.1 — Design System e Shell](15.1-design-system-shell.md) |
| **15.2** | Dashboard completo, 4 KPIs reais, pesquisa/filtros/ordenação, Grelha/Lista, cards com arte de mapa, card Novo servidor e painel direito em 3 cards | **Concluída e validada em 16/12/2026** | [15.2 — Dashboard e Cards](15.2-dashboard-cards-servidores.md) |
| **15.3** | Página de gestão individual do servidor e polimento de consola/jogadores | **Concluída e validada em 16/12/2026** | [15.3 — Gestão individual do servidor](15.3-gestao-individual-servidor.md) |
| **15.4** | Alinhamento visual dos módulos embutidos, configurações e diálogos secundários ao Design System | **Concluída e validada em 16/12/2026** | [15.4 — Módulos Integrados](15.4-modulos/README.md) |
| **15.5** | Auditoria visual, padronização Design System (`Colors`/`Controls`), acessibilidade, responsividade e otimização de memória/CPU | **Concluída e validada em 16/12/2026** | [15.5 — Responsividade e Acessibilidade](15.5-responsividade-acessibilidade.md) · [Design System V2.1](design-system.md) |
| **15.6** | Auditoria final, `2.1.0`, 17 capturas reais, instalador/upgrade e soak 30 min (3 servidores) | **Concluída e aprovada em 17/12/2026** | [15.6 — Validação e publicação](15.6-validacao-publicacao.md) · [Relatório final](relatorio-final-reformulacao.md) · [Notas `v2.1.0`](../release/v2.1.0.md) |

> [!IMPORTANT]
> Os artefactos originais da versão `v2.0.0` em `artifacts/releases/v2.0.0/` e `artifacts/CS2Servers-win-x64/` foram integralmente preservados. Os artefactos definitivos da versão **`v2.1.0`** encontram-se publicados em `artifacts/CS2Servers-v2.1.0-win-x64/` e `artifacts/releases/v2.1.0/`.
