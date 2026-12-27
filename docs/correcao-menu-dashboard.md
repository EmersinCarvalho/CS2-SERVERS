# Correção visual do menu de três pontos no cartão de servidor (Dashboard)

**Data:** 22/12/2026  
**Versão:** `2.2.4` (`2.2.4.0` nos três executáveis publicados)

## 1. Problema reproduzido

Ao abrir o menu de três pontos (`...`) do cartão **“Meu Servidor CS2”** no Dashboard, surgia uma faixa branca vertical (~30 DIP de largura) sobre o início de todas as opções (`Gerir servidor`, `Copiar ligação local`, `Editar instância`, `Mapas e Workshop` e `Arquivar instância`), além de um separador claro recuado.

O defeito foi reproduzido antes da correção no executável publicado `artifacts\CS2Servers-v2.2.4-win-x64\CS2Servers.Desktop.exe` usando um perfil descartável isolado via `CS2SERVERS_V2_DATA_DIR`.

## 2. Causa raiz e auditoria dos menus

1. **`<Style TargetType="ContextMenu">` sem `OverridesDefaultStyle` nem `ControlTemplate` ([Controls.xaml](../src/CS2Servers.Desktop/Themes/Controls.xaml)):**  
   O estilo implicitamente aplicado apenas definia `Background`, `Foreground`, `BorderBrush`, `BorderThickness` e `Padding`. O WPF continuava a usar o template padrão **Aero2**, que desenha retângulos claros verticais (`#FFD7D7D7`/`#FFFFFFFF`) para a coluna de ícones à esquerda.
2. **Incompatibilidade com `<Style TargetType="MenuItem">`:**  
   O `ControlTemplate` personalizado de `MenuItem` removia a coluna de ícones (`Padding="10,6"`), fazendo o texto começar em `x ≈ 14 DIP` e colidir diretamente com a faixa branca vertical do Aero2.
3. **Separador interno não estilizado:**  
   Dentro de um `ContextMenu`, o WPF resolve `<Separator/>` através de `{x:Static MenuItem.SeparatorStyleKey}` (e não pelo estilo implícito `TargetType="Separator"`), recaindo no separador claro e recuado do Aero2.
4. **Auditoria de outros menus na aplicação:**  
   Todos os menus de contexto da aplicação partilham o mesmo estilo implícito em `Controls.xaml`:
   - Cartão de servidor no Dashboard: [ServerCardControl.xaml](../src/CS2Servers.Desktop/Controls/ServerCardControl.xaml) (`CardContextMenu`, 5 opções + separador).
   - Cabeçalho da gestão individual de servidor: [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml) (`DetailMoreMenuBtn`, 4 opções + separador).
   - Menus de contexto padrão (ex.: clique direito).  
   Portanto, o menu de detalhe individual apresentava a mesma falha e foi corrigido em simultâneo.

## 3. Correções aplicadas

- **[Controls.xaml](../src/CS2Servers.Desktop/Themes/Controls.xaml):**
  - Substituído o estilo implícito de `ContextMenu` com `OverridesDefaultStyle="True"`, `SnapsToDevicePixels="True"`, `UseLayoutRounding="True"`, `HasDropShadow="False"`, `MinWidth="196"`, `Padding="5"`, `FontSize="12.5"`, `Grid.IsSharedSizeScope="True"` e um `ControlTemplate` próprio escuro (`BgCard` `#141E2C`, `BorderDefault` `#263344`, `CornerRadius="8"`), com sombra projetada numa `Border` irmã (`DropShadowEffect` preto, `Opacity="0.55"`, `BlurRadius="14"`, `ShadowDepth="4"`) para manter a nitidez do texto (`ClearTypeHint="Enabled"`).
  - Adicionado `<Style x:Key="{x:Static MenuItem.SeparatorStyleKey}" TargetType="Separator">` com `OverridesDefaultStyle="True"` e `BorderSubtle` (`#1C2736`).
  - Refinado `<Style TargetType="MenuItem">` com `OverridesDefaultStyle="True"`, `Padding="12,7"`, `MinHeight="32"`, `Cursor="Hand"`, `RecognizesAccessKey="True"`, destaque de foco/rato (`BgCardHover` + `BorderDefault`), estado pressionado (`AccentPrimarySubtle` + `AccentPrimary`) e estado desativado (`Opacity="0.45"`, `Cursor="Arrow"`).
- **[ServerCardControl.xaml](../src/CS2Servers.Desktop/Controls/ServerCardControl.xaml) / [.cs](../src/CS2Servers.Desktop/Controls/ServerCardControl.xaml.cs) e [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml) / [.cs](../src/CS2Servers.Desktop/MainWindow.xaml.cs):**
  - Configurado `HorizontalOffset = -6` e `VerticalOffset = 0` sob `PlacementMode.Bottom` para alinhar a superfície visível do menu com o botão (compensando a margem da sombra) sem prejudicar a inversão automática junto às bordas do ecrã.
  - Ligado `ContextMenuOpening` em ambos os botões para garantir a ligação correta do `DataContext` (`IsProfileMode`) quando abertos por teclado (`Shift+F10`) ou clique direito.
  - Todas as opções, handlers, permissões e confirmações existentes foram preservados integralmente.

## 4. Validação realizada

### 4.1 Compilação e testes automatizados
- Compilação `dotnet build CS2Servers.sln -c Release -warnaserror`: **0 avisos, 0 erros**.
- Execução sequencial das 4 suítes: **335/335 testes aprovados**:
  - `CS2Servers.Core.Tests`: **202/202**
  - `CS2Servers.Desktop.Tests`: **98/98** (inclui 5 novos testes em [ContextMenuStyleTests.cs](../tests/CS2Servers.Desktop.Tests/ContextMenuStyleTests.cs))
  - `CS2Servers.Worker.Tests`: **22/22**
  - `CS2Servers.Updater.Tests`: **13/13**

### 4.2 Escalas DPI (100%, 125% e 150%)
- A sessão nativa do Windows desta máquina opera a **100% (`96 DPI`, `1920×1080`, área útil `1920×1032`)**.
- As escalas **100% (`96 DPI`)**, **125% (`120 DPI`)** e **150% (`144 DPI`)** foram validadas por renderização WPF STA (`RenderTargetBitmap`) em `ContextMenuStyleTests.ContextMenu_RendersWithoutVerticalWhiteStripe_AtMultiDpi`, confirmando dimensões coerentes e ausência de faixa clara vertical na coluna `x = 20..40 DIP` (zero `Rectangle` Aero2 no template). A validação visual nativa no SO a 125% e 150% permanece opcional em monitor com essas escalas ativas.

### 4.3 Validação ao vivo no Windows (perfil descartável isolado)
Executada sobre o executável republicado `artifacts\CS2Servers-v2.2.4-win-x64\CS2Servers.Desktop.exe` com `CS2SERVERS_V2_DATA_DIR` isolado (sem tocar em `%LOCALAPPDATA%\CS2Servers\V2`, `C:\CS2Manager` nem processos do utilizador):

- **Janela maximizada (`1920×1032`):** botão `537,369,32,32`, menu `531,401,196,200` — alinhado, fundo escuro uniforme, cantos arredondados sem artefacts pretos, separador discreto e zero faixa branca.
- **Janela reduzida (`960×640`) junto às bordas direita/inferior:** botão `1488,903,32,32`, menu invertido automaticamente para cima em `1482,703,196,200` (`InsideWorkArea=True`), sem cortes.
- **Menu da gestão individual (`DetailMoreMenuBtn`):** botão `1577,181,34,33`, menu `1571,214,212,167`, todas as 4 opções legíveis e consistentes com o tema escuro.
- **Rato e teclado:** `Escape` fecha (`KB_AFTER_ESC_CLOSED=True`), `Space` abre (`KB_SPACE_OPENED=True`), setas `Down`/`Down`/`Up` movem o foco (`Gerir servidor → Copiar ligação local → Gerir servidor`), e invocar `Copiar ligação local` preencheu a área de transferência (`connect 192.168.1.214:27115`).
- **Estabilidade:** `crash.log` ausente (`CRASH_LOG_EXISTS=False`).

### 4.4 Captura real do menu corrigido

![Menu de três pontos corrigido no cartão Meu Servidor CS2](assets/menu-dashboard-corrigido.png)

## 5. Executável atualizado

Publicação autónoma (`win-x64`, `Release`, `PublishSingleFile=true`, `DebugType=none`, `DebugSymbols=false`, **`PDB_COUNT=0`**):

| Executável | Tamanho (bytes) | `FileVersion` | SHA-256 |
| --- | --- | --- | --- |
| `artifacts\CS2Servers-v2.2.4-win-x64\CS2Servers.Desktop.exe` | `143019939` | `2.2.4.0` | `f179db77c06f2188cf2e0c8d85797db53c2f4e972fa227271edc6552882bbeaf` |
| `artifacts\CS2Servers-v2.2.4-win-x64\CS2Servers.Worker.exe` | `77666998` | `2.2.4.0` | `d42c209c6885f95de53dab56308c738d44206c725e4f6e95a98cf12dcaead61a` |
| `artifacts\CS2Servers-v2.2.4-win-x64\CS2Servers.Updater.exe` | `75378375` | `2.2.4.0` | `af4f25ebbb45a98ece435b7633be985d26c7f872264068152d7cdbf3e0fd2857` |
