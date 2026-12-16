# Relatório Final de Validação Integrada — CS2 Servers V2 (Etapa 13)

[Voltar ao índice da Etapa 13](README.md) · [Etapa 13.8 — Estabilidade e otimização](13.8-estabilidade-otimizacao.md) · [Limitações conhecidas](../limitacoes-conhecidas.md) · [Voltar ao projeto](../../README.md)

## 1. Veredito de prontidão para distribuição

**Veredito:** **Aprovado com limitações documentadas** como candidato a lançamento (Etapa 14 — Instalador e distribuição ainda não iniciada).

Justificação objetiva:
- Todas as funcionalidades das **Etapas 01–12** foram validadas em laboratório permanente V2 contra `steamcmd.exe` e `cs2.exe` reais (`build 27215354`), `Metamod:Source 2.0.0.1494`, `CounterStrikeSharp v1.0.381`, `CS2Fixes v2.2.1`, `LabStatusPlugin 1.1.0` e `4` mapas Steam Workshop, sem dependência nem alteração da instalação V1 (`C:\CS2Manager`, preservada a `2026-10-24 13:35:41`).
- A auditoria da Etapa 13.8 não deixou defeitos críticos, falhas de segurança nem fugas de memória por resolver: **`122/122` testes automatizados aprovados**, `0` erros/avisos Release, latência interna do `Dispatcher` abaixo de **`0,35 ms` méd**, CPU médio do gestor `0,14%` durante `31 minutos` com **3 servidores `cs2.exe` reais simultâneos** (`42/42` tarefas automáticas sem falhas nem duplicados), `0` segredos expostos e `0` artefactos `.pdb`/caminhos locais na distribuição autónoma (`140,58 MiB`).
- As pendências restantes (detalhadas em [Limitações conhecidas](../limitacoes-conhecidas.md)) correspondem a limitações arquiteturais documentadas ou cenários externos ao ambiente local (ligação de cliente/jogador humano, mudança real de `BuildId` na Valve, portabilidade entre contas/PCs Windows distintos e capturas PNG em desktop físico desbloqueado) — nenhuma é bloqueante para o lançamento com documentação clara.

---

## 2. Síntese das oito subetapas (`13.1`–`13.8`)

| Subetapa | Âmbito real validado | Testes após conclusão | Documento |
| --- | --- | ---: | --- |
| **13.1 — Base CS2 e SteamCMD** | Transferência real AppID `730` (`build 27215354`, `66,98 GiB`, `00:14:13`), cancelamento/preservação/retoma, `cs2.exe`, `appmanifest_730.acf` (`StateFlags=4`), verificação sem redownload (`134,6 s`) | `99` | [13.1](13.1-instalacao-real.md) |
| **13.2 — Ciclo de vida** | `lab-01` (`:27115`) e `lab-02` (`:27125`) reais simultâneos, arranque/paragem RCON/reinício, escolhas de fecho (`Sim`/`Não`/`Cancelar`), reconciliação em 2 fases, falhas e métricas `60 s` | `104` | [13.2](13.2-ciclo-de-vida-real.md) |
| **13.3 — Observação e RCON** | Coincidência UI vs Windows (`0,1 MiB`), causa de CPU em hibernação, logs UTF-8/pausa/cópia, `status`/`status_json`, bots (`kickid`), segurança `GetExtendedTcpTable`, soak `10 min` (`0` erros) | `109` | [13.3](13.3-monitorizacao-rcon-real.md) |
| **13.4 — Mapas e Workshop** | Catálogo real (`22/42` VPKs), trocas oficiais, downloads `3070452391`/`3070321829` com cancelamento/retoma, `+host_workshop_map`, coleção `3855815096`, rotações reais em casual/competitivo (`Going to intermission`) | `112` | [13.4](13.4-mapas-workshop-real.md) |
| **13.5 — Frameworks e plugins** | Metamod `2.0.0.1494`, CSS (`v1.0.380 → v1.0.381`), CS2Fixes `v2.2.1`, plugins ZIP (`LabStatusPlugin`) e GitHub (`abnerfs/cs2-rockthevote`), dual-instance partilhada, editor JSON/INI/CFG, junções NTFS, soak `5 min` | `113` | [13.5](13.5-frameworks-plugins-real.md) |
| **13.6 — Automatizações** | Agendador/CRUD, `MissedIgnore`/`RunOnce`, RCON `say`/`css_lab_ping`/`exec`/`changelevel`/Workshop, `AutoRecovery` com backoff e circuit breaker, `LiveBackup` + `UpdateCs2Base`, soak `10 min` | `115` | [13.6](13.6-automatizacoes-real.md) |
| **13.7 — Backups e recuperação** | Correção fila/geração RCON da `13.6`, streaming até `4 GiB`, retenção com protegidos, backups completo/individual/personalizado/live dual/agendado/cancelado (`69,6 MiB` excluindo `66,98 GiB` CS2), restauros + arranque de `3` `cs2.exe`, AES-256-GCM/DPAPI e segurança | `117` | [13.7](13.7-backups-recuperacao-real.md) |
| **13.8 — Estabilidade e otimização** | Auditoria Core/Desktop, tratamento global `crash.log`, otimização `FlushLogNotifications` + `HttpClient` + `ExtractZipSafely`, latência interna `0,166–0,306 ms`, `7×20` ciclos sem `GC.Collect`, `4` resoluções + equiv. DPI (`HClip=0`), baixos recursos (2 threads), soak `31 min` com `3` servidores (`42/42` OK), robustez, publicação limpa e hashes | **`122`** | [13.8](13.8-estabilidade-otimizacao.md) |

---

## 3. Evolução de métricas (linha de base → candidato final)

| Indicador | Etapa `13.6` (pré-13.8) | Baseline `13.8` (`30 s`) | Candidato final `13.8` (`60 s` / soak `31 min`) |
| --- | ---: | ---: | ---: |
| **CPU gestor em repouso** | `0,27%` | `0,17%` | **`0,22%`** *(c/ sonda 1 Hz)* / **`0,08%`** *(sem sonda, 13.7)* |
| **CPU gestor sob carga (`>= 2` servidores)** | `0,42%` (`2` srvs, `10 min`) | — | **`0,14%`** méd (`3` srvs, `31 min`) |
| **RAM privada do gestor** | `109,6–151,3 MiB` | `80,4 MiB` | **`37,62 MiB`** *(repouso)* / **`51,73–72,14 MiB`** *(3 srvs, `31 min`)* |
| **Latência real `Dispatcher`** | `0,1 ms` *(indireto)* | `0,1 ms` | **`0,306 ms`** *(repouso)* / **`0,166 ms`** *(`3` srvs, `31 min`)* |
| **Latência UIAutomation (`FindFirst`)** | `167,8–524,3 ms` | `19,6 ms` | `18,7 ms` *(identificado como overhead externo de UIA)* |
| **Suite automatizada** | `115/115` | `117/117` | **`122/122`** (`103` Core + `19` Desktop, `0` erros/avisos Release) |

---

## 4. Critérios de aprovação para distribuição (Etapa 14)

- Compilação Release com `0` erros e `0` avisos: **Aprovado**.
- Suíte de testes automatizados (`122/122` com `--blame-hang-timeout 15s`): **Aprovado**.
- Distribuição autónoma em [artifacts/CS2Servers-win-x64](../../artifacts/CS2Servers-win-x64/) sem `.pdb`, sem caminhos locais (`EmersonPc`), sem dados de laboratório e funcional fora do repositório (`C:\Windows\Temp`): **Aprovado**.
- Estabilidade prolongada (`31 min` com `3` servidores reais, `42/42` execuções automáticas, `0` duplicados, queda controlada recuperada em `11 s`, `0` fugas de memória ou processos órfãos): **Aprovado**.
- Instalação V1 em `C:\CS2Manager` e laboratório base V2 preservados: **Aprovado**.
- Limitações conhecidas e pendências documentadas com classificação explícita: **Aprovado** ([limitacoes-conhecidas.md](../limitacoes-conhecidas.md)).
