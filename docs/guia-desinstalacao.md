# Guia de Desinstalação Segura — CS2 Servers V2

[Voltar ao índice](README.md) · [Guia de Instalação](guia-instalacao.md) · [Guia de Atualização](guia-atualizacao.md)

---

## Procedimento seguro pelas Definições do Windows

1. Feche o **CS2 Servers V2** e certifique-se de que não existem operações do SteamCMD ou backups em execução. *(Se o gestor estiver aberto, o desinstalador recusa prosseguir por segurança.)*
2. Aceda a **Definições do Windows → Aplicações → Aplicações instaladas → CS2 Servers V2 → Desinstalar** (ou use o atalho de desinstalação no Menu Iniciar).
3. **Preservação automática por omissão:** o desinstalador remove **apenas os ficheiros da aplicação**, os atalhos e a entrada no registo do utilizador (`HKCU`). Os seus dados permanecem preservados em:
   - `%LOCALAPPDATA%\CS2Servers\V2` (perfis `instances.json` DPAPI, `ui-preferences.json`, backups, automatizações, rotações e base CS2 caso instalada no caminho padrão).
4. **Remoção opcional explícita (modo interativo):** no final da desinstalação interativa, se existirem dados em `%LOCALAPPDATA%\CS2Servers\V2`, é apresentada uma pergunta opcional com resposta padrão **Não** e uma segunda confirmação irreversível antes de apagar essa pasta. Em desinstalações silenciosas nenhum dado de utilizador é apagado.
5. **Independência da V1:** a desinstalação da V2 **nunca** altera nem acede a `C:\CS2Manager` ou a processos CS2 externos.
6. **Versão portátil (ZIP):** basta apagar a pasta onde extraiu os ficheiros do ZIP; os seus dados permanecem guardados em `%LOCALAPPDATA%\CS2Servers\V2`.
