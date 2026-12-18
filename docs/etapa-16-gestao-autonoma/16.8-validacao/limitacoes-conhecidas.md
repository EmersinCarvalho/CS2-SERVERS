# Limitações Conhecidas — Etapa 16.8 (`v2.2.0`)

[Voltar ao índice 16.8](README.md)

1. **Ensaio contínuo de 24 horas (recomendação futura não bloqueante):** a duração mínima da Fase `16.8D` foi ajustada para **2 horas reais**, tendo sido concluído e aprovado um ensaio contínuo real de **`12,35 horas` (`740,83` minutos, `741` amostras)** sem reinício nem falhas não planeadas. Recomenda-se uma execução contínua de **24 horas completas** em acompanhamento pós-lançamento.
2. **Resolução `2560×1440`:** não capturada por o monitor disponível ter resolução nativa máxima de `1920×1200`.
3. **Canal oficial de atualização do gestor:** sem infraestrutura pública ou chave privada de assinatura ECDSA P-256 em produção provisionada neste ambiente, a política automática do próprio gestor permanece bloqueada por segurança (`CheckAndNotify` / `Manual`).
4. **Webhook Discord em rede real:** a entrega, anti-SSRF, sanitização e rate-limit foram comprovados com `HttpMessageHandler` de teste (`Stage167DDiagnosticsAndExternalAlertsTests`), sem disparo para um servidor Discord real externo.
5. **Jogadores humanos reais em partida CS2:** validação in-game de mensagens e estado mantida com `cs2.exe` e comandos RCON reais em laboratório isolado sem ligação à rede pública nem exposição externa.
