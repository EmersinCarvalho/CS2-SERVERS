# Entrega Instalável — `v2.2.14` (Reconciliação Automática e Recuperação de Sincronização Dotrak)

[Voltar ao índice](README.md) · [Voltar ao projeto](../README.md) · [Integração com o Dotrak](integracao-dotrak.md)

## Resumo da versão

A versão **`2.2.14`** (`2.2.14.0`) corrige definitivamente a falha de sincronização `STALE_STATE` entre o **CS2 Servers V2** e o **Dotrak** após reinícios do Windows, falhas de energia ou perda de sequência local, mantendo proteção rigorosa contra mensagens antigas (anti-replay) e sem exigir edição manual de ficheiros JSON.

## Correções e melhorias incluídas

1. **Persistência atómica e resistente a falhas (`SiteIntegrationStore.cs`):**
   - Exclusão mútua inter-processo (`.lock`) durante leitura/escrita do estado de integração.
   - Escrita durável com `FileOptions.WriteThrough` + `Flush(flushToDisk: true)` e rotação segura de cópia `.bak`.
   - Recuperação automática a partir de `.bak` caso o ficheiro principal fique corrompido.
   - Proteção de piso monotónico em `LastSequence` (a sequência local nunca regride).
2. **Prevenção de Workers duplicados (`SiteIntegrationSyncService.cs`):**
   - Lock de posse `site-sync.owner.lock` por perfil para impedir que dois Workers da mesma instalação enviem heartbeats concorrentes.
3. **Reconciliação autenticada e recuperação automática (`GET /health` + `POST /sync`):**
   - Consumo do novo contrato retrocompatível do Dotrak (`max_accepted_sequence` e `servers` filtrados estritamente pela instalação autorizada).
   - Distinção explícita do motivo de `STALE_STATE`: `sequence`, `observed_at` ou `sequence_and_observed_at`.
   - Recuperação automática limitada a 1 nova tentativa exclusivamente quando `stale_reason == "sequence"`, reconciliando `LastSequence` com o valor aceite pelo servidor.
   - **Proteção anti-replay preservada:** quando o motivo é `observed_at` (relógio atrasado ou estado realmente antigo), o Worker **não** falsifica timestamps para forçar a substituição de um estado mais recente.
   - Consistência UTC através de `timeProvider.GetUtcNow()`.
4. **Melhorias visuais na página Integrações (`IntegrationsView.xaml` / `IntegrationsView.xaml.cs`):**
   - Apresentação de **Última sequência enviada**, **Última sequência aceite pelo site**, **Última confirmação real**, **Próximo heartbeat** e **Motivo detalhado da falha**.
   - Botão **Recuperar sincronização** ligado via IPC (`RecoverSiteIntegrationSync`) ao Worker/serviço local.

## Artefacto instalável

- **Versão:** `2.2.14` (`2.2.14.0`) com paridade verificada em `CS2Servers.Desktop.exe`, `CS2Servers.Worker.exe`, `CS2Servers.Updater.exe`, instalador Inno Setup e janela **Sobre**.
- **Instalador:** [CS2Servers-v2.2.14-win-x64-setup.exe](../artifacts/releases/v2.2.14/CS2Servers-v2.2.14-win-x64-setup.exe)
- **Tamanho:** `94 205 486` bytes (executável Desktop autónomo: `135 361 962` bytes)
- **SHA-256:** `264ae183b79fa77fa55856c99cee3d6a17d1710c09b2bcfb9e6e258abec15097` ([SHA256SUMS.txt](../artifacts/releases/v2.2.14/SHA256SUMS.txt))
- **Compatibilidade de atualização:**
  - Permite instalação sobre versões anteriores do CS2 Servers V2 na mesma pasta.
  - Preserva instâncias, configurações, integrações, tokens DPAPI, plugins, backups e histórico em `%LOCALAPPDATA%\CS2Servers\V2`.
  - Não interrompe processos `cs2.exe` ativos (`CloseApplications=no`).
  - Zero ficheiros `.pdb` e zero caminhos locais de desenvolvimento na publicação.

## Validação executada

- **Compilação `Release -warnaserror` (.NET 10):** `0` avisos, `0` erros.
- **Suíte completa de testes (`CS2Servers.sln`):** **`441/441` aprovados** (`0` falhas, `0` ignorados):
  - `CS2Servers.Core.Tests`: `257/257`
  - `CS2Servers.Desktop.Tests`: `144/144`
  - `CS2Servers.Worker.Tests`: `27/27`
  - `CS2Servers.Updater.Tests`: `13/13`
- **Backend Dotrak (commit `e0f5a39`):** `typecheck` OK, `290/292` testes aprovados (`0` falhas, `2` ignorados), `build` OK e isolamento multi-instalação validado em `/health` e `STALE_STATE`.

## Notas pós-instalação

Após atualizar para a `v2.2.14`, o Worker:
1. Reconcilia automaticamente a sequência com o Dotrak sem necessidade de editar ficheiros JSON manualmente.
2. Recupera automaticamente de reinícios ou falhas de energia que tenham causado regressão da sequência local.
3. Mantém a proteção contra mensagens antigas (`observed_at`).
4. Disponibiliza o botão **Recuperar sincronização** em **Integrações** para diagnóstico e recuperação assistida imediata.
