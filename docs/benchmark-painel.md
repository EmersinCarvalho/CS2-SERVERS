# Desempenho do painel com quatro instâncias

[Etapa 03](etapa-03-painel.md) · [Tempos em ms](benchmark/tempos.csv) · [Amostras de repouso](benchmark/repouso.csv)

## Resultados de 13/12/2026

| Indicador | Resultado | Meta provisória de `proposta-v2.md` |
| --- | --- | --- |
| Primeira lista utilizável a quente | 20 aberturas, mediana 737,53 ms, p95 781,99 ms, máximo 787,51 ms | p95 até 1 500 ms, cumprida neste PC |
| Primeira lista a frio | Pendente | Mediana até 3 s |
| Navegação por teclado até à atualização visual | 30 ações, mediana 15,57 ms, p95 28,07 ms, máximo 31,37 ms | Abaixo da referência de 100 ms para navegação normal. O clique físico ficou por medir |
| CPU do painel em repouso | Média normalizada de 0,264% | Até 1% sem servidores ativos, dentro da meta na amostra curta |
| Memória privada residente | Mediana 30,04 MiB, pico 44,58 MiB | Até 150 MiB, dentro da meta na amostra curta |

## Ambiente e método

Windows 11 Pro x64, compilação 26300, Intel Core i7-13620H com 10 núcleos físicos e 16 processadores lógicos, 16 GiB de RAM e SSD NVMe. Plano de energia Desempenho. Ecrã de 1920×1200 a 96 DPI, janela de 1120×700. Publicação Release autónoma win-x64, SDK 10.0.405, quatro instâncias fictícias, eventos simulados ativos e zero processos de servidor lançados pelo painel.

- **Arranque.** Uma execução de aquecimento excluída e 20 processos sucessivos com fecho normal. Cronómetro monotónico iniciado antes do lançamento. Capturas externas da janela com `PrintWindow` até as regiões dos quatro nomes e do mapa coincidirem com a referência. Confirmação posterior por UI Automation da contagem, seleção e resposta à seta para baixo em cada execução. A coluna de arranque do CSV termina na repetição 20.
- **Navegação.** Numa execução separada, enviei mensagens das setas para baixo e para cima à janela, alternando entre Alfa e Bravo com dois segundos de intervalo. Medi do envio até à primeira captura com seleção e mapa alterados. Confirmei o nome após cada ação. A captura inclui o custo de observação e não mede a apresentação física no monitor. O p95 usa o valor na posição arredondada para cima de 0,95 × N na série ordenada.
- **Repouso.** A série longa foi interrompida antes da recolha. Na repetição curta, aguardei 10 s e recolhi 30 amostras a intervalos de aproximadamente 1 s com a janela aberta. O processo consumiu 1,265625 s de CPU em 30,0078 s. Calculei a média por `100 × ΔCPU / (Δtempo × 16)`. Medi o conjunto de trabalho privado pelo campo `PrivateWorkingSetSize` de `GetProcessMemoryInfo` para o PID do painel.

## Limites e verificações pendentes

O PC disponível é mais potente do que o perfil de 2 núcleos físicos e 8 GiB de `desempenho.md`. Os resultados são locais. Faltam as cinco aberturas a frio após reinícios, a série de repouso com três minutos de estabilização e dez minutos de medição por repetição, o ensaio no perfil modesto, o clique até à pintura, outras escalas de DPI e o isolamento completo da rede. Não se reiniciou nem desligou da rede o computador partilhado.
