# Manifesto Versionado e Assinaturas Criptográficas (`16.6`)

[Voltar ao índice](README.md)

## Campos do manifesto (`SelfUpdateManifest`)

| Campo | Descrição | Validação aplicada |
| --- | --- | --- |
| `ProductId` | Identificador do produto (`"CS2ServersV2"`) | Obrigatório e exato |
| `ManifestSchemaVersion` | Versão do esquema do manifesto (`1`) | Intervalo suportado (`<= 1`) |
| `Version` | Versão SemVer (`Major.Minor.Patch[-prerelease]`) | Comparação SemVer sem downgrade |
| `Channel` | `Stable` ou `Preview` | `Stable` bloqueia pré-lançamentos |
| `PublishedAtUtc` | Data/hora de publicação UTC | Preservada na carga canónica |
| `Platform` / `Architecture` | `"win"` / `"x64"` | Verificação exata Windows x64 |
| `PackageUrl` | URL do pacote ZIP | Validação estrita de origem HTTPS autorizada |
| `PackageSizeBytes` | Tamanho esperado em bytes | Positivo (`<= 512 MiB`) e verificado ao descarregar |
| `Sha256` | Hash SHA-256 hexadecimal (64 carateres) | Conferido em streaming sobre o ficheiro `.zip.part` |
| `IpcProtocolVersion` | Versão de protocolo IPC exigida (`1`) | Não pode exceder `IpcProtocol.CurrentVersion` |
| `DataSchemaVersion` | Versão do esquema de dados (`1`) | Compatível com versão atual (`<= 1`) |
| `MinCompatibleVersion` | Versão mínima instalada para atualização direta | Verificada em SemVer contra versão atual |
| `RequiresServerStop` | Indica se servidores CS2 têm de ser parados | Se `false`, `cs2.exe` continuam ativos e são reconciliados |
| `IrreversibleDataMigration` | Marca migrações irreversíveis de perfil/dados | Bloqueia instalação automática não assistida |
| `ReleaseNotes` | Notas apresentadas na UI | Sanitizadas e apresentadas no card da atualização |
| `Signature` | Objeto `SelfUpdateSignatureInfo` (`Algorithm`, `KeyId`, `SignatureBase64`) | Obrigatória antes da validação do manifesto |

## Algoritmo e rotação de chaves

- **Algoritmo:** `ECDSA-P256-SHA256` (`ECCurve.NamedCurves.nistP256`, SPKI + `HashAlgorithmName.SHA256`).
- **Carga canónica:** `ManifestSignatureService.BuildCanonicalPayload` serializa em ordem determinística todos os campos críticos (`ProductId`, `ManifestSchemaVersion`, `Version`, `Channel`, `PublishedAtUtc` UTC ISO-8601 `"O"`, `Platform`, `Architecture`, `PackageUrl`, `PackageSizeBytes`, `Sha256` em minúsculas, `IpcProtocolVersion`, `DataSchemaVersion`, `MinCompatibleVersion`, `RequiresServerStop`, `IrreversibleDataMigration`, `ReleaseNotes`). Alterar qualquer campo ou aplicar replay/downgrade invalida imediatamente a assinatura.
- **Rotação de chaves (`TrustedPublicKeyEntry`):**
  - Estados suportados: `Active`, `Transition`, `Revoked`.
  - Janelas temporais opcionais: `NotBeforeUtc` e `ExpiresUtc`.
  - Qualquer chave `IsTestKey == true` é rejeitada quando `AllowTestKeys == false` (comportamento fixo em `TrustedPublicKeyRing.ProductionDefault()`).
- **Segurança de chaves privadas:** nenhuma chave privada é incluída no código-fonte, executáveis, repositório Git, artefactos publicados, ficheiros de configuração ou documentação; chaves efémeras de laboratório são geradas apenas em memória durante os ensaios e destruídas no encerramento.
