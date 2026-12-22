# Guia de Atualização — CS2 Servers V2

[Voltar ao índice](README.md) · [Guia de Instalação](guia-instalacao.md) · [Guia de Desinstalação](guia-desinstalacao.md)

---

## Como atualizar o gestor sem perder dados

1. **Antes de iniciar:**
   - Pare quaisquer transferências em curso no módulo **Base CS2** / **Workshop** / **Backups**.
   - Se desejar segurança adicional antes de uma atualização maior, crie um backup completo em **Backups e Recuperação** e marque-o como **Protegido**.
   - Feche o gestor **CS2 Servers V2** (o instalador deteta o processo em execução através do mutex `Local\CS2ServersV2_AppRunning` e pede o fecho antes de avançar).
2. **Para instalações via Assistente (`setup.exe`):**
   - Pare o Worker em **Configurações → Autonomia**. A ação de paragem do Worker permite manter os servidores em execução.
   - Execute o instalador 2.2.1 na mesma conta Windows e mantenha o diretório da instalação anterior. [Instalador](../artifacts/releases/v2.2.1/CS2Servers-v2.2.1-win-x64-setup.exe)
   - O instalador preserva os perfis DPAPI, configurações, automatizações, backups, históricos e a base CS2 e SteamCMD. [Ensaio de atualização 2.2.0 → 2.2.1](release/v2.2.1.md)
3. **Para pacotes portáteis de versões anteriores:**
   - Com o gestor fechado, substitua os ficheiros da pasta extraída pelos ficheiros do ZIP da versão pretendida.
   - Caso futuramente exista migração automática de esquema de dados no gestor, as cópias `.bak` e os pontos de recuperação protegem o estado anterior antes da escrita atómica.
