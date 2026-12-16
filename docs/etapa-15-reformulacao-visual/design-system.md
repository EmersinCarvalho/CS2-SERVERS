# Design System V2.1 — CS2 Servers V2

[Voltar ao índice da Etapa 15](README.md)

**Versão:** V2.1 (`Themes/DesignSystem.xaml`)  
**Última atualização:** 16/12/2026

---

## 1. Estrutura dos recursos

Todos os tokens visuais, estilos e templates ficam centralizados em WPF nativo (`src/CS2Servers.Desktop/Themes/`) e expostos via [`PanelStyles.xaml`](../../src/CS2Servers.Desktop/PanelStyles.xaml):

- [`Themes/Colors.xaml`](../../src/CS2Servers.Desktop/Themes/Colors.xaml) — paleta cromática, cores semânticas e *brushes* congelados (`po:Freeze="True"`).
- [`Themes/Typography.xaml`](../../src/CS2Servers.Desktop/Themes/Typography.xaml) — hierarquia tipográfica em `Segoe UI` e `Consolas`.
- [`Themes/Controls.xaml`](../../src/CS2Servers.Desktop/Themes/Controls.xaml) — estilos globais, botões, inputs com *placeholder*, barras de progresso, tabs, menus, scrollbars, estados operacionais e contentores semânticos.
- [`Themes/DesignSystem.xaml`](../../src/CS2Servers.Desktop/Themes/DesignSystem.xaml) — dicionário agregador carregado por [`App.xaml`](../../src/CS2Servers.Desktop/App.xaml).

---

## 2. Paleta cromática e contraste (WCAG AA)

| Token (`Brush`) | Cor Hex | Aplicação | Contraste sobre `#141E2C` |
| --- | --- | --- | --- |
| `BgPrimary` | `#0B1018` | Fundo da área central | — |
| `BgSidebar` | `#101722` | Sidebar esquerda, painel direito e banners neutros | — |
| `BgCard` | `#141E2C` | Superfície padrão de cards | — |
| `BgCardHover` | `#1A2738` | Estado *hover* em cards, itens e menus | — |
| `BgInput` | `#0E1622` | Campos de texto, listas internas e barras de fundo | — |
| `ConsoleBg` | `#080D14` | Fundo dedicado de terminais RCON e SteamCMD | — |
| `BorderDefault` | `#263344` | Bordas padrão de cards e controlos | — |
| `BorderSubtle` | `#1C2736` | Divisores internos e separadores | — |
| `AccentPrimary` | `#5EEAD4` | Destaque principal, indicadores ativos e barra de progresso | — |
| `AccentPrimaryHover` | `#7BF2DF` | Realce e indicador indeterminado | — |
| `AccentPrimarySubtle` | `#1E5EEAD4` | Fundo ativo discreto | — |
| `AccentOnPrimary` | `#0B1018` | Texto/ícone sobre `AccentPrimary` | — |
| `TextPrimary` | `#F1F5F9` | Títulos, métricas e texto principal | > 14,0 : 1 (AAA) |
| `TextSecondary` | `#94A3B8` | Legendas, descrições e rótulos de campo | ~ 6,4 : 1 (AA) |
| `TextTertiary` | `#8294AC` | Placeholders, caminhos longos e metadados secundários (ajustado de `#64748B` na Etapa 15.5) | >= 4,5 : 1 (AA) |
| `FocusRingBrush` | `#F1F5F9` | Anel de foco visível por teclado em botões, checkboxes e abas | — |
| `StatusSuccess` / `Subtle` | `#34D399` / `#1F34D399` | Servidor pronto, verificação SHA-256 íntegra, arranque | — |
| `StatusWarning` / `Subtle` | `#FBBF24` / `#1FFBBF24` | Estados transitórios, avisos e alertas reversíveis | — |
| `StatusError` / `Subtle` | `#F87171` / `#1FF87171` | Falhas, conflitos externos e ações destrutivas | — |
| `StatusInfo` / `Subtle` | `#60A5FA` / `#1F60A5FA` | Notas informativas e arquitetura partilhada | — |

---

## 3. Tipografia (`Typography.xaml`)

- **Família principal:** `Segoe UI` (13–14 px base em texto corrido).
- **Família monoespaçada (`MonoText`):** `Consolas` `12 px` para portas, PIDs, caminhos, consolas e históricos.
- **Ícones (`Icon`):** `Segoe MDL2 Assets` (`16 px` base) vetorizados e combinados com texto/tooltips.
- **Estilos nomeados:** `PageTitleText` (`20 px SemiBold`), `SectionHeadingText` (`15 px SemiBold`), `CardTitleText` (`14 px SemiBold`), `BodyText` (`13 px`), `CaptionText` (`12 px`, `TextSecondary`), `FieldLabel` (`12 px`, `TextSecondary`), `FieldValue` (`16 px SemiBold`, *trimming* com *tooltip* automático), `NavGroupLabel` (`11 px SemiBold`, `TextTertiary`) e `KpiValueText` (`26 px SemiBold`).

---

## 4. Componentes e estilos reutilizáveis

### 4.1 Contentores e estado

- `CardBorder` (`Padding=16`, `CornerRadius=8`) e `CompactCardBorder` (`Padding=12`, `CornerRadius=7`).
- `EmptyStateBorder` (`BgSidebar`, `BorderSubtle`, `CornerRadius=8`, `Padding=20,18`): usado em todas as listas principais para distinguir listas vazias de resultados filtrados sem correspondência.
- Banners semânticos padronizados (`CornerRadius=8`, `Padding=12,9`): `InfoBannerBorder`, `WarningBannerBorder`, `ErrorBannerBorder` e `SuccessBannerBorder`.
- `ConsoleSurfaceListBox`: superfície monoespaçada virtualizada (`VirtualizingPanel.VirtualizationMode="Recycling"`) sobre `ConsoleBg` sem scroll horizontal.

### 4.2 Controlos interativos e acessibilidade

- **Botões:** estilo implícito padrão (`BgCard` + `BorderDefault`), `PrimaryButton` (`AccentPrimary` + `AccentOnPrimary`), `SuccessButton` (`StatusSuccessSubtle` + `StatusSuccess`, centralizando os botões de arranque na Etapa 15.5), `DangerButton` (`StatusErrorSubtle` + `StatusError`), `GhostButton`, `IconToggleButton` (`32×32` mínimo) e `SidebarNavButton` (indicador esquerdo de `3 px` ativo via `Tag="Active"`). Todos incluem um `FocusRing` (`1,5 px`, `FocusRingBrush`) visível apenas em `IsKeyboardFocused="True"`.
- **Inputs (`TextBox`, `PasswordBox`, `ComboBox`, `CheckBox`):** cantos de `6 px` (`CheckBox` `4 px`), destaque `AccentPrimary` em foco e suporte nativo para `controls:TextBoxAssist.Placeholder` (`Controls/UiAssists.cs`) visível quando `Text` está vazio.
- **`ProgressBar`:** estilo implícito escuro sobre `BgInput` com cantos de `3 px`, indicador `AccentPrimary` e destaque `PART_GlowRect` em modo indeterminado.
- **`StatusLabel` e `StatusPillBorder`:** combinam sempre **ícone semântico + texto + cor** (`&#xE73E;` pronto/online, `&#xE895;`/`&#xE7BA;` em transição/paragem, `&#xEA39;` falha/conflito, `&#xE769;` parado/offline).
- **Menus, scrollbars e abas:** `MenuItem` com realce escuro (`BgCardHover`), `Separator` discreto em `BorderSubtle`, `ScrollBar` fina de `9 px` (`ScrollThumbDefault`/`ScrollThumbHover`) e `InstanceTabItem` com anel de foco `FocusRingBrush`.

### 4.3 Componentes compostos e modais

- `KpiMetricCard` (`Controls/KpiMetricCard.xaml`) — card de métrica reutilizado em Dashboard, Gestão individual, Base CS2, Automatizações e Backups (`ValueAutomationId` distinto de `x:Name`).
- `ServerCardControl` (`Controls/ServerCardControl.xaml`) — card panorâmico de instância com arte vetorial local ou miniatura Workshop limitada via `MapArtworkService`.
- `ResourceSparklineControl` (`Controls/ResourceSparklineControl.xaml`) — gráfico vetorial nativo sem bibliotecas externas.
- `ModalWindowHelper` (`Services/ModalWindowHelper.cs`) — garante que todos os diálogos (`AboutWindow`, `FirstRunWindow`, `DiagnosticsWindow`, `InstanceEditor`, `PluginConfigEditorWindow`, `AutomationTaskDialog`, `CreateBackupDialog`, `RestoreBackupDialog`) se ajustam a `SystemParameters.WorkArea` com margem de `32 px` e fecham de forma segura com `Escape` sem disparar ações destrutivas.
