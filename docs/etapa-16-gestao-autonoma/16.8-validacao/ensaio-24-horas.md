# Ensaio Contínuo Prolongado — Fase 16.8D (`2h` obrigatórias; `12,35h` reais executadas)

[Voltar ao índice 16.8](README.md) · [Relatório 16.8](../16.8-validacao-final.md)

## Estado: Concluído e Aprovado (`12,35 horas` / `740,83 minutos` reais; meta atualizada para `2 horas`)

Por decisão do utilizador durante a execução contínua, o critério mínimo da Fase `16.8D` foi ajustado de **24 horas** para **2 horas reais**, aproveitando integralmente o ensaio contínuo válido que já se encontrava em curso sem reinício desnecessário. O ensaio atingiu **`12,35 horas` (`740,83 minutos`, `741` amostras válidas de `60 s`)**, superando em mais de **6×** a duração mínima exigida de `2 horas`. A execução prolongada de **24 horas contínuas** fica registada como **recomendação futura não bloqueante** para o lançamento da versão `2.2.0`.

- **Janela temporal observada:** `2026-12-18T01:20:16Z` → `2026-12-18T13:40:58Z` (encerramento gracioso IPC concluído às `13:41:52Z`).
- **Diretório de trabalho e telemetria:** `C:\Users\EmersonPc\.gemini\antigravity\brain\8af464c5-a8df-4725-bfe0-9c19913d5b0a\scratch\soak168d\` (`soak-metrics.csv`, `soak-checkpoint.json`, `soak-controller.log` e `soak-final-summary.json`).
- **Base partilhada:** `%LOCALAPPDATA%\CS2Servers\V2\Laboratory` (`V1` em `C:\CS2Manager` e perfil principal `%LOCALAPPDATA%\CS2Servers\V2\instances.json` preservados sem alterações).
- **Servidores reais:** `lab-01` (porta `27115`, `de_mirage`) e `lab-02` (porta `27125`, `de_dust2`) supervisionados por `CS2Servers.Worker.exe --watchdog`.
- **Metodologia de medição:** amostra a cada **`60` segundos** sem `GC.Collect`.

### Resumo comparativo (`2 horas` vs `12,35 horas` totais)

| Indicador observado | Janela de `2 horas` (`t <= 120m`) | Ensaio completo (`12,35h` / `740,83m`) |
| --- | --- | --- |
| Amostras de 60s válidas | `120` (`01:20:16Z` → `03:19:26Z`) | `741` (`01:20:16Z` → `13:40:58Z`) |
| RAM Privada do Worker (média / máx / fim) | `64,6 MB` / `86,1 MB` / `57,8 MB` | `92,3 MB` / `162,4 MB` / `44,0 MB` |
| Working Set do Worker (média / máx) | `111,8 MB` / `131,9 MB` | `142,2 MB` / `178,5 MB` |
| CPU média do Worker | `0,03%` | `0,11%` |
| Handles (média / máx) | `573` / `663` (estabilizado ~`636–640`) | `627` / `700` (sem crescimento linear) |
| Threads (média / máx) | `21,2` / `29` | `21,3` / `29` |
| Latência IPC RTT (média / máx) | `5,98 ms` / `27,40 ms` | `6,37 ms` / `36,10 ms` |
| Processos `cs2.exe` duplicados | **`0`** | **`0`** |
| Falhas não planeadas | **`0`** | **`0`** |
| Espaço em disco livre (`C:`) | `333,04 GiB` → `332,72 GiB` | `333,04 GiB` → `326,60 GiB` *(backups + logs lab)* |

### Eventos controlados e evidências autónomas verificadas

1. **Recuperação automática (`AutoRecovery`):** nos Ticks `10` e `720`, o processo `cs2.exe` da instância `lab-01` foi terminado de forma controlada (`PID 17772` → `24348`; `PID 3752` → `28016`); em ambos os casos o Worker detetou a saída inesperada e restaurou o servidor `Ready` sem afetar `lab-02`.
2. **Supervisão Watchdog:** nos Ticks `20` e `740`, o processo filho `CS2Servers.Worker.exe` foi terminado de forma controlada (`PID 9612` → `16124` em `2,2s`; posteriormente `PID 16124` → `32872`); o Watchdog (`PID 29268`) reiniciou o Worker e reconciliou as instâncias ativas sem arranques duplicados. *(Nota: o contador bruto `UnexpectedRestarts = 4` no controlador contabilizou estas `4` injeções controladas de falha; ocorreram `0` reinícios espontâneos.)*
3. **Preservação de paragem manual (`ManuallyStopped`):** durante o ciclo de UI às `13:21:36Z` (`t = 721 min`), a instância `lab-02` foi parada manualmente via interface Desktop; o Worker registou `Intent = ManuallyStopped` em `operational-intent.json` e o `AutoRecovery` **não** a reiniciou durante o resto do ensaio.
4. **Ciclos de abertura/fecho da UI Desktop:** **`7` aberturas e `7` fechos** (Ticks `3`, `120`, `240`, `360`, `480`, `600`, `720`) sem interromper servidores nem tarefas agendadas.
5. **Automatizações e backups reais executados (`96` registos em `automations.json`):** `48` comandos `Status RCON periódico`, `24` mensagens `Mensagem periódica RCON`, `12` trocas `Troca periódica de mapa`, **`6` backups ZIP periódicos** (~`68,2 MB` cada), `4` limpezas `Limpeza periódica logs` e `2` eventos `Recuperação automática`.
6. **Encerramento gracioso no fecho da validação:** o comando IPC `ShutdownWorker(stopServers: true)` encerrou ordenadamente o Worker (`PID 32872`), Watchdog (`PID 29268`) e `cs2.exe` (`PID 1528`), deixando **`0` processos `cs2.exe` residuais** e a instância `v2.0.0` (`PID 7628`) do utilizador intacta.

### Recomendação futura

- Executar oportunamente uma janela alargada contínua de **24 horas completas** sobre o pacote definitivo `v2.2.0` como acompanhamento pós-lançamento (não bloqueante para a publicação `v2.2.0`, já apoiada por `12,35h` reais sem fugas nem falhas espontâneas).
