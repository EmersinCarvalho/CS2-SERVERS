# Controlos de Segurança do Atualizador (`16.6`)

[Voltar ao índice](README.md)

1. **Verificação criptográfica prévia:** nenhum download ou modificação de ficheiros ocorre antes da validação positiva da assinatura (`SignatureStatus.Valid`), compatibilidade SemVer, origem HTTPS autorizada e quarentena (`SelfUpdatePackagePreparer.PrepareAsync`).
2. **Isolamento de chaves de teste:**
   - `TrustedPublicKeyRing.ProductionDefault()` rejeita explicitamente qualquer `TrustedPublicKeyEntry` com `IsTestKey == true`.
   - Chaves de teste efémeras só são carregadas em ensaios via `--test-key-file` (contendo apenas SPKI pública) ou API interna de testes; chaves privadas nunca existem no código ou artefactos publicados.
3. **Integridade de transferência em streaming (`SelfUpdatePackagePreparer`):**
   - Verificação de espaço livre em disco nos volumes do perfil e da instalação antes de iniciar (`>= max(150 MiB, 3 × PackageSizeBytes)`).
   - Verificação de `ArchiveSecurity.EnsureNoReparsePoints` no perfil e na instalação alvo.
   - Bloqueio de redirecionamentos HTTP para anfitriões não autorizados após a resposta (`resp.RequestMessage.RequestUri`).
   - Escrita temporária em `package.zip.part` com contagem exata de bytes, limite máximo (`512 MiB`) e cálculo incremental de `SHA-256`; falha ou cancelamento remove o `.zip.part` sem deixar o estado ambíguo.
4. **Extração segura e validação estrutural do pacote:**
   - Reutilização direta de `ArchiveSecurity.ExtractZipSafely` (proteção contra Zip Slip, path traversal, links simbólicos e bombas de descompressão).
   - Exige a presença de `CS2Servers.Worker.exe` e `CS2Servers.Desktop.exe` válidos antes de avançar para substituição.
5. **Anti-downgrade e quarentena:**
   - Versões inferiores ou iguais à instalada são rejeitadas por `SelfUpdateManifestValidator` (reversão controlada ocorre apenas por `rollback` explícito do backup local).
   - Versões cuja aplicação/validação pós-arranque falhe são gravadas em `QuarantinedVersions` (`self-update-settings.json`) e bloqueadas em tentativas futuras até limpeza explícita pelo utilizador.
6. **Proteção de credenciais, IPC e logs:**
   - Credenciais DPAPI `CurrentUser` e backups protegidos continuam legíveis porque tanto o `Worker` como o `Updater` executam sob o mesmo utilizador Windows.
   - `SelfUpdateStateStore.Log` sanitiza tokens/palavras-passe antes de gravar `logs/updater.log`.
   - Reauditoria da Etapa 16.5 confirmou zero `+rcon_password` em `Win32_Process.CommandLine` dos `cs2.exe` e zero segredos nos logs.
