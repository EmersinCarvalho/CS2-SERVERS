# Etapa 14 — Instalador e distribuição (`v2.0.0`)

[Voltar ao índice de etapas](README.md) · [Notas da release `v2.0.0`](release/v2.0.0.md) · [Guia de instalação](guia-instalacao.md) · [Voltar ao projeto](../README.md)

**Estado:** Concluída em `16/12/2026` (**125/125 testes aprovados**, `0` erros/avisos Release, **Aprovado com limitações documentadas** como primeira versão pública `2.0.0`).

---

## 1. Identidade, versionamento e alterações no código

- **Identidade centralizada:** criado [Directory.Build.props](../Directory.Build.props) com `Version = 2.0.0`, `AssemblyVersion/FileVersion = 2.0.0.0`, `Product = CS2 Servers V2` e descrição em português, em conjunto com [AppMetadata.cs](../src/CS2Servers.Core/AppMetadata.cs) (consultado também por `BackupService.ManagerVersion`).
- **Isolamento de perfil configurável:** `AppMetadata.GetProfileDirectory()` lê `CS2SERVERS_V2_DATA_DIR` quando absoluto e livre de reparse points (para testes/perfis isolados) ou `%LOCALAPPDATA%\CS2Servers\V2`.
- **Área Sobre e Primeira execução:**
  - [AboutWindow.cs](../src/CS2Servers.Desktop/AboutWindow.cs) acessível pelo botão **Sobre** em [MainWindow.xaml](../src/CS2Servers.Desktop/MainWindow.xaml), apresentando versão, plataforma (`Windows x64`), pastas reais de instalação/dados, proteção DPAPI e aviso honesto de ausência de assinatura digital.
  - [FirstRunWindow.cs](../src/CS2Servers.Desktop/FirstRunWindow.cs) apresentado apenas quando o perfil está vazio e sem base verificada ([ProfileActions.cs](../src/CS2Servers.Desktop/ProfileActions.cs)), sem transferir o CS2 automaticamente sem autorização.
- **Mutex de execução:** [App.xaml.cs](../src/CS2Servers.Desktop/App.xaml.cs) regista `Local\CS2ServersV2_AppRunning` para impedir atualizações ou desinstalações com o gestor aberto sem recurso a terminação forçada.
- **Testes adicionados:** `3` testes unitários em [Stage14MetadataTests.cs](../tests/CS2Servers.Core.Tests/Stage14MetadataTests.cs) (`AppMetadata`, validação `CS2SERVERS_V2_DATA_DIR` e lógica de primeira execução).

---

## 2. Ferramenta, empacotamento e segurança da distribuição

- **Ferramenta escolhida:** **Inno Setup `6.7.3`** (`JRSoftware.InnoSetup`, instalado por utilizador em `%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe`).
- **Script do instalador:** [CS2ServersV2.iss](../installer/CS2ServersV2.iss) e [INSTALL-INFO.txt](../installer/INSTALL-INFO.txt):
  - `AppId={{9E5C7A1B-4D82-4F6E-B319-7A2F5C8E4D02}` exclusivo da V2.
  - `PrivilegesRequired=lowest` (instalação per-user em `%LOCALAPPDATA%\Programs\CS2 Servers V2`, sem solicitar UAC/admin).
  - `AppMutex=Local\CS2ServersV2_AppRunning`, `CloseApplications=no` e deteção de operação ativa em `operation.json`.
  - Bloqueio explícito contra instalação na pasta V1 (`C:\CS2Manager`) tanto no assistente gráfico como via `/DIR=`.
  - Desinstalação padrão remove apenas `{app}` preservando dados, DPAPI, backups e base CS2 em `%LOCALAPPDATA%\CS2Servers\V2` (remoção opcional exige dois passos de confirmação explícita em modo interativo, nunca pré-selecionada e desativada em modo silencioso).
- **Script reprodutível:** [build-release.ps1](../scripts/build-release.ps1) executa build Release, suíte completa de testes, publicação `win-x64` autónoma sem `.pdb`, validação anti-caminhos locais, compilação do setup Inno, criação do arquivo ZIP portátil e `SHA256SUMS.txt`.
- **Assinatura digital:** a distribuição **não possui certificado Authenticode** (documentado em [limitacoes-conhecidas.md](limitacoes-conhecidas.md) e `KNOWN-ISSUES.md`, sem qualquer tentativa de contornar o SmartScreen).

---

## 3. Resultados da validação isolada (cenários A–H)

Executado com diretório de perfil temporário via `CS2SERVERS_V2_DATA_DIR` e remoção de `.dotnet` do `PATH` (`task-3483`):

| Cenário | Resultado real observado |
| --- | --- |
| **Auditoria de artefactos e ZIP** | `401` ficheiros na pasta publicada e ZIP (`PDB=0`, `Cs2OrSteam=0`, `LabOrUser=0`, `EMERSON_IN_ARTIFACTS=0`); metadados PE `CS2 Servers V2` `2.0.0.0`. |
| **A — Cancelamento gráfico** | Janela do instalador aberta em português e cancelada com segurança; diretório destino não criado (`DirExists=False`). |
| **B — Proteção da V1 (`C:\CS2Manager`)** | Instalação `/DIR=C:\CS2Manager` recusada (`ExitCode=1`), zero ficheiros escritos e `LastWriteTime` V1 preservado (`2026-10-24 13:35:41`). |
| **C — Instalação limpa + atalhos** | Instalação em diretório personalizado com espaços concluída (`ExitCode=0`), atalho Menu Iniciar e Ambiente de Trabalho criados, chave HKCU `Uninstall` com `DisplayVersion=2.0.0`. |
| **D — Primeira execução, Sobre e DPAPI** | `FirstRunWindow` exibida na 1.ª abertura (`Bem-vindo ao CS2 Servers V2 (2.0.0)`), sem download automático; criação de instância com senha em `CS2V2-DPAPI-1`; `AboutWindow` exibindo `Versão 2.0.0`; 2.ª execução saltou o assistente preservando a instância (`Count='1'`). |
| **E — Bloqueio por Mutex** | Desinstalação com o gestor aberto recusada (`BlockedExit=1`), gestor e binários preservados intactos. |
| **F — Atualização (`2.0.0-rc1 → 2.0.0`)** | Instalador `2.0.0-rc1` atualizado para `2.0.0` (`UpgExit=0`, `DisplayVersion='2.0.0'`); hashes SHA-256 de `instances.json` (DPAPI) e backup de teste preservados 100% (`True`) e perfil lido após arranque. |
| **G — Desinstalação segura e Reinstalação** | Desinstalação removeu apenas binários/atalhos/registo (`AppRemoved=True`, `ShortcutsRemoved=True`) mantendo dados e backups (`UserDataPreserved=True`); reinstalação e limpeza final confirmadas (`FinalCleaned=True`). |
| **H — Versão portátil ZIP** | Extraída para caminho com espaços e acentos (`CS2 V2 Portátil (Teste #14)`), executada a partir de `C:\Windows\Temp`, `FirstRunWindow` e `AboutWindow` (`2.0.0`) operacionais (`ExitCode=0`). |
| **Validação visual em sessão gráfica** | Sessão Windows do anfitrião continuou bloqueada (`SetupVisualNonBlank=False`, `AppVisualNonBlank=False`), não tendo sido geradas capturas de ecrã em branco. |

---

## 4. Hashes SHA-256 e artefactos finais (`v2.0.0`)

Pasta da distribuição: [artifacts/releases/v2.0.0/](../artifacts/releases/v2.0.0/) (complementada pela publicação autónoma em [artifacts/CS2Servers-win-x64/](../artifacts/CS2Servers-win-x64/) com `401` ficheiros e `147 448 772 B` / `140,62 MiB`).

| Ficheiro | Tamanho (Bytes) | SHA-256 |
| --- | ---: | --- |
| `CS2Servers-v2.0.0-win-x64-setup.exe` | `46 767 904` | `9e7bbce42318439a1d72331f7411309ab87769d0b6ea361d91f94a3ae6211f3e` |
| `CS2Servers-v2.0.0-win-x64-portable.zip` | `63 506 512` | `5d10fa599a06d60fc39111ba0156ff6adbec8e4e0a7c4663a282706b1a82c32e` |
| `CS2Servers.Desktop.exe` | `162 816` | `d0cbef1cf028c26600edf1f774431a089950f07c82d5d78a46fe3ef9bc311972` |
| `SHA256SUMS.txt` · `RELEASE-NOTES.md` · `QUICKSTART.md` · `KNOWN-ISSUES.md` | `299` · `1 609` · `1 098` · `1 519` | Conferidos na pasta de release |

## 5. Procedimento para gerar futuras versões

1. Atualizar `<Version>` (e `AssemblyVersion`/`FileVersion`/`InformationalVersion`) em [Directory.Build.props](../Directory.Build.props) e atualizar [RELEASE-NOTES.md](../artifacts/releases/v2.0.0/RELEASE-NOTES.md) / `docs/release/`.
2. Executar a partir da raiz:
   `powershell -ExecutionPolicy Bypass -File scripts\build-release.ps1 -Version "<nova-versao>" -NumericVersion "<A.B.C.0>"`
3. Verificar `0` erros/avisos, `100%` dos testes aprovados, `SHA256SUMS.txt` e testar a atualização por cima da versão anterior num perfil isolado antes de distribuir.
