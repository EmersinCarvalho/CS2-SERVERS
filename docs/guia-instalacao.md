# Guia de Instalação — CS2 Servers V2

[Voltar ao índice](README.md) · [Guia do Utilizador](guia-utilizador.md) · [Funcionamento Autónomo](guia-funcionamento-autonomo.md) · [Guia de Atualização](guia-atualizacao.md) · [Guia de Desinstalação](guia-desinstalacao.md)

---

## 1. Requisitos do sistema

| Componente | Gestor CS2 Servers V2 | Servidores dedicados CS2 (por instância) |
| --- | --- | --- |
| **Sistema Operativo** | Windows 11 / Windows 10 x64 com sessão gráfica | Windows x64 (`cs2.exe`) |
| **Runtime** | Não necessita de instalar `.NET SDK` nem runtime à parte (publicação autónoma) | Incluído na transferência do AppID `730` |
| **CPU** | Testado com `2` threads lógicos (`0,05%–0,27%` em repouso; média `0,68%` com 3 `cs2.exe`) | Recomendado `>= 2` núcleos por servidor ativo |
| **RAM** | `~85–163 MiB` privados típicos (`~134–163 MiB` com 3 servidores ativos) | `~1,0–1,2 GiB` privados por instância `cs2.exe` |
| **Espaço em disco** | `~283 MiB` instalados e `~89,5 MiB` para o instalador 2.2.1 | Mínimo `80 GiB` livres para instalação inicial da base CS2 (`~67 GiB` finais) e `10 GiB` livres para atualizações |

---

## 2. Opção A — Instalação com o Assistente Windows (Recomendado)

1. Obtenha o instalador e confirme o hash SHA-256. [Instalador 2.2.1](../artifacts/releases/v2.2.1/CS2Servers-v2.2.1-win-x64-setup.exe) · [SHA256SUMS.txt](../artifacts/releases/v2.2.1/SHA256SUMS.txt)
2. **Aviso SmartScreen:** como o instalador não possui assinatura de código digital, o Windows SmartScreen pode apresentar um aviso na primeira execução — escolha **Mais informações → Executar mesmo assim** apenas se o SHA-256 corresponder.
3. A instalação corre **por utilizador sem privilégios de administrador** (`%LOCALAPPDATA%\Programs\CS2 Servers V2` por omissão) e instala conjuntamente **CS2Servers.Desktop.exe**, **CS2Servers.Worker.exe** e **CS2Servers.Updater.exe** (preservando sempre `C:\CS2Manager` da V1 e bloqueando a instalação ou remoção se `worker.lock` indicar Worker ativo).
4. Opcionalmente, selecione a criação do atalho no Ambiente de Trabalho; na desinstalação, o registo `HKCU\...\Run\CS2ServersV2_Worker_Autostart` é limpo automaticamente sem remover os dados do utilizador salvo confirmação dupla.

---

## 3. Pacotes portáteis de versões anteriores

1. Extraia integralmente `CS2Servers-v2.1.0-win-x64-portable.zip` para uma pasta local com permissões de escrita (incluindo caminhos com espaços).
2. Execute `CS2Servers.Desktop.exe`.
3. **Importante sobre dados na versão portátil:** embora dispense instalador, a aplicação guarda por omissão os perfis, credenciais DPAPI (`CurrentUser`), automatizações e backups em `%LOCALAPPDATA%\CS2Servers\V2`. Para migrar dados para outro computador ou conta Windows, utilize a exportação portátil no módulo **Backups e Recuperação**.

---

## 4. Primeira execução e configuração inicial

Na primeira abertura num perfil limpo, o assistente **Bem-vindo ao CS2 Servers V2**:
- Informa o espaço necessário (`~80 GiB` livres) e garante que **nada é descarregado automaticamente**.
- Permite escolher entre: **Configurar nova base CS2 e instalar SteamCMD**, **Selecionar uma instalação V2 existente**, **Criar a primeira instância**, **Explorar em modo de demonstração** ou continuar para o painel.
