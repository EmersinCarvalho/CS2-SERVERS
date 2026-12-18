# 10 — Capturas Visuais Reais e Responsividade

[Voltar ao hub 16.7](../16.7-historico-alertas-configuracoes.md)

## Inventário de Capturas Reais (Sessão Gráfica Desbloqueada)

Todas as capturas foram obtidas sobre o processo preview `CS2Servers.Desktop.exe` ligado ao `CS2Servers.Worker.exe` em execução real com dois servidores CS2 ativos (`lab-01` e `lab-02`), em sessão Windows desbloqueada (`LogonUI = 0`, monitor primário `1920×1200`), validando variância real de píxeis em cada imagem:

| Ficheiro PNG | Resolução | Vistas / Estado Verificado | Tamanho | Estado Visual |
| --- | --- | --- | --- | --- |
| `800x600-dashboard.png` | `800×600` | Dashboard compacto (`Sidebar` colapsada + grelha KPI 2 colunas + banner saúde) | `37 364 B` | Não branca (`18` cores distintas amostradas) |
| `1024x768-dashboard.png` | `1024×768` | Dashboard médio (`Sidebar` visível, KPIs em 2 colunas, sem corte horizontal) | `56 967 B` | Não branca (`30` cores distintas) |
| `1366x768-dashboard.png` | `1366×768` | Dashboard portátil (`4` KPIs por linha, cartões `Laboratório 01`/`02`, painel direito) | `122 001 B` | Não branca (`47` cores distintas) |
| `1920x1080-dashboard.png` | `1920×1080` | Dashboard completo (`Último backup: 17/12 23:54 · lab167-configs`, badge `7` no sino) | `147 804 B` | Não branca (`28` cores distintas) |
| `1920x1080-notifications.png` | `1920×1080` | Sobreposição `Central de notificações` aberta com filtros e cartões | `186 241 B` | Não branca (`35` cores distintas) |
| `1920x1080-history.png` | `1920×1080` | `Histórico Unificado` com paginação (`Página 1 de 4 · 90 registo(s)`) e filtros | `138 139 B` | Não branca (`18` cores distintas) |
| `1920x1080-settings.png` | `1920×1080` | `Configurações` unificadas com barra das `11` secções, Autonomia 24/7 e Updater | `142 163 B` | Não branca (`20` cores distintas) |
| `1920x1080-diagnostics.png` | `1920×1080` | `11. Central de Diagnósticos (Sanitizada)` com relatório técnico do Worker | `121 609 B` | Não branca (`22` cores distintas) |

## Correções Visuais Aplicadas Durante a Inspeção

1. Substituído recurso inexistente `{StaticResource TextMuted}` por `{StaticResource TextTertiary}` em `MainWindow.xaml`, `SettingsGovernanceView.xaml` e `SettingsGovernanceView.xaml.cs` (eliminando `XamlParseException` em execução publicada).
2. Ajustado parsing de `BackupCatalogJson` em `PanelViewModel.cs` para aceitar diretamente o array JSON devolvido por `ListBackupsAsync` (atualizando o indicador `Último backup` corretamente).
3. Ajustado texto do botão `Central de manutenção` para `Manutenção` (com tooltip completo) no painel direito de `MainWindow.xaml`, evitando truncamento visual.
4. **Limitação explícita:** `2560×1440` não foi capturada porque o hardware de exibição disponível possui área máxima de `1920×1200`.
