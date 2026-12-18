# Módulo `16.6-updater` — Documentação Modular do Atualizador Seguro

[Voltar ao resumo da Etapa 16.6](../16.6-atualizador-seguro.md) · [Voltar à Etapa 16](../README.md)

| Ficheiro | Conteúdo |
| --- | --- |
| [arquitetura.md](arquitetura.md) | Separação de responsabilidades (`Core`, `Contracts`, `Worker`, `Updater`, `Desktop`), contratos IPC e UI `ManagerUpdateView` |
| [canal-distribuicao.md](canal-distribuicao.md) | Canais `Stable`/`Preview`, políticas `Manual`/`CheckAndNotify`/`Automatic`, restrição de canal oficial e estado de produção |
| [manifesto-assinaturas.md](manifesto-assinaturas.md) | Esquema dos 17 campos do manifesto, carga canónica e verificação **ECDSA P-256 + SHA-256** com rotação de chaves |
| [seguranca.md](seguranca.md) | Bloqueio de chaves de teste em produção, anti-Zip Slip/reparse points, `.zip.part`, quarentena e higienização de logs |
| [ciclo-atualizacao.md](ciclo-atualizacao.md) | Máquina de estados, comandos CLI do `CS2Servers.Updater` e mecanismo `--shadow-runner` para substituição sem locks |
| [watchdog-integracao.md](watchdog-integracao.md) | Coordenação com `MaintenanceOrchestratorService`, `SelfUpdateCoordinatorService` e `WatchdogSuspensionStore` |
| [rollback-recuperacao.md](rollback-recuperacao.md) | Snapshot `.updater/backup/`, validação pós-arranque, rollback automático, restauro seletivo e comando `recover` |
| [testes-desempenho.md](testes-desempenho.md) | Testes automatizados (`256/256`), ensaio real em laboratório com 2 `cs2.exe`, métricas medidas e limitações conhecidas |
