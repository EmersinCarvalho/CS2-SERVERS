# Arranque Automático Windows e Watchdog (`--watchdog`)

## 1. Mecanismo escolhido e descoberta no Windows 11

O objetivo da arquitetura é permitir arranque automático no início de sessão do utilizador **sem solicitar privilégios administrativos**:

- A primeira implementação utilizava `schtasks.exe /Create /SC ONLOGON /RL LIMITED`.
- Durante o **Cenário H em ambiente real Windows 11**, a chamada falhou com código `1` (`ERRO: Acesso negado`) ao ser executada por um utilizador padrão sem elevação administrativa.
- A implementação final em `WindowsAutostartManager` passou a utilizar **`reg.exe` sobre `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`** (nome de entrada `CS2ServersV2_Worker_Autostart`), que funciona integralmente sem privilégios administrativos sob `CurrentUser`, preserva o acesso DPAPI aos perfis e abre o Worker em modo supervisor:

```text
"<caminho>\CS2Servers.Worker.exe" --watchdog --data-dir "<diretorio_perfil>"
```

- A ação `SetAutostart` e os testes de laboratório comprovaram criação, consulta (`reg query`) e remoção limpa (`reg delete`) no registo real da sessão atual sem qualquer elevação.
- **Limite assumido e documentado**: não foi executado um reinício real completo do sistema operativo anfitrião; o acionamento pós-logon pelo shell do Windows apoia-se no mecanismo nativo `HKCU\...\Run` verificado no registo real.

## 2. Modo supervisor `--watchdog` (`WorkerWatchdogSupervisor`)

Ao iniciar com `--watchdog`, o processo supervisor lança o processo filho `CS2Servers.Worker.exe --data-dir "<diretorio_perfil>"` e monitoriza o seu código de saída utilizando `worker-recovery.json`:

- **Saída limpa (`0`)**: encerramento administrativo normal — repõe `ConsecutiveFailures = 0` e termina sem reiniciar.
- **Conflito de instância única (`2`)**: já existe outro Worker ativo para o mesmo perfil ou base física — termina de imediato sem entrar em ciclo de reinícios.
- **Queda inesperada (outros códigos)**:
  - Respeita `RecoverWorkerAfterFailure` (se `false`, regista e não reinicia).
  - Aplica janela deslizante (`WorkerFailureWindowMinutes`, padrão 30 min) e reinicia contadores caso o Worker tenha estado estável `>= 5` minutos (`HealthyResetThreshold`).
  - Aplica atraso progressivo (`2 s -> 5 s -> 15 s -> 30 s -> 60 s`).
  - Abre **circuit breaker** ao atingir `MaxWorkerRestartAttempts` (padrão 5), gravando estado e razão em `worker-recovery.json`.
