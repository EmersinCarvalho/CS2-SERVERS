# Identidade Windows, DPAPI e Limites de Sessão

## 1. Estratégia adotada: `CurrentUser`

Toda a proteção de credenciais existente no **CS2 Servers V2** utiliza Windows DPAPI com escopo `DataProtectionScope.CurrentUser` (`ProfileProtection.cs`):

- `instances.json` — encriptado com DPAPI `CurrentUser` (`CS2V2-DPAPI-1:...`).
- `instances\<id>\.rcon.protected` — palavra-passe RCON gerada por instância (32 bytes aleatórios em hexadecimal) encriptada com DPAPI `CurrentUser`.
- Registo de identidade em execução (`WorkerSingleInstanceGuard.ResolveCurrentWindowsIdentity()`): o Worker executa obrigatoriamente sob a **conta Windows do utilizador atual** (`WindowsIdentity.GetCurrent()`).

## 2. Motivo para não utilizar Serviço Windows `LocalSystem`

Um Serviço Windows tradicional sob `LocalSystem`, `NetworkService` ou `LocalService` corre numa identidade distinta da conta de utilizador:

- Não consegue desencriptar ficheiros DPAPI protegidos por `CurrentUser` (`instances.json` e `.rcon.protected`) sem exportação insegura ou alteração do modelo criptográfico.
- Perde acesso direto a variáveis de ambiente e caminhos sob `%LOCALAPPDATA%` do utilizador.

Ao executar o Worker e o arranque automático sob a sessão **CurrentUser** sem privilégios administrativos:

1. O Worker lê e grava exatamente os mesmos perfis protegidos que o Desktop (`CS2Servers.Desktop.exe`).
2. Não existem segredos duplicados em texto simples para comunicação entre serviços.
3. O acesso por IPC via Named Pipes restringe-se ao mesmo `UserSid`.

## 3. Limitação operacional explícita

Porque a identidade `CurrentUser` e a entrada de arranque automático em `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` dependem do logon do utilizador Windows:

- **O Worker só arranca automaticamente depois do início de sessão Windows desse utilizador** (não funciona antes de haver logon no sistema, ao contrário de um serviço `LocalSystem`).
- Após o logon, o Worker continua em execução em segundo plano mesmo com a janela WPF totalmente fechada.
- Nenhuma migração destrutiva ou exposição de credenciais dos perfis DPAPI existentes ocorre entre a versão anterior e a versão com Worker autónomo.
