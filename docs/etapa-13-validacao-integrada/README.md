# Etapa 13 — Validação integrada com CS2 real

[Voltar ao índice de etapas](../README.md) · [Voltar ao projeto](../../README.md)

A fase de implementação funcional (Etapas 01–12) está concluída. A Etapa 13 executa a validação integrada progressiva do **CS2 Servers V2** contra o SteamCMD e `cs2.exe` reais em ambiente isolado de laboratório, com foco exclusivo em confirmação de funcionamento real, deteção de falhas, correções pontuais, estabilidade e prontidão para produção.

## Ambiente de laboratório permanente V2

Para evitar transferências repetidas dos ~70 GiB do CS2 ao longo das subetapas `13.1` a `13.8`, o ambiente de laboratório V2 permanece preservado entre validações:

- **Raiz da instalação CS2 V2:** `C:\Users\EmersonPc\AppData\Local\CS2Servers\V2\Laboratory`
- **SteamCMD:** `C:\Users\EmersonPc\AppData\Local\CS2Servers\V2\Laboratory\steamcmd\steamcmd.exe`
- **Base partilhada CS2 (`cs2-base`):** `C:\Users\EmersonPc\AppData\Local\CS2Servers\V2\Laboratory\cs2-base`
- **Perfis, rotações, automatizações e backups V2:** `C:\Users\EmersonPc\AppData\Local\CS2Servers\V2\` (`instances.json`, `rotations.json`, `automations.json`, `backup-*.json`, `installation-path.txt`)
- **Portas reservadas de laboratório V2:** `27115–27135` (UDP/TCP, isoladas da V1 em produção)
- **Separação da V1 (`C:\CS2Manager`):** a instalação de produção V1 permanece completamente intocada durante toda a Etapa 13 (`PrepareRoot()` recusa pastas sem `.cs2servers-v2`; serviços operam apenas sobre o perfil e diretório V2).
- **Espaço observado antes da Etapa 13.1:** `410,94 GiB` livres no volume `C:\`.

## Subetapas e critérios de aprovação

| Subetapa | Estado | Objetivo e critérios de aprovação | Documento |
| --- | --- | --- | --- |
| **13.1 — Instalação e integridade da base CS2** | Concluída (`13/12/2026`) | SteamCMD real (`steamcmd.exe`), transferência completa do AppID `730` (`build 27215354`, `66,98 GiB`, `00:14:13`), cancelamento/preservação/retoma, `cs2.exe` e `appmanifest_730.acf` (`StateFlags=4`, `appid=730`), segunda verificação sem redownload (`134,6 s`) e correção de fases/retoma em `Installation.cs` (`99` testes). | [13.1 — Instalação real](13.1-instalacao-real.md) |
| **13.2 — Ciclo de vida real de instâncias** | Concluída (`13/12/2026`) | `lab-01` (`:27115`, `de_mirage`) e `lab-02` (`:27125`, `de_dust2`) simultâneos com `cs2.exe` real, arranque/paragem RCON (`0,26–0,65 s`)/reinício, escolhas de fecho (`Sim`/`Não`/`Cancelar`), reconciliação em duas fases, falhas controladas, métricas de `60 s` e correções em ciclo de vida/RCON/mapa (`104` testes). | [13.2 — Ciclo de vida real](13.2-ciclo-de-vida-real.md) |
| **13.3 — Observação, registos e RCON real** | Concluída (`13/12/2026`; humano/cliente pendente) | Monitorização UI vs. Windows (`0,1 MiB`), causa do CPU no `lab-02`, logs reais/UTF-8/pausa/cópia, RCON real (`status`, `status_json`, `cvarlist`), ações rápidas (`exec` CFG, `changelevel`), bots (`kickid`), segurança `GetExtendedTcpTable` por PID, benchmarks `60 s`, soak `10 min` (`0` erros) e `109` testes aprovados. | [13.3 — Monitorização e RCON real](13.3-monitorizacao-rcon-real.md) |
| **13.4 — Mapas e Steam Workshop reais** | Concluída (`14/12/2026`) | Catálogo real (`22/42` VPKs), trocas oficiais independentes em `lab-01`/`lab-02`, Workshop real (`3070452391`, `3070321829`) com cancelamento/limpeza/retoma, arranque `+host_workshop_map`, coleção real `3855815096` (`3855807605`, `3673221784`), rotações automáticas reais em casual e competitivo, bloqueios de segurança/remoção, `800×600`/`1366×768`, benchmarks `60 s` e `8` correções (`112` testes). | [13.4 — Mapas e Workshop reais](13.4-mapas-workshop-real.md) |
| **13.5 — Frameworks e plugins reais** | Concluída (`16/12/2026`) | Metamod:Source `2.0.0.1494`, CounterStrikeSharp (`v1.0.380 -> v1.0.381`), CS2Fixes `v2.2.1` (carregado e removido em `2000952`), plugins ZIP (`LabStatusPlugin` `1.0.0 -> 1.1.0`) e GitHub (`abnerfs/cs2-rockthevote`), dual-instance partilhada, editor JSON/INI/CFG com efeito real pós-reinício, bloqueios/junções NTFS, benchmarks `60 s`, soak `5 min` e `5` correções (`113` testes). | [13.5 — Frameworks e plugins reais](13.5-frameworks-plugins-real.md) |
| **13.6 — Automatizações com `cs2.exe` real** | Concluída (`16/12/2026`; humano/delta pendente) | Cenários reais A–E (agendador/CRUD, `MissedIgnore`/`RunOnce`, RCON `say`/`css_lab_ping`/`exec`/`changelevel`/`workshop:3070452391`, `AutoRecovery` com backoff `5,4 s -> 10,3 s` e *circuit breaker*, `LiveBackup` + `UpdateCs2Base` coordenado, concorrência), UI `800×600`/`1366×768`, 5 ciclos, 7 benchmarks `60 s`, soak `10 min` (`-4,3 MiB` priv.) e `8` correções (`115` testes). | [13.6 — Automatizações reais](13.6-automatizacoes-real.md) |
| **13.7 — Backups e restauro com base CS2 real** | Concluída (`16/12/2026`; perfil Windows distinto pendente) | Correção de fila RCON/geração da `13.6` revalidada com `cs2.exe`, streaming até `4 GiB`, correção de retenção com protegidos, backups completo/individual/personalizado/live dual/agendado/cancelado (`69,6 MiB`, `524–531` ficheiros, exclusão dos `66,98 GiB` oficiais), restauros + arranque simultâneo de `cs2.exe` em `3` instâncias (`css_lab_ping`), DPAPI/portátil AES-256-GCM, segurança/rollback, UI `800×600`/`1366×768`, 5 ciclos e benchmarks `60 s` (`117` testes). | [13.7 — Backups e recuperação reais](13.7-backups-recuperacao-real.md) |
| **13.8 — Estabilidade prolongada e produção** | Concluída (`16/12/2026`; Aprovado com limitações documentadas) | Auditoria Core/Desktop, tratamento global `crash.log`, otimização `FlushLogNotifications` + `HttpClient` + `ArchiveSecurity.ExtractZipSafely` + sanitização inline, latência real `Dispatcher` `0,166–0,306 ms`, `7×20` ciclos sem `GC.Collect()`, `4` resoluções + equiv. DPI (`HClip=0`), baixos recursos (2 threads), soak `31 min` com `3` `cs2.exe` reais (`42/42` OK), robustez, publicação limpa sem `.pdb` (`140,58 MiB`) + SHA-256 (`122` testes). | [13.8 — Estabilidade e otimização](13.8-estabilidade-otimizacao.md) · [Relatório final](relatorio-final-validacao.md) |

## Consolidação das pendências reais das Etapas 05–12

1. **Etapa 05 (Base CS2):** transferência completa do AppID 730, cancelamento a meio da descarga real, retoma preservando dados e nova verificação sem redownload (`13.1`).
2. **Etapa 06 (Ciclo de vida):** geração/arranque/paragem/reinício reais de `cs2.exe`, 2 instâncias simultâneas em portas independentes, crash inesperado e reconciliação pós-reabertura (`13.2`).
3. **Etapa 07 (Observação e RCON):** leitura real de `stdout`/`stderr` e `logs\server.log` de `cs2.exe`, CPU/RAM reais do processo servidor, diagnóstico local/externo real (`13.3`).
4. **Etapa 08 (Gestão RCON):** execução de comandos RCON reais, `status_json`/`status` real de jogadores, mensagens, `changelevel`, `exec` e expulsão/banimento (`13.3`).
5. **Etapa 09 (Mapas e Workshop):** deteção dos `.vpk` oficiais reais de AppID 730, transferência via `workshop_download_item 730` em servidor real e rotação real (`13.4`).
6. **Etapa 10 (Extensões):** carregamento confirmado em runtime via `meta list` / `css_plugins list` em `cs2.exe` e edição de `.cfg`/`.json` reais (`13.5`).
7. **Etapa 11 (Automatizações):** recuperação após queda real de `cs2.exe`, RCON agendado, `LiveBackup` e fluxo coordenado `UpdateCs2Base` validados em `13.6`; adiamento com jogadores humanos ligados e nova build Valve pendentes.
8. **Etapa 12 (Backups):** confirmação em disco de exclusão da base CS2 real (~70 GiB), restauro integral/parcial e arranque de instâncias reais validados em `13.7`; portabilidade entre contas/PCs Windows distintos permanece pendente.
