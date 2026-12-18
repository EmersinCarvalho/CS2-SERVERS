# Guia de Distribuição e Assinatura de Atualizações — CS2 Servers V2

[Voltar ao índice](README.md) · [Etapa 16.6 — Atualizador Seguro](etapa-16-gestao-autonoma/16.6-atualizador-seguro.md)

## Construção Reproduzível dos Pacotes

O script [`scripts/build-release.ps1`](../scripts/build-release.ps1) gera em ambiente Windows x64 limpo:

- Publicação autónoma `.NET 10` *single-file* para **CS2Servers.Desktop.exe**, **CS2Servers.Worker.exe** e **CS2Servers.Updater.exe** com `PathMap` ativado, `0` símbolos `.pdb` e verificação de ausência de caminhos locais do compilador.
- Instalador per-user sem administrador via Inno Setup 6 (`CS2ServersV2.iss`) com proteção contra sobrescrita da V1 (`C:\CS2Manager`), verificação de `worker.lock` e limpeza de `HKCU\...\Run\CS2ServersV2_Worker_Autostart` na desinstalação.
- Arquivo portátil `.zip` e manifesto `SHA256SUMS.txt`.

## Verificação Criptográfica no `CS2Servers.Updater`

- O atualizador independente executa fora da pasta alvo com `--shadow-runner`, suspende temporariamente o `Watchdog` via lease segura, valida o manifesto JSON (`SHA-256`, versão, arquitetura, versão mínima compatível) e verifica assinatura **ECDSA P-256**.
- Enquanto não existir chave pública de produção autenticada e configurada no canal oficial, as atualizações automáticas do gestor permanecem **bloqueadas** (`CheckAndNotify` / `Manual`) e nunca são incorporadas chaves privadas ou credenciais de teste nos binários distribuídos.
