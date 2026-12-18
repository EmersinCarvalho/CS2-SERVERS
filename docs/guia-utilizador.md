# Guia do Utilizador — CS2 Servers V2

[Voltar ao índice](README.md) · [Guia de Instalação](guia-instalacao.md) · [Guia de Atualização](guia-atualizacao.md) · [Limitações conhecidas](limitacoes-conhecidas.md)

---

## Fluxo diário de operação

- **Dashboard e Servidores:** utilize a barra lateral recolhível para aceder ao **Dashboard** (4 KPIs reais, cards panorâmicos, grelha/lista, filtros e ordenação) e à secção **Servidores**. Clique em **Gerir servidor** para abrir a página dedicada da instância, ou em **Novo servidor**/**Criar** para criar instâncias com proteção DPAPI (`CurrentUser`).
- **Base CS2:** abra **Base CS2** na barra lateral, selecione uma pasta vazia ou já marcada pela V2 (não aponte para a V1 em `C:\CS2Manager`) e clique em **Instalar / atualizar e verificar** para transferir o SteamCMD e a base dedicada (`AppID 730`). Pode navegar para outros módulos enquanto a transferência decorre e cancelar em segurança preservando os dados válidos.
- **Ciclo de vida:** use **Iniciar**, **Parar** e **Reiniciar**. Se encerrar o gestor com servidores ativos, pode escolher parar tudo (**Sim**), manter os servidores ativos (**Não**, reconciliáveis ao reabrir) ou **Cancelar**.
- **Visão geral, Consola RCON, Jogadores e Configurações:**
  - **Visão geral:** acompanha estado confirmado, PID, uptime, CPU, RAM, mapa atual, jogadores, logs com pesquisa/pausa/cópia, ligação local (`Copiar ligação local`) e diagnóstico externo separado.
  - **Consola:** envia comandos RCON assíncronos (navegação no histórico com setas Cima/Baixo), ações rápidas (`Mudar mapa`, `Reiniciar partida`, `Estado`, `Executar CFG`, `Say`) e pesquisa/cópia.
  - **Jogadores:** consulta lista via RCON e executa `Expulsar` ou `Banir` com confirmação.
- **Mapas e Workshop:** liste mapas oficiais/personalizados/Workshop da base partilhada, adicione itens ou coleções por ID/URL Steam Workshop, e configure rotações independentes por instância na aba **Rotação**.
- **Plugins e Extensões:** gira `Metamod:Source`, `CounterStrikeSharp` e `CS2Fixes` com verificação SHA-256 e rollback, importe plugins ZIP ou GitHub com todas as instâncias paradas, e edite ficheiros JSON/CFG/INI/TOML com backup automático `.bak`.
- **Automatizações:** crie tarefas por horário fixo ou intervalo (arranque/paragem/reinício, RCON, verificação/atualização segura CS2, limpeza de logs e backups) e configure a **Recuperação automática** pós-crash por instância. *(As tarefas executam apenas enquanto o gestor estiver aberto.)*
- **Backups e Recuperação:** crie backups completos, individuais ou personalizados (excluindo os ~67 GiB oficiais recuperáveis pelo SteamCMD), verifique integridade SHA-256, exporte cópias portáteis (`Sem credenciais` ou cifradas com `AES-256-GCM`) e restaure com pontos de recuperação automáticos.
- **Configurações e Sobre:** aceda a **Configurações** na barra lateral para alternar entre o Perfil V2, leitura de catálogo JSON (`Abrir catálogo`) ou modo de demonstração (`Usar demonstração`), abrir pastas de dados e consultar a versão instalada (`2.1.0`) e os avisos técnicos em **Sobre**.
