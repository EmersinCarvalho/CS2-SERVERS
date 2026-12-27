# Abertura da Janela, DPI Per-Monitor V2 e Multi-Monitor

[Voltar ao índice da documentação](README.md) · [Voltar ao projeto](../README.md)

## Objetivo

Aumentar a área útil e a nitidez no arranque do **CS2 Servers V2** (`CS2Servers.Desktop`) em monitores `1080p`, `1440p` e `4K` (escalas `100%`, `125%` e `150%`), preservando compatibilidade com resoluções menores (`1366×768` e `800×600`), o modo de renderização nativo por hardware WPF (sem `SoftwareOnly` em produção) e as entregas existentes (`artifacts/releases/v2.2.7/` intacta).

## Valores padrão e breakpoints escolhidos

| Constante / Regra | Valor | Comportamento |
| --- | --- | --- |
| `UiPreferences.DefaultWidth × DefaultHeight` | **`1480 × 900` DIP** | Substitui o antigo padrão `1280 × 760` (`LegacyDefaultWidth/Height`). |
| `UiPreferences.MaxAutoWidth × MaxAutoHeight` | **`1720 × 1020` DIP** | Limite superior automático em monitores `1440p` e `4K` para evitar janelas excessivamente largas antes de maximizar. |
| `UiPreferences.MinSupportedWidth × MinSupportedHeight` | **`800 × 600` DIP** | Mínimo de clamping (em `MainWindow.xaml`: `MinWidth="760" MinHeight="560"`). |
| `UiPreferences.CurrentLayoutVersion` | **`2`** | Migra automaticamente perfis antigos salvos no padrão `1280 × 760` (`LayoutVersion < 2`, não maximizados), preservando sidebar, painel direito, secção ativa e filtros do Dashboard. |
| `WorkArea` espaçosa (`W ≥ 1480 && H ≥ 860`) | **`86%` W × `88%` H** | Centrada no monitor ativo, limitada a `[1480×900, 1720×1020]` DIP (`IsMaximized = StartMaximized`). |
| `WorkArea` compacta/escalada (`W < 1480 \|\| H < 860`) | **`92%` W × `92%` H** | Tamanho de restauro centrado; abre **maximizada automaticamente** quando `W ≥ 1024` (`1366×768`, `1080p@125%`, `1080p@150%`) e em janela ajustada em `800×600`. |
| `DashboardKpiGrid.Columns` | `1` (`<440`), `2` (`<720`), **`4` (`≥720`)** | Reduzido o limiar de `860` para **`720`** para manter os 4 KPIs numa única linha em `1280`/`1366`/`1080p@125%/150%`. |
| `RightPanelColumn.Width` | **`296 DIP`** (`w ≥ 1440`) / `272 DIP` (`<1440`) | Mais respiro interno (`Margin="16"` vs `"14"`) no painel contextual direito em ecrãs amplos. |
| `TextOptions.TextFormattingMode` | `Display` (`<150%`) / **`Ideal` (`≥150%`)** | Ajustado dinamicamente em `OnDpiChanged` para maior nitidez em escalas fracionárias/altas. |

### Exemplos por resolução e escala

| Monitor / Escala | `WorkArea` efetiva (DIP) | Janela inicial (restauro) | Estado inicial |
| --- | :---: | :---: | :---: |
| `1080p` @ `100%` | `1920 × 1032` | `1651 × 908` (centrada) | Normal |
| `1080p` @ `125%` | `1536 × 816` | `1413 × 751` (centrada) | Maximizada |
| `1080p` @ `150%` | `1280 × 672` | `1178 × 618` (centrada) | Maximizada |
| `1440p` @ `100%` | `2560 × 1392` | `1720 × 1020` (centrada) | Normal |
| `4K` @ `150%` | `2560 × 1408` | `1720 × 1020` (centrada) | Normal |
| `4K` @ `200%` | `1920 × 1032` | `1651 × 908` (centrada) | Normal |
| Portátil `1366×768` @ `100%` | `1366 × 728` | `1257 × 670` (centrada) | Maximizada |
| `800×600` @ `100%` | `800 × 600` | `800 × 600` (centrada) | Normal |

## Ficheiros criados e modificados

- **Criado:** `src/CS2Servers.Desktop/app.manifest` — `PerMonitorV2, PerMonitor`, `true/pm`, `longPathAware`, `supportedOS` Windows 10/11 e `asInvoker`.
- **Criado:** `src/CS2Servers.Desktop/Navigation/WindowPlacementHelper.cs` — consulta multi-monitor em DIPs via Win32 (`EnumDisplayMonitors`, `GetMonitorInfoW`, `GetCursorPos`, `MonitorFromPoint`, `MonitorFromWindow`, `GetDpiForMonitor`) com fallback seguro para `SystemParameters.WorkArea`.
- **Criado:** `tests/CS2Servers.Desktop.Tests/WindowStartupAndDpiTests.cs` — `13` novos testes (matriz de resoluções, migração `1280×760`, multi-monitor/desligamento de monitor, `StartMaximized`, validação do `app.manifest` e teste STA do `MainWindow`).
- **Modificados:**
  - `src/CS2Servers.Desktop/CS2Servers.Desktop.csproj` — `<ApplicationManifest>app.manifest</ApplicationManifest>`.
  - `src/CS2Servers.Desktop/Navigation/UiShellModels.cs` — novos valores padrão, campos opcionais retrocompatíveis (`Left`, `Top`, `StartMaximized`, `LayoutVersion`), `ComputeAdaptiveDefault`, `ResolveStartupPlacement` e clamping de posição em `ClampToBounds`.
  - `src/CS2Servers.Desktop/MainWindow.xaml` — `Width="1480" Height="900"`, `SnapsToDevicePixels="True"`, `x:Name="RightContextStack"` e opção **Abrir janela maximizada ao iniciar** em **Configurações → Interface**.
  - `src/CS2Servers.Desktop/MainWindow.xaml.cs` — aplicação do placement multi-monitor no construtor, `OnDpiChanged`, persistência de `Left`/`Top`/`StartMaximized`/`LayoutVersion` em `SaveUiPreferences`, reposição adaptativa em `ResetUiLayout` e ajustes em `ArrangePanel`.
  - `tests/CS2Servers.Desktop.Tests/Stage15ShellTests.cs` — asserção ajustada para clamping de `DefaultWidth (1480)` em `1366×728` (`1366`).

## Comportamento multi-monitor e persistência segura

- Em `ResolveStartupPlacement`, se o retângulo salvo (`Left`, `Top`, `Width`, `Height`) intersectar pelo menos **25%** da `WorkArea` de um monitor atualmente ligado (incluindo monitores à esquerda com coordenadas negativas), a janela reabre nesse monitor com clamping completo.
- Se o monitor anterior foi desligado ou a posição ficar fora do ecrã, a janela é recentrada com clamping no monitor ativo (onde está o cursor).
- Perfis antigos gravados com o padrão `1280 × 760` (`LayoutVersion = 0`, não maximizados) são promovidos automaticamente para o tamanho adaptativo na primeira abertura.
- Em **Configurações → Interface**, o utilizador pode ativar ou desativar **Abrir janela maximizada ao iniciar** (`SettingsStartMaximizedChk`) ou usar **Repor layout predefinido**.

## Validação executada

- `dotnet build CS2Servers.sln -c Release -warnaserror`: **`0` avisos, `0` erros**.
- **`362/362` testes aprovados**, `0` falhas, `0` ignorados:
  - `CS2Servers.Core.Tests`: **`204/204`** (`19 s`)
  - `CS2Servers.Desktop.Tests`: **`119/119`** (`2 s`, incluindo `WindowStartupAndDpiTests`)
  - `CS2Servers.Worker.Tests`: **`26/26`** (`8 s`)
  - `CS2Servers.Updater.Tests`: **`13/13`** (`3 s`)

## Como testar em `1080p`, `1440p` e `4K`

1. Compile em Release sem tocar nos dados de produção usando um perfil isolado:
   ```powershell
   $env:CS2SERVERS_V2_DATA_DIR = Join-Path $env:TEMP 'cs2v2-dpi-check'
   dotnet run --project src\CS2Servers.Desktop\CS2Servers.Desktop.csproj -c Release
   ```
2. **1080p (`1920×1080`):**
   - A `100%`, confirmar janela centrada `~1651×908`, **4 KPIs numa única linha**, painel direito `296 DIP` com bom respiro e cartão do servidor inteiro acima da dobra.
   - A `125%` e `150%`, confirmar abertura **maximizada**, texto nítido (`PerMonitorV2`, `Ideal` a `≥150%`) e ausência de cortes.
3. **1440p (`2560×1440`) e 4K (`3840×2160`):**
   - A `100%` (`1440p`) e `150%` (`4K`), confirmar janela centrada `1720×1020`, `296 DIP` no painel direito e redimensionamento/maximização suaves.
   - Arrastar a janela entre dois monitores com escalas diferentes (ex.: `100%` ↔ `150%`), confirmar transição nítida sem desfoque e reabertura no mesmo monitor.
4. **Regressão de posição fora do ecrã:** fechar a app, editar `Left`/`Top` em `$env:CS2SERVERS_V2_DATA_DIR\ui-preferences.json` para `5000`, reabrir e confirmar que a janela regressa centrada ao monitor ativo.
5. **Restauro:** em **Configurações → Interface**, alternar **Abrir janela maximizada ao iniciar** e testar **Repor layout predefinido**.
