# Canal Oficial de Distribuição e Políticas (`16.6`)

[Voltar ao índice](README.md)

## Canais e políticas suportadas

| Configuração | Valores suportados | Padrão inicial | Comportamento |
| --- | --- | --- | --- |
| **Canal (`UpdateChannel`)** | `Stable`, `Preview` | `Stable` | `Stable` rejeita sempre manifestos com pré-lançamento SemVer (`-alpha`, `-beta`, `-rc`, `-lab`, `-preview`). |
| **Política (`SelfUpdatePolicy`)** | `Manual`, `CheckAndNotify`, `Automatic` | `CheckAndNotify` | `Automatic` só pode ser ativada quando o canal oficial de produção está autenticado (`IsProductionChannelAuthenticated == true`). |
| **Intervalo de verificação** | `1`, `3`, `6`, `12`, `24` horas | `6` horas | Normalizado automaticamente; executado no tick único do agendador do Worker sem criar timers dedicados. |

## Canal oficial de produção e postura passiva

- O sistema **não presume** que existe atualmente um repositório público de distribuição nem publica releases externamente nesta etapa.
- `TrustedPublicKeyRing.ProductionDefault()` inicia com **zero chaves públicas embutidas** e `IsProductionChannelConfigured = false`.
- Enquanto não existir chave pública oficial aprovisionada offline e URL autorizado:
  - O estado de assinatura reportado é `SignatureStatus.ChannelNotConfigured`.
  - O `SelfUpdateCoordinatorService` mantém verificação passiva, não efetua pedidos a repositórios arbitrários e impede a seleção ou gravação de `SelfUpdatePolicy.Automatic` tanto em `SelfUpdateSettingsStore.SaveAsync` como na `ManagerUpdateView`.
- **Origens HTTPS autorizadas** em `SelfUpdateManifestValidator.IsAuthorizedPackageUrl`:
  - `https://github.com/...`
  - `https://objects.githubusercontent.com/...`
  - `https://github-releases.githubusercontent.com/...`
  - `https://release-assets.githubusercontent.com/...`
  - `http://127.0.0.1` / `http://localhost` **apenas** quando o flag explícito de laboratório `--allow-loopback` (`allowLoopbackTestChannel: true`) está ativo e combinado com `--test-key-file`.
