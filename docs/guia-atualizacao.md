# Guia de Atualização — CS2 Servers V2

[Voltar ao índice](README.md) · [Guia de Instalação](guia-instalacao.md) · [Guia de Desinstalação](guia-desinstalacao.md)

---

## Como atualizar o gestor sem perder dados

1. **Antes de iniciar:**
   - Pare quaisquer transferências em curso no módulo **Base CS2** / **Workshop** / **Backups**.
   - Se desejar segurança adicional antes de uma atualização maior, crie um backup completo em **Backups e Recuperação** e marque-o como **Protegido**.
   - Feche o gestor **CS2 Servers V2** (o instalador deteta o processo em execução através do mutex `Local\CS2ServersV2_AppRunning` e pede o fecho antes de avançar).
2. **Para instalações via Assistente (`setup.exe`):**
   - Execute o novo `CS2Servers-v<versao>-win-x64-setup.exe` apontando para o mesmo diretório da instalação anterior.
   - O instalador substitui apenas os binários da aplicação (validado na atualização `2.0.0 → 2.1.0`); **perfis DPAPI, palavras-passe, `ui-preferences.json`, automatizações, backups, rotações, plugins, mapas e base CS2 em `%LOCALAPPDATA%\CS2Servers\V2` permanecem intactos**.
3. **Para a versão portátil (`portable.zip`):**
   - Com o gestor fechado, substitua os ficheiros da pasta extraída pelos ficheiros do novo ZIP.
   - Caso futuramente exista migração automática de esquema de dados no gestor, as cópias `.bak` e os pontos de recuperação protegem o estado anterior antes da escrita atómica.
