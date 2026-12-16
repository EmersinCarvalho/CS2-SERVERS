# Guia do Utilizador — CS2 Servers V2

[Voltar ao índice](README.md) · [Guia de Instalação](guia-instalacao.md) · [Guia de Atualização](guia-atualizacao.md) · [Limitações conhecidas](limitacoes-conhecidas.md)

---

## Fluxo diário de operação

- **Base CS2:** abra **Base CS2**, selecione uma pasta vazia ou já marcada pela V2 (não aponte para a V1 em `C:\CS2Manager`) e clique em **Instalar / atualizar e verificar** para transferir o SteamCMD e a base dedicada (`AppID 730`). Pode cancelar em segurança e retomar preservando os dados válidos.
- **Criar e gerir instâncias:** clique em **Criar** (ou **Importar cópia** a partir de um catálogo JSON), defina nome, mapa, modo, porta UDP/TCP exclusiva, lotação, tickrate e palavra-passe. As credenciais são cifradas no disco por Windows DPAPI (`CurrentUser`) e escritas de forma controlada no arranque.
- **Ciclo de vida:** use **Iniciar**, **Parar** e **Reiniciar**. Se encerrar o gestor com servidores ativos, pode escolher parar tudo (**Sim**), manter os servidores ativos (**Não**, reconciliáveis ao reabrir) ou **Cancelar**.
- **Visão geral, Consola RCON, Jogadores e Configurações:**
  - **Visão geral:** acompanha estado confirmado, PID, uptime, CPU, RAM, mapa atual, jogadores, logs com pesquisa/pausa/cópia, ligação local (`Copiar ligação local`) e diagnóstico externo separado.
  - **Consola:** envia comandos RCON assíncronos (navegação no histórico com setas Cima/Baixo), ações rápidas (`Mudar mapa`, `Reiniciar partida`, `Estado`, `Executar CFG`, `Say`) e pesquisa/cópia.
  - **Jogadores:** consulta lista via RCON e executa `Expulsar` ou `Banir` com confirmação.
- **Mapas e Workshop:** liste mapas oficiais/personalizados/Workshop da base partilhada, adicione itens ou coleções por ID/URL Steam Workshop, e configure rotações independentes por instância na aba **Rotação**.
- **Plugins e Extensões:** gira `Metamod:Source`, `CounterStrikeSharp` e `CS2Fixes` com verificação SHA-256 e rollback, importe plugins ZIP ou GitHub com todas as instâncias paradas, e edite ficheiros JSON/CFG/INI/TOML com backup automático `.bak`.
- **Automatizações:** crie tarefas por horário fixo ou intervalo (arranque/paragem/reinício, RCON, verificação/atualização segura CS2, limpeza de logs e backups) e configure a **Recuperação automática** pós-crash por instância. *(As tarefas executam apenas enquanto o gestor estiver aberto.)*
- **Backups e Recuperação:** crie backups completos, individuais ou personalizados (excluindo os ~67 GiB oficiais recuperáveis pelo SteamCMD), verifique integridade SHA-256, exporte cópias portáteis (`Sem credenciais` ou cifradas com `AES-256-GCM`) e restaure com pontos de recuperação automáticos.
- **Sobre:** consulte a versão instalada (`2.0.0`), os caminhos de aplicação/dados e notas técnicas através do botão **Sobre**.
