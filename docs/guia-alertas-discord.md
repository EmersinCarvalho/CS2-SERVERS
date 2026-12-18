# Guia de Alertas Discord — CS2 Servers V2

[Voltar ao índice](README.md) · [Central de Diagnósticos e Segurança](etapa-16-gestao-autonoma/16.7-integracao/07-alertas-externos-discord-dpapi.md)

## Configuração Segura do Webhook

1. No servidor Discord de destino, crie um Webhook HTTPS oficial (`https://discord.com/api/webhooks/...`).
2. Abra **Configurações → 8. Alertas** no CS2 Servers V2 (com o Worker ativo).
3. Cole o URL no campo de webhook, ative **Ativar alertas externos**, selecione os eventos desejados (*Críticos*, *Falhas CS2*, *Recuperações*, *Atualizações*, *Rollbacks*, *Falhas backup*) e ajuste o intervalo mínimo anti-spam (`5..3600` segundos).
4. Clique em **Guardar notificações** e depois em **Testar Discord**.

## Garantias de Segurança

- O URL do webhook é cifrado de imediato com Windows DPAPI (`CurrentUser`) antes da gravação em `governance-settings.json` e nunca regressa em texto simples à interface gráfica (`MaskedWebhookDisplay`).
- Destinos HTTP simples, endereços IP privados/loopback, parâmetros com `UserInfo` e domínios fora dos hosts oficiais Discord (`discord.com`, `discordapp.com`, `canary.discord.com`, `ptb.discord.com`) são rejeitados automaticamente.
- Antes do envio, todo o conteúdo passa por `SensitiveDataSanitizer` para remover palavras-passe RCON, blobs DPAPI ou tokens.
