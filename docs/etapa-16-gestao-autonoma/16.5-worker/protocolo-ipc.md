# Protocolo IPC via Windows Named Pipes

## 1. Canais dedicados e determinísticos

O servidor `NamedPipeIpcServer` e o cliente `WorkerIpcClient` utilizam dois Named Pipes locais por perfil e utilizador (`IpcProtocol.ComputeScopeHash(profileDirectory, userSid)`):

- **Canal de comandos (`Request/Response`)**: `CS2ServersV2_CMD_<hash16>` (`PipeDirection.InOut`).
- **Canal de eventos (`Server -> Client`)**: `CS2ServersV2_EVT_<hash16>` (`PipeDirection.Out` no servidor, `PipeDirection.In` no cliente).

O cliente descobre automaticamente os nomes ativos através de `worker.lock` (`WorkerLockMetadata`) ou reconstrói os nomes determinísticos pelo perfil atual e `UserSid`.

## 2. Framing e envelopes

Cada mensagem usa prefixo binário de comprimento (`Int32` little-endian de 4 bytes) seguido de JSON UTF-8 (`IpcProtocol.WriteFrameAsync` / `ReadFrameAsync`):

- `ProtocolVersion`: `1` (`IpcProtocol.CurrentVersion`). Pedidos com versão diferente são rejeitados com `IpcErrorCode.ProtocolMismatch`.
- `MaxMessageBytes`: `4 MiB` (`4 * 1024 * 1024` bytes). Frames inválidos ou acima do limite são rejeitados com `IpcErrorCode.PayloadTooLarge` sem interromper o servidor.
- `CorrelationId`: obrigatório em cada pedido e validado na resposta pelo `WorkerIpcClient`.
- Timeouts: `15 000 ms` por defeito (`IpcProtocol.DefaultRequestTimeoutMs`) e `300 000 ms` (`LongOperationTimeoutMs`) para operações de arranque/paragem de servidores, backups, Workshop, manutenção e atualizações.

## 3. Comandos permitidos (`IpcCommands`)

Apenas comandos validados na allowlist `IpcCommands.IsAllowed` são aceites (pedidos desconhecidos recebem `IpcErrorCode.Unauthorized`):

- Estado e sessão: `Ping`, `GetOperationalSnapshot`, `GetWorkerStatus`, `GetDiagnostics`, `ReloadProfiles`, `SaveAutonomousSettings`, `SetAutostart`, `ShutdownWorker`.
- Instâncias e logs: `StartInstance`, `StopInstance`, `RestartInstance`, `GetInstanceLogs`.
- RCON e jogadores: `SendRcon`, `GetConsoleHistory`, `QueryPlayers`, `KickPlayer`, `BanPlayer`.
- Mapas, extensões, automatizações, manutenção, backups e atualizações: `GetMaps`, `ChangeMap`, `WorkshopAction`, `GetExtensions`, `ExtensionAction`, `GetAutomations`, `AutomationAction`, `SaveRecoveryPolicy`, `ResetCircuitBreaker`, `GetBackups`, `BackupAction`, `GetMaintenance`, `MaintenanceAction`, `GetUpdates`, `ComponentUpdateAction`.

## 4. Eventos em tempo real, heartbeat e reconexão

- O `NamedPipeIpcServer` envia eventos `IpcEventEnvelope` para todos os subscritores ligados através de uma fila limitada (`Channel<string>` com capacidade 256 e política `DropOldest`), impedindo que clientes lentos bloqueiem o motor do Worker.
- Eventos suportados: `SnapshotRefreshRequired`, `InstanceStateChanged`, `ObservationUpdated`, `LogBatchUpdated`, `ConsoleUpdated`, `MaintenanceUpdated`, `UpdatesChanged`, `AutomationsChanged`, `WorkerStatusChanged` e `Heartbeat` (a cada 15 s).
- Em caso de queda da ligação IPC, o `WorkerIpcClient` aplica reconexão automática com backoff exponencial (`1s -> 2s -> 5s -> 10s`), enquanto a interface limpa imediatamente métricas obsoletas (`PanelViewModel.ApplyWorkerDisconnected`) até obter novo `OperationalSnapshotDto` completo após `Reconnected`.
