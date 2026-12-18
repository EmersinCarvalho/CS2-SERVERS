# Auditoria de Segurança — 13 Pontos (Fase 16.8C)

[Voltar ao índice 16.8](README.md)

| # | Controlo Auditado | Estado | Evidência / Ficheiro |
| --- | --- | --- | --- |
| 1 | Proteção DPAPI `CurrentUser` em credenciais | **Conforme** | `ProfileProtection` (`instances.json`) e `GovernanceManagerService` (`governance-settings.json` webhook) |
| 2 | Ausência de palavras-passe na linha de comandos `cs2.exe` | **Conforme** | `ServerConfigGenerator.BuildLaunchArguments` nunca inclui `+rcon_password` nem `+sv_password` (`Stage168CSecurityAuditTests`) |
| 3 | Zero segredos em logs, backups portáteis, histórico e diagnósticos | **Conforme** | `SensitiveDataSanitizer` + `BackupCrypto.SanitizeLogOrHistoryForPortableExport`; zero fugas em CSV/JSON/diagnósticos |
| 4 | Segurança de Named Pipes e IPC | **Conforme** | `PipeOptions.CurrentUserOnly` + ACL SID `CurrentUser` em `NamedPipeIpcServer` |
| 5 | Validação estrita de comandos recebidos pelo Worker | **Conforme** | Allowlist `IpcCommands.IsAllowed`, `IpcProtocol.CurrentVersion` e teto `IpcProtocol.MaxMessageBytes` (`4 MiB`) |
| 6 | Segurança de arquivos ZIP e caminhos de extração | **Conforme** | `ArchiveSecurity.ExtractZipSafely` exige prefixo canónico dentro do destino |
| 7 | Proteção contra Zip Slip, symlinks e NTFS junctions | **Conforme** | `Stage168CSecurityAuditTests`: rejeita `../../evil.dll`, `C:\...`, entradas UNIX symlink `0xA000` e `EnsureNoReparsePoints` |
| 8 | Verificação de hashes SHA-256 e assinaturas | **Conforme** | `ArchiveSecurity.VerifySha256`, `BackupService` manifesto SHA-256, ECDSA P-256 em `CS2Servers.Updater` |
| 9 | Segurança do atualizador (`CS2Servers.Updater`) | **Conforme** | Execução isolada fora do processo com `--shadow-runner` e rollback transacional |
| 10 | Rejeição de versões adulteradas / não autenticadas | **Conforme** | Bloqueio estrito no Updater e `Stage166*` testes |
| 11 | Canal oficial protegido sem auto-atualização indevida | **Conforme** | `SelfUpdateSettingsStore` lança exceção ao tentar `Automatic` com `isProductionChannelAuthenticated = false` |
| 12 | Webhooks Discord DPAPI + anti-SSRF | **Conforme** | `DiscordWebhookAlertChannel.TryValidateWebhookUrl` aceita apenas HTTPS oficial Discord e recusa HTTP/IPs/`UserInfo` |
| 13 | Limites de memória, filas, logs e históricos | **Conforme** | Histórico limitado (`PageSize <= 200`), `AutomationStore.MaxHistoryEntries = 300`, `PDBCount = 0` e `0` chaves privadas em `src/` e na publicação |
