# Segurança, Isolamento e Redação

## 1. Isolamento dos Named Pipes (Windows ACL)

Ambos os Named Pipes do Worker (`CMD` e `EVT`) são criados através de `NamedPipeServerStreamAcl.Create` com DACL explícita (`NamedPipeIpcServer.BuildSecurePipeSecurity()`):

- **Allow `FullControl`**: exclusivamente para `WindowsIdentity.GetCurrent().User` (`UserSid` da sessão atual).
- **Deny `FullControl`**: explícito para `WellKnownSidType.NetworkSid` (`AUTORIDADE NT\REDE`) e `WellKnownSidType.AnonymousSid` (`AUTORIDADE NT\LOGON ANÔNIMO`).
- **Sem regra `Allow` para `WorldSid` (`Everyone`)**: utilizadores locais distintos ficam implicitamente bloqueados.
- No lado cliente, `WorkerIpcClient` liga com `PipeOptions.CurrentUserOnly`, garantindo verificação mútua de titularidade do pipe.

Verificado em runtime real no **Cenário F** através da leitura da DACL real do pipe em execução (`GetAccessControl()`).

## 2. Proteção da palavra-passe RCON na linha de comandos do `cs2.exe`

Em `ServerConfigGenerator.BuildLaunchArguments`, foi removido o par `+rcon_password <pass>` dos argumentos de lançamento do processo `cs2.exe` (pendência de segurança identificada na Etapa 15.6):

- A palavra-passe RCON (protegida por DPAPI em `.rcon.protected`) é escrita exclusivamente de forma atómica em `servermaster-<id>.cfg` e carregada pelo servidor CS2 através de `+servercfgfile servermaster-<id>.cfg`.
- **Verificação real em laboratório (Cenário A)**: inspeção direta via `Win32_Process.CommandLine` confirmou `False` para presença de `rcon_password` em `lab-01` e `lab-02` e `True` para `+servercfgfile servermaster-lab-0x.cfg`, com execução RCON (`status`) operacional em ambos os servidores.

## 3. Proteções adicionais de protocolo e dados

- **Bloqueio de instância única (`WorkerSingleInstanceGuard`)**: impede dois Workers no mesmo perfil (`Local\CS2ServersV2_Worker_<hash>`) ou em perfis distintos apontando para o mesmo caminho físico canónico da base CS2 (`Local\CS2ServersV2_Base_<hash>`), devolvendo código de saída `2` (confirmado em laboratório real no Cenário A).
- **Validação de protocolo e allowlist**: versões diferentes de `IpcProtocol.CurrentVersion` (`1`) retornam `ProtocolMismatch`; comandos fora de `IpcCommands.IsAllowed` retornam `Unauthorized`; frames superiores a `4 MiB` são rejeitados com `PayloadTooLarge`.
- **Redação em logs**: `WorkerFileLogger` aplica `BackupCrypto.SanitizeLogOrHistoryForPortableExport(...)` em todas as linhas de `worker.log` e `ipc-diagnostics.log`, e `SendRcon` regista apenas o verbo do comando sem argumentos nem credenciais (confirmado por pesquisa direta nos ficheiros de log reais do Cenário F: `RCON secret leaked = False`).
