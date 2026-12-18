# 08 — Central de Diagnósticos Sanitizada

[Voltar ao hub 16.7](../16.7-historico-alertas-configuracoes.md)

## Recolha Real no Worker

[`CentralDiagnosticsService.cs`](../../../src/CS2Servers.Core/Diagnostics/CentralDiagnosticsService.cs) constrói `CentralDiagnosticsReportDto` sob pedido IPC (`GetCentralDiagnostics`):

- Versões reais de `Desktop`, `Worker` e `Updater` (`FileVersionInfo` do executável `CS2Servers.Updater.exe` quando presente) e versão de protocolo IPC (`v1`).
- Estado online, PID, uptime, CPU/RAM do Worker, estado do Watchdog e arranque por utilizador (`HKCU Run`).
- Diretório de dados, estado da base CS2 instalada (`Inspection`), espaço em disco real via `DriveInfo`, frameworks detetados via `FrameworkManagerService.InspectAsync` (`Metamod:Source 2.0.0.1494`, `CounterStrikeSharp v1.0.381`), filas de manutenção/atualizações e estado do canal oficial do gestor.
- Serviços internos do Worker (`WorkerServices`) e últimas falhas sanitizadas.

## Sanitização e Exportação na Interface

- Todo o texto em `SanitizedReportText` e `RecentFailures` passa por `SensitiveDataSanitizer.SanitizeText`, garantindo remoção de `CS2V2-DPAPI-1.*`, `rcon_password ...`, tokens GitHub, cabeçalhos `Bearer`, URLs Discord Webhook e chaves privadas PEM.
- Em [`DiagnosticsView.xaml`](../../../src/CS2Servers.Desktop/Views/DiagnosticsView.xaml) (Secção 11), o utilizador dispõe de `Atualizar diagnósticos`, `Copiar relatório sanitizado`, `Exportar (.txt)` e `Diagnósticos do catálogo`.
- Validado em laboratório real com `CS2Servers.Worker.exe` (`diagWorkerOnline = true`, `zeroSecretLeaks = true`).
