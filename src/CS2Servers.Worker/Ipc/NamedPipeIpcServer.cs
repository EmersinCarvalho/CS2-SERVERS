using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using CS2Servers.Contracts;
using CS2Servers.Core.Automation;
using CS2Servers.Core.Autonomous;
using CS2Servers.Core.Backups;
using CS2Servers.Core.Maps;
using CS2Servers.Core.Updates;

namespace CS2Servers.Worker.Ipc;

public sealed class NamedPipeIpcServer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private sealed class EventSubscriber : IAsyncDisposable
    {
        private readonly NamedPipeServerStream pipe;
        private readonly Channel<string> queue;
        private readonly Task writerTask;
        private int disposed;

        public EventSubscriber(Guid id, NamedPipeServerStream pipe, Action<Guid> onDisconnected)
        {
            Id = id;
            this.pipe = pipe;
            queue = Channel.CreateBounded<string>(new BoundedChannelOptions(256)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            writerTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (string payload in queue.Reader.ReadAllAsync().ConfigureAwait(false))
                    {
                        if (!pipe.IsConnected) break;
                        using var writeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await IpcProtocol.WriteFrameAsync(pipe, payload, writeCts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
                finally
                {
                    onDisconnected(id);
                }
            });
        }

        public Guid Id { get; }

        public void Enqueue(string serializedEvent)
        {
            if (Volatile.Read(ref disposed) == 0)
                queue.Writer.TryWrite(serializedEvent);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            queue.Writer.TryComplete();
            try { pipe.Dispose(); } catch { }
            try { await writerTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
    }

    private readonly WorkerRuntimeEngine engine;
    private readonly string commandPipeName;
    private readonly string eventPipeName;
    private readonly ConcurrentDictionary<Guid, EventSubscriber> subscribers = new();
    private readonly ConcurrentDictionary<Task, byte> activeHandlers = new();

    private CancellationTokenSource? runCts;
    private Task? commandAcceptTask;
    private Task? eventAcceptTask;
    private Timer? heartbeatTimer;
    private int started;
    private int disposed;

    public NamedPipeIpcServer(
        WorkerRuntimeEngine engine,
        string? commandPipeNameOverride = null,
        string? eventPipeNameOverride = null)
    {
        this.engine = engine;
        var (sid, _) = WorkerSingleInstanceGuard.ResolveCurrentWindowsIdentity();
        commandPipeName = commandPipeNameOverride
            ?? engine.LockMetadata?.CommandPipeName
            ?? IpcProtocol.BuildCommandPipeName(engine.ProfileDirectory, sid);
        eventPipeName = eventPipeNameOverride
            ?? engine.LockMetadata?.EventPipeName
            ?? IpcProtocol.BuildEventPipeName(engine.ProfileDirectory, sid);
    }

    public string CommandPipeName => commandPipeName;
    public string EventPipeName => eventPipeName;

    public static PipeSecurity BuildSecurePipeSecurity()
    {
        var security = new PipeSecurity();
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var userSid = identity.User ?? throw new InvalidOperationException("Identidade Windows atual indisponível.");
            security.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AnonymousSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        }
        return security;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Interlocked.Exchange(ref started, 1) != 0)
            return;

        runCts = new CancellationTokenSource();
        engine.SetIpcServerAttached(true);
        engine.EventEmitted += OnEngineEvent;
        commandAcceptTask = Task.Run(() => RunCommandAcceptLoopAsync(runCts.Token));
        eventAcceptTask = Task.Run(() => RunEventAcceptLoopAsync(runCts.Token));
        heartbeatTimer = new Timer(_ => BroadcastHeartbeat(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));

        engine.Logger.LogIpc("INFO", "IPC", $"Servidor Named Pipe ativo (CMD={commandPipeName}, EVT={eventPipeName}).");
    }

    private async Task RunCommandAcceptLoopAsync(CancellationToken token)
    {
        var pipeSecurity = BuildSecurePipeSecurity();
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateSecuredPipe(
                    commandPipeName,
                    PipeDirection.InOut,
                    65536,
                    65536,
                    pipeSecurity);

                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                var connected = server;
                server = null;

                var task = Task.Run(() => HandleCommandConnectionAsync(connected, token), token);
                activeHandlers[task] = 0;
                _ = task.ContinueWith(t => activeHandlers.TryRemove(t, out _), TaskScheduler.Default);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                engine.Logger.LogIpc("WARN", "AcceptCMD", ex.Message);
                try { await Task.Delay(250, token).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private async Task RunEventAcceptLoopAsync(CancellationToken token)
    {
        var pipeSecurity = BuildSecurePipeSecurity();
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateSecuredPipe(
                    eventPipeName,
                    PipeDirection.Out,
                    0,
                    65536,
                    pipeSecurity);

                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                var id = Guid.NewGuid();
                var subscriber = new EventSubscriber(id, server, RemoveSubscriber);
                server = null;

                subscribers[id] = subscriber;
                engine.UpdateSubscriberCount(subscribers.Count);
                subscriber.Enqueue(JsonSerializer.Serialize(new IpcEventEnvelope(
                    IpcProtocol.CurrentVersion,
                    IpcEventKind.Heartbeat,
                    null,
                    null,
                    DateTimeOffset.UtcNow), JsonOptions));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                engine.Logger.LogIpc("WARN", "AcceptEVT", ex.Message);
                try { await Task.Delay(250, token).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private static NamedPipeServerStream CreateSecuredPipe(
        string pipeName,
        PipeDirection direction,
        int inBufferSize,
        int outBufferSize,
        PipeSecurity pipeSecurity)
    {
        if (OperatingSystem.IsWindows())
        {
            return NamedPipeServerStreamAcl.Create(
                pipeName,
                direction,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize,
                outBufferSize,
                pipeSecurity);
        }

        return new NamedPipeServerStream(
            pipeName,
            direction,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
            inBufferSize,
            outBufferSize);
    }

    private async Task HandleCommandConnectionAsync(NamedPipeServerStream pipe, CancellationToken serverToken)
    {
        string correlationId = "unknown";
        await using (pipe)
        {
            try
            {
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                readCts.CancelAfter(IpcProtocol.DefaultRequestTimeoutMs);

                string? rawJson;
                try
                {
                    rawJson = await IpcProtocol.ReadFrameAsync(pipe, readCts.Token).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    engine.TrackRequestHandled(false);
                    engine.Logger.LogIpc("WARN", correlationId, $"Frame rejeitado: {ex.Message}");
                    await TryWriteErrorResponseAsync(pipe, correlationId, IpcErrorCode.PayloadTooLarge, ex.Message, serverToken).ConfigureAwait(false);
                    return;
                }

                if (string.IsNullOrWhiteSpace(rawJson))
                    return;

                IpcRequestEnvelope? request;
                try
                {
                    request = JsonSerializer.Deserialize<IpcRequestEnvelope>(rawJson, JsonOptions);
                }
                catch (JsonException)
                {
                    engine.TrackRequestHandled(false);
                    engine.Logger.LogIpc("WARN", correlationId, "Envelope IPC JSON inválido.");
                    await TryWriteErrorResponseAsync(pipe, correlationId, IpcErrorCode.InvalidRequest, "Envelope IPC inválido.", serverToken).ConfigureAwait(false);
                    return;
                }

                if (request is null || string.IsNullOrWhiteSpace(request.CorrelationId))
                {
                    engine.TrackRequestHandled(false);
                    await TryWriteErrorResponseAsync(pipe, correlationId, IpcErrorCode.InvalidRequest, "CorrelationId em falta.", serverToken).ConfigureAwait(false);
                    return;
                }

                correlationId = request.CorrelationId;

                if (request.ProtocolVersion != IpcProtocol.CurrentVersion)
                {
                    engine.TrackRequestHandled(false);
                    engine.Logger.LogIpc("WARN", correlationId, $"Versão IPC incompatível: {request.ProtocolVersion}");
                    await TryWriteErrorResponseAsync(
                        pipe,
                        correlationId,
                        IpcErrorCode.ProtocolMismatch,
                        $"Versão de protocolo IPC não suportada ({request.ProtocolVersion}; esperado {IpcProtocol.CurrentVersion}).",
                        serverToken).ConfigureAwait(false);
                    return;
                }

                if (!IpcCommands.IsAllowed(request.Command))
                {
                    engine.TrackRequestHandled(false);
                    engine.Logger.LogIpc("WARN", correlationId, $"Comando IPC não autorizado: '{request.Command}'");
                    await TryWriteErrorResponseAsync(
                        pipe,
                        correlationId,
                        IpcErrorCode.Unauthorized,
                        $"Comando IPC não permitido: '{request.Command}'.",
                        serverToken).ConfigureAwait(false);
                    return;
                }

                int timeoutMs = IsLongOperation(request.Command)
                    ? IpcProtocol.LongOperationTimeoutMs
                    : IpcProtocol.DefaultRequestTimeoutMs;
                using var execCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                execCts.CancelAfter(timeoutMs);

                var response = await ExecuteCommandAsync(request, execCts.Token).ConfigureAwait(false);
                engine.TrackRequestHandled(response.Succeeded);

                string respJson = JsonSerializer.Serialize(response, JsonOptions);
                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                writeCts.CancelAfter(IpcProtocol.DefaultRequestTimeoutMs);
                await IpcProtocol.WriteFrameAsync(pipe, respJson, writeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!serverToken.IsCancellationRequested)
            {
                engine.TrackRequestHandled(false);
                engine.Logger.LogIpc("WARN", correlationId, "Timeout no processamento do pedido IPC.");
                await TryWriteErrorResponseAsync(pipe, correlationId, IpcErrorCode.Timeout, "Tempo limite excedido no pedido IPC.", serverToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or EndOfStreamException)
            {
                engine.Logger.LogIpc("WARN", correlationId, $"Ligação IPC interrompida: {ex.Message}");
            }
        }
    }

    private async Task<IpcResponseEnvelope> ExecuteCommandAsync(IpcRequestEnvelope req, CancellationToken token)
    {
        try
        {
            string? payloadJson = await DispatchCommandAsync(req.Command, req.PayloadJson, token).ConfigureAwait(false);
            engine.Logger.LogIpc("INFO", req.CorrelationId, $"{req.Command} OK");
            return new IpcResponseEnvelope(
                IpcProtocol.CurrentVersion,
                req.CorrelationId,
                true,
                IpcErrorCode.None,
                null,
                payloadJson,
                DateTimeOffset.UtcNow);
        }
        catch (KeyNotFoundException ex)
        {
            return BuildErrorResponse(req.CorrelationId, IpcErrorCode.NotFound, ex.Message);
        }
        catch (FileNotFoundException ex)
        {
            return BuildErrorResponse(req.CorrelationId, IpcErrorCode.NotFound, ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            return BuildErrorResponse(req.CorrelationId, IpcErrorCode.Unauthorized, ex.Message);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return BuildErrorResponse(req.CorrelationId, IpcErrorCode.Timeout, "Operação IPC cancelada.");
        }
        catch (OperationCanceledException)
        {
            return BuildErrorResponse(req.CorrelationId, IpcErrorCode.Timeout, "Tempo limite excedido ao executar o pedido no Worker.");
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("manutenção", StringComparison.OrdinalIgnoreCase))
        {
            return BuildErrorResponse(req.CorrelationId, IpcErrorCode.MaintenanceBlocked, ex.Message);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return BuildErrorResponse(req.CorrelationId, IpcErrorCode.InvalidRequest, ex.Message);
        }
        catch (Exception ex)
        {
            return BuildErrorResponse(req.CorrelationId, IpcErrorCode.InternalError, ex.Message);
        }
    }

    private async Task<string?> DispatchCommandAsync(string command, string? payloadJson, CancellationToken token)
    {
        switch (command)
        {
            case IpcCommands.Ping:
            case IpcCommands.GetWorkerStatus:
                return Serialize(engine.GetWorkerStatus());

            case IpcCommands.GetOperationalSnapshot:
                return Serialize(await engine.BuildOperationalSnapshotAsync(token).ConfigureAwait(false));

            case IpcCommands.GetDiagnostics:
                return Serialize(engine.GetDiagnostics());

            case IpcCommands.ReloadProfiles:
                await engine.ReloadProfilesAsync(token).ConfigureAwait(false);
                return Serialize(await engine.BuildOperationalSnapshotAsync(token).ConfigureAwait(false));

            case IpcCommands.StartInstance:
            {
                var req = Deserialize<InstanceCommandRequest>(payloadJson);
                var snap = await engine.StartInstanceAsync(req.InstanceId, req.Reason, token).ConfigureAwait(false);
                var intentDoc = await engine.IntentStore.LoadAsync(token).ConfigureAwait(false);
                return Serialize(MapRuntimeDto(snap, intentDoc.Intents.GetValueOrDefault(req.InstanceId)));
            }

            case IpcCommands.StopInstance:
            {
                var req = Deserialize<InstanceCommandRequest>(payloadJson);
                var snap = await engine.StopInstanceAsync(req.InstanceId, req.Reason, token).ConfigureAwait(false);
                var intentDoc = await engine.IntentStore.LoadAsync(token).ConfigureAwait(false);
                return Serialize(MapRuntimeDto(snap, intentDoc.Intents.GetValueOrDefault(req.InstanceId)));
            }

            case IpcCommands.RestartInstance:
            {
                var req = Deserialize<InstanceCommandRequest>(payloadJson);
                var snap = await engine.RestartInstanceAsync(req.InstanceId, req.Reason, token).ConfigureAwait(false);
                var intentDoc = await engine.IntentStore.LoadAsync(token).ConfigureAwait(false);
                return Serialize(MapRuntimeDto(snap, intentDoc.Intents.GetValueOrDefault(req.InstanceId)));
            }

            case IpcCommands.GetInstanceLogs:
            {
                var req = Deserialize<InstanceCommandRequest>(payloadJson);
                return Serialize(await engine.GetInstanceLogsAsync(req.InstanceId, req.Reason).ConfigureAwait(false));
            }

            case IpcCommands.SendRcon:
            {
                var req = Deserialize<RconCommandRequest>(payloadJson);
                return Serialize(await engine.SendRconAsync(req.InstanceId, req.Command, token).ConfigureAwait(false));
            }

            case IpcCommands.GetConsoleHistory:
            {
                var req = Deserialize<InstanceCommandRequest>(payloadJson);
                return Serialize(engine.GetConsoleHistory(req.InstanceId, req.Reason));
            }

            case IpcCommands.QueryPlayers:
            {
                var req = Deserialize<InstanceCommandRequest>(payloadJson);
                return Serialize(await engine.QueryPlayersAsync(req.InstanceId, token).ConfigureAwait(false));
            }

            case IpcCommands.KickPlayer:
                return Serialize(await engine.KickPlayerAsync(Deserialize<KickPlayerRequest>(payloadJson), token).ConfigureAwait(false));

            case IpcCommands.BanPlayer:
                return Serialize(await engine.BanPlayerAsync(Deserialize<BanPlayerRequest>(payloadJson), token).ConfigureAwait(false));

            case IpcCommands.GetMaps:
            {
                var install = engine.GetActiveInstallation();
                var workshopLib = install is not null && engine.Workshop is not null
                    ? await engine.Workshop.LoadLibraryAsync(install.Root, token).ConfigureAwait(false)
                    : [];
                var maps = new MapCatalogService().ScanMaps(install, workshopLib);
                return Serialize(new GenericActionResponse(true, $"{maps.Count} mapa(s) encontrados.", Serialize(maps)));
            }

            case IpcCommands.ChangeMap:
            {
                var req = Deserialize<ChangeMapRequest>(payloadJson);
                var rconRes = await engine.ChangeMapAsync(req, token).ConfigureAwait(false);
                return Serialize(new GenericActionResponse(rconRes.Succeeded, rconRes.ErrorMessage ?? $"Mapa alterado para {req.MapIdOrWorkshop}.", Serialize(rconRes)));
            }

            case IpcCommands.WorkshopAction:
            {
                var req = Deserialize<GenericActionRequest>(payloadJson);
                var install = engine.GetActiveInstallation() ?? throw new InvalidOperationException("Base CS2 não configurada.");
                if (req.Action.Equals("Download", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    var progress = await engine.Workshop!.DownloadOrUpdateAsync(install, req.TargetId, null, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, progress.Message, Serialize(progress)));
                }
                return Serialize(new GenericActionResponse(true, "Workshop sincronizado."));
            }

            case IpcCommands.GetExtensions:
            {
                var install = engine.GetActiveInstallation();
                var fw = install is not null && engine.Frameworks is not null
                    ? await engine.Frameworks.InspectAsync(install, null, token).ConfigureAwait(false)
                    : [];
                var pl = install is not null && engine.Plugins is not null
                    ? await engine.Plugins.ScanPluginsAsync(install, fw, null, null, token).ConfigureAwait(false)
                    : [];
                return Serialize(new GenericActionResponse(true, $"{fw.Count} framework(s), {pl.Count} plugin(s).", Serialize(new { Frameworks = fw, Plugins = pl })));
            }

            case IpcCommands.ExtensionAction:
            {
                var req = Deserialize<GenericActionRequest>(payloadJson);
                var install = engine.GetActiveInstallation() ?? throw new InvalidOperationException("Base CS2 não configurada.");
                if (req.Action.Equals("CheckPluginUpdate", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    var fw = await engine.Frameworks!.InspectAsync(install, null, token).ConfigureAwait(false);
                    var scanned = await engine.Plugins!.ScanPluginsAsync(install, fw, null, null, token).ConfigureAwait(false);
                    var targetPlugin = scanned.FirstOrDefault(p => p.Id.Equals(req.TargetId, StringComparison.OrdinalIgnoreCase))
                        ?? throw new KeyNotFoundException($"Plugin '{req.TargetId}' não encontrado.");
                    var info = await engine.Plugins.CheckPluginUpdateAsync(install, targetPlugin, fw, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, $"Plugin {info.Name} verificado.", Serialize(info)));
                }
                return Serialize(new GenericActionResponse(true, "Estado das extensões verificado."));
            }

            case IpcCommands.GetAutomations:
            {
                var tasks = engine.Scheduler?.GetTasksSnapshot() ?? [];
                var history = engine.Scheduler?.GetHistorySnapshot() ?? [];
                var recovery = engine.AutoRecovery?.GetRuntimeStatesSnapshot() ?? [];
                return Serialize(new GenericActionResponse(true, $"{tasks.Count} tarefa(s).", Serialize(new { Tasks = tasks, History = history, Recovery = recovery })));
            }

            case IpcCommands.AutomationAction:
            {
                var req = Deserialize<GenericActionRequest>(payloadJson);
                if (req.Action.Equals("RunNow", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    var res = await engine.RunAutomationTaskNowAsync(req.TargetId, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, res.Message, Serialize(res)));
                }
                if (req.Action.Equals("Enable", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    var res = await engine.Scheduler!.SetTaskEnabledAsync(req.TargetId, true, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(res is not null, res is not null ? "Tarefa ativada." : "Tarefa não encontrada."));
                }
                if (req.Action.Equals("Disable", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    var res = await engine.Scheduler!.SetTaskEnabledAsync(req.TargetId, false, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(res is not null, res is not null ? "Tarefa desativada." : "Tarefa não encontrada."));
                }
                if (req.Action.Equals("Delete", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    bool deleted = await engine.Scheduler!.DeleteTaskAsync(req.TargetId, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(deleted, deleted ? "Tarefa removida." : "Tarefa não encontrada."));
                }
                if (req.Action.Equals("Upsert", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.PayloadJson))
                {
                    var def = Deserialize<AutomationTaskDefinition>(req.PayloadJson);
                    var saved = await engine.Scheduler!.UpsertTaskAsync(def, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, $"Tarefa '{saved.Name}' guardada.", Serialize(saved)));
                }
                throw new ArgumentException($"Ação de automatização desconhecida: '{req.Action}'.");
            }

            case IpcCommands.SaveRecoveryPolicy:
            {
                var policy = Deserialize<AutoRecoveryPolicy>(payloadJson);
                await engine.Scheduler!.SetRecoveryPolicyAsync(policy, token).ConfigureAwait(false);
                return Serialize(new GenericActionResponse(true, $"Política de recuperação guardada para '{policy.InstanceId}'."));
            }

            case IpcCommands.ResetCircuitBreaker:
            {
                var req = Deserialize<InstanceCommandRequest>(payloadJson);
                return Serialize(await engine.ResetCircuitBreakerAsync(req.InstanceId, token).ConfigureAwait(false));
            }

            case IpcCommands.GetBackups:
            {
                var list = await engine.Backups!.ListBackupsAsync(token).ConfigureAwait(false);
                return Serialize(new GenericActionResponse(true, $"{list.Count} backup(s).", Serialize(list)));
            }

            case IpcCommands.BackupAction:
            {
                var req = Deserialize<GenericActionRequest>(payloadJson);
                if (req.Action.Equals("Create", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.PayloadJson))
                {
                    var bReq = Deserialize<CreateBackupRequest>(req.PayloadJson);
                    var created = await engine.CreateBackupNowAsync(bReq, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, $"Backup '{created.Name}' criado.", Serialize(created)));
                }
                if (req.Action.Equals("Verify", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    var ver = await engine.Backups!.VerifyBackupAsync(req.TargetId, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(ver.State == BackupIntegrityState.Verified, ver.Summary, Serialize(ver)));
                }
                if (req.Action.Equals("Delete", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    bool deleted = await engine.Backups!.DeleteBackupAsync(req.TargetId, allowProtected: false, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(deleted, deleted ? "Backup eliminado." : "Não foi possível eliminar o backup."));
                }
                throw new ArgumentException($"Ação de backup desconhecida: '{req.Action}'.");
            }

            case IpcCommands.GetMaintenance:
                return Serialize(new GenericActionResponse(true, "Estado da manutenção obtido.", Serialize(engine.Maintenance!.GetSnapshot())));

            case IpcCommands.MaintenanceAction:
            {
                var req = Deserialize<GenericActionRequest>(payloadJson);
                if (req.Action.Equals("ProcessPending", StringComparison.OrdinalIgnoreCase))
                {
                    await engine.ProcessMaintenancePendingAsync(token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, "Fila de manutenção processada."));
                }
                if (req.Action.Equals("Retry", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    await engine.Maintenance!.RetryOperationAsync(req.TargetId, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, "Operação reencaminhada."));
                }
                if (req.Action.Equals("Cancel", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.TargetId))
                {
                    await engine.Maintenance!.CancelOperationAsync(req.TargetId, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, "Operação cancelada."));
                }
                throw new ArgumentException($"Ação de manutenção desconhecida: '{req.Action}'.");
            }

            case IpcCommands.GetUpdates:
                return Serialize(new GenericActionResponse(true, "Estado de atualizações obtido.", Serialize(await engine.GetUpdatesWithFreshSyncAsync(token).ConfigureAwait(false))));

            case IpcCommands.ComponentUpdateAction:
            {
                var req = Deserialize<GenericActionRequest>(payloadJson);
                if (req.Action.Equals("SyncFromDisk", StringComparison.OrdinalIgnoreCase))
                {
                    var sum = await engine.SyncUpdatesFromDiskAsync(token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, "Estados de atualizações sincronizados.", Serialize(sum)));
                }
                if (req.Action.Equals("CheckAll", StringComparison.OrdinalIgnoreCase))
                {
                    var sum = await engine.CheckAllUpdatesNowAsync(token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, "Atualizações verificadas.", Serialize(sum)));
                }
                if (req.Action.Equals("CheckComponent", StringComparison.OrdinalIgnoreCase) && Enum.TryParse<ManagedComponentKind>(req.TargetId, true, out var kind))
                {
                    var rec = await engine.CheckSingleUpdateNowAsync(kind, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, $"{kind} verificado.", Serialize(rec)));
                }
                if (req.Action.Equals("EnqueueComponent", StringComparison.OrdinalIgnoreCase) && Enum.TryParse<ManagedComponentKind>(req.TargetId, true, out var enqueueKind))
                {
                    await engine.EnqueueSingleUpdateNowAsync(enqueueKind, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, $"Atualização '{enqueueKind}' enfileirada na manutenção."));
                }
                if (req.Action.Equals("EnqueueGrouped", StringComparison.OrdinalIgnoreCase))
                {
                    int count = await engine.EnqueueGroupedUpdatesAsync(token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, $"{count} atualização(ões) agrupada(s) na manutenção."));
                }
                throw new ArgumentException($"Ação de atualização desconhecida: '{req.Action}'.");
            }

            case IpcCommands.SaveAutonomousSettings:
            {
                var s = Deserialize<AutonomousSettingsDto>(payloadJson);
                return Serialize(await engine.SaveAutonomousSettingsAsync(s, token).ConfigureAwait(false));
            }

            case IpcCommands.SetAutostart:
            {
                var req = Deserialize<GenericActionRequest>(payloadJson);
                bool enable = string.Equals(req.Action, "Enable", StringComparison.OrdinalIgnoreCase);
                return Serialize(await engine.SetAutostartAsync(enable, req.PayloadJson, req.TargetId, token).ConfigureAwait(false));
            }

            case IpcCommands.GetSelfUpdateStatus:
                return Serialize(engine.SelfUpdates!.GetStatusSnapshot());

            case IpcCommands.GetSystemHealth:
                return Serialize(engine.GetSystemHealth());

            case IpcCommands.GetNotifications:
            {
                var q = string.IsNullOrWhiteSpace(payloadJson)
                    ? new NotificationQueryRequest()
                    : Deserialize<NotificationQueryRequest>(payloadJson);
                return Serialize(engine.Notifications.Query(q));
            }

            case IpcCommands.NotificationAction:
            {
                var req = Deserialize<NotificationActionRequest>(payloadJson);
                if (req.Action.Equals("MarkRead", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.NotificationId))
                {
                    bool ok = await engine.Notifications.MarkReadAsync(req.NotificationId, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(ok, ok ? "Notificação marcada como lida." : "Notificação não encontrada ou já lida."));
                }
                if (req.Action.Equals("MarkAllRead", StringComparison.OrdinalIgnoreCase))
                {
                    int n = await engine.Notifications.MarkAllReadAsync(token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, $"{n} notificação(ões) marcada(s) como lida(s)."));
                }
                if (req.Action.Equals("Archive", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.NotificationId))
                {
                    bool ok = await engine.Notifications.ArchiveAsync(req.NotificationId, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(ok, ok ? "Notificação arquivada." : "Notificação não encontrada."));
                }
                if (req.Action.Equals("ResolveByKey", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(req.DeduplicationKey))
                {
                    bool ok = await engine.Notifications.ResolveByKeyAsync(req.DeduplicationKey, "Resolvido manualmente", token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(ok, ok ? "Alerta resolvido." : "Nenhum alerta ativo correspondente."));
                }
                if (req.Action.Equals("ClearResolved", StringComparison.OrdinalIgnoreCase))
                {
                    int removed = await engine.Notifications.ClearResolvedAsync(token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, $"{removed} notificação(ões) resolvida(s) limpa(s)."));
                }
                if (req.Action.Equals("SaveRetention", StringComparison.OrdinalIgnoreCase) && req.Retention is not null)
                {
                    var saved = await engine.Notifications.SaveRetentionSettingsAsync(req.Retention, token).ConfigureAwait(false);
                    return Serialize(new GenericActionResponse(true, "Retenção de notificações atualizada.", Serialize(saved)));
                }
                throw new ArgumentException($"Ação de notificação desconhecida: '{req.Action}'.");
            }

            case IpcCommands.QueryUnifiedHistory:
            {
                var q = string.IsNullOrWhiteSpace(payloadJson)
                    ? new UnifiedHistoryQueryRequest()
                    : Deserialize<UnifiedHistoryQueryRequest>(payloadJson);
                return Serialize(await engine.UnifiedHistory.QueryAsync(q, token).ConfigureAwait(false));
            }

            case IpcCommands.ExportUnifiedHistory:
            {
                var req = string.IsNullOrWhiteSpace(payloadJson)
                    ? new HistoryExportRequest("csv")
                    : Deserialize<HistoryExportRequest>(payloadJson);
                return Serialize(await engine.UnifiedHistory.ExportAsync(req, token).ConfigureAwait(false));
            }

            case IpcCommands.GetGovernanceSettings:
                return Serialize(engine.Governance!.GetCurrentSettings());

            case IpcCommands.SaveGovernanceSettings:
            {
                var gReq = Deserialize<GenericActionRequest>(payloadJson);
                var dto = Deserialize<GovernanceSettingsDto>(gReq.PayloadJson);
                string? plainWebhook = gReq.Action.Equals("SaveWithWebhook", StringComparison.OrdinalIgnoreCase)
                    ? gReq.TargetId
                    : null;
                return Serialize(await engine.Governance!.SaveSettingsAsync(dto, plainWebhook, token).ConfigureAwait(false));
            }

            case IpcCommands.PreviewAutonomousProfile:
            {
                var req = Deserialize<ApplyAutonomousProfileRequest>(payloadJson);
                return Serialize(await engine.Governance!.PreviewProfileAsync(req.TargetProfile, token).ConfigureAwait(false));
            }

            case IpcCommands.ApplyAutonomousProfile:
            {
                var req = Deserialize<ApplyAutonomousProfileRequest>(payloadJson);
                return Serialize(await engine.Governance!.ApplyProfileAsync(req, token).ConfigureAwait(false));
            }

            case IpcCommands.GetCentralDiagnostics:
                return Serialize(engine.GetCentralDiagnostics());

            case IpcCommands.TestExternalAlertChannel:
                return Serialize(await engine.TestExternalAlertChannelAsync(token).ConfigureAwait(false));

            case IpcCommands.GetSiteIntegrations:
                return Serialize(await engine.GetSiteIntegrationsAsync(token).ConfigureAwait(false));

            case IpcCommands.SaveSiteIntegration:
                return Serialize(await engine.SaveSiteIntegrationAsync(Deserialize<SaveSiteIntegrationRequest>(payloadJson), token).ConfigureAwait(false));

            case IpcCommands.DeleteSiteIntegration:
                return Serialize(await engine.DeleteSiteIntegrationAsync(Deserialize<SiteIntegrationActionRequest>(payloadJson).SiteId, token).ConfigureAwait(false));

            case IpcCommands.SetSiteIntegrationPaused:
            {
                var req = Deserialize<SiteIntegrationActionRequest>(payloadJson);
                return Serialize(await engine.SetSiteIntegrationPausedAsync(req.SiteId, req.Paused ?? false, token).ConfigureAwait(false));
            }

            case IpcCommands.TestSiteIntegration:
                return Serialize(await engine.TestSiteIntegrationAsync(Deserialize<SiteIntegrationActionRequest>(payloadJson).SiteId, token).ConfigureAwait(false));

            case IpcCommands.SyncSiteIntegrationNow:
                return Serialize(await engine.SyncSiteIntegrationNowAsync(Deserialize<SiteIntegrationActionRequest>(payloadJson).SiteId, token).ConfigureAwait(false));

            case IpcCommands.RecoverSiteIntegrationSync:
                return Serialize(await engine.RecoverSiteIntegrationSyncAsync(Deserialize<SiteIntegrationActionRequest>(payloadJson).SiteId, token).ConfigureAwait(false));

            case IpcCommands.SyncSiteInstanceNow:
            {
                var req = Deserialize<SiteIntegrationActionRequest>(payloadJson);
                return Serialize(await engine.SyncSiteInstanceNowAsync(req.SiteId, req.InstanceId ?? string.Empty, token).ConfigureAwait(false));
            }

            case IpcCommands.TestSiteInstance:
            {
                var req = Deserialize<SiteIntegrationActionRequest>(payloadJson);
                return Serialize(await engine.TestSiteInstanceAsync(req.SiteId, req.InstanceId ?? string.Empty, token).ConfigureAwait(false));
            }

            case IpcCommands.ValidateAndUpdateSiteCredential:
                return Serialize(await engine.ValidateAndUpdateSiteCredentialAsync(Deserialize<ValidateAndUpdateCredentialRequest>(payloadJson), token).ConfigureAwait(false));

            case IpcCommands.SetAutomationPause:
            {
                var req = Deserialize<AutomationPauseRequest>(payloadJson);
                return Serialize(await engine.SetAutomationPauseAsync(req.Paused, req.Reason, token).ConfigureAwait(false));
            }

            case IpcCommands.ConfirmPendingMaintenance:
            {
                var req = string.IsNullOrWhiteSpace(payloadJson)
                    ? new ConfirmPendingMaintenanceRequest()
                    : Deserialize<ConfirmPendingMaintenanceRequest>(payloadJson);
                return Serialize(await engine.ConfirmPendingMaintenanceAsync(req.OperationId, token).ConfigureAwait(false));
            }

            case IpcCommands.SelfUpdateAction:
            {
                var req = Deserialize<SelfUpdateActionRequest>(payloadJson);
                if (req.Action.Equals("CheckNow", StringComparison.OrdinalIgnoreCase))
                    return Serialize(await engine.SelfUpdates!.CheckNowAsync(token).ConfigureAwait(false));
                if (req.Action.Equals("SaveSettings", StringComparison.OrdinalIgnoreCase) && req.Settings is not null)
                    return Serialize(await engine.SelfUpdates!.SaveSettingsAsync(req.Settings, token).ConfigureAwait(false));
                if (req.Action.Equals("Download", StringComparison.OrdinalIgnoreCase))
                    return Serialize(await engine.SelfUpdates!.DownloadPreparedAsync(token).ConfigureAwait(false));
                if (req.Action.Equals("Cancel", StringComparison.OrdinalIgnoreCase))
                    return Serialize(await engine.SelfUpdates!.CancelPendingAsync(token).ConfigureAwait(false));
                if (req.Action.Equals("ClearQuarantine", StringComparison.OrdinalIgnoreCase))
                    return Serialize(await engine.SelfUpdates!.ClearQuarantineAsync(req.TargetVersion, token).ConfigureAwait(false));
                if (req.Action.Equals("ApplyNow", StringComparison.OrdinalIgnoreCase) ||
                    req.Action.Equals("Rollback", StringComparison.OrdinalIgnoreCase))
                {
                    var res = await engine.SelfUpdates!.RequestApplyOrRollbackAsync(req.Action, req.Reason, token).ConfigureAwait(false);
                    return Serialize(res);
                }
                throw new ArgumentException($"Ação de atualização do gestor desconhecida: '{req.Action}'.");
            }

            case IpcCommands.ShutdownWorker:
            {
                var req = string.IsNullOrWhiteSpace(payloadJson)
                    ? new ShutdownWorkerRequest(false, "Pedido IPC")
                    : Deserialize<ShutdownWorkerRequest>(payloadJson);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(120).ConfigureAwait(false);
                    engine.RequestShutdown(req.StopServers, req.Reason);
                });
                return Serialize(new GenericActionResponse(true, req.StopServers
                    ? "Encerramento do Worker e servidores iniciado."
                    : "Encerramento do Worker iniciado (servidores CS2 preservados)."));
            }

            default:
                throw new UnauthorizedAccessException($"Comando IPC não suportado: '{command}'.");
        }
    }

    private void OnEngineEvent(IpcEventEnvelope evt)
    {
        if (Volatile.Read(ref disposed) != 0 || subscribers.IsEmpty)
            return;

        string json = JsonSerializer.Serialize(evt, JsonOptions);
        foreach (var kv in subscribers)
            kv.Value.Enqueue(json);
    }

    private void BroadcastHeartbeat()
    {
        if (Volatile.Read(ref disposed) != 0 || subscribers.IsEmpty)
            return;

        string json = JsonSerializer.Serialize(new IpcEventEnvelope(
            IpcProtocol.CurrentVersion,
            IpcEventKind.Heartbeat,
            null,
            null,
            DateTimeOffset.UtcNow), JsonOptions);

        foreach (var kv in subscribers)
            kv.Value.Enqueue(json);
    }

    private void RemoveSubscriber(Guid id)
    {
        if (subscribers.TryRemove(id, out var sub))
        {
            engine.UpdateSubscriberCount(subscribers.Count);
            _ = sub.DisposeAsync();
        }
    }

    private static IpcResponseEnvelope BuildErrorResponse(string correlationId, IpcErrorCode code, string message) => new(
        IpcProtocol.CurrentVersion,
        correlationId,
        false,
        code,
        BackupCrypto.SanitizeLogOrHistoryForPortableExport(message),
        null,
        DateTimeOffset.UtcNow);

    private static async Task TryWriteErrorResponseAsync(
        NamedPipeServerStream pipe,
        string correlationId,
        IpcErrorCode code,
        string message,
        CancellationToken token)
    {
        try
        {
            var resp = BuildErrorResponse(correlationId, code, message);
            await IpcProtocol.WriteFrameAsync(pipe, JsonSerializer.Serialize(resp, JsonOptions), token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static bool IsLongOperation(string command) => command is
        IpcCommands.BackupAction or
        IpcCommands.MaintenanceAction or
        IpcCommands.WorkshopAction or
        IpcCommands.ComponentUpdateAction or
        IpcCommands.StartInstance or
        IpcCommands.StopInstance or
        IpcCommands.RestartInstance;

    private static InstanceRuntimeDto MapRuntimeDto(CS2Servers.Core.Operations.InstanceRuntimeSnapshot s, InstanceIntentRecord? intent) => new(
        s.InstanceId,
        s.State.ToString(),
        s.StatusLabel,
        s.Message,
        s.RunId?.ToString("N"),
        s.Generation,
        s.ProcessId,
        s.StartedAtUtc,
        s.ConfirmedPort,
        s.ConfirmedSlots,
        s.IsIdentityConfirmed,
        s.HasSlotMismatch,
        (intent?.Intent ?? ServerOperationalIntent.ManuallyStopped).ToString(),
        intent?.Reason ?? "");

    private static T Deserialize<T>(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
            throw new JsonException($"Payload JSON obrigatório para {typeof(T).Name}.");
        return JsonSerializer.Deserialize<T>(payloadJson, JsonOptions)
            ?? throw new JsonException($"Falha ao desserializar {typeof(T).Name}.");
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        engine.EventEmitted -= OnEngineEvent;
        engine.SetIpcServerAttached(false);
        if (heartbeatTimer is not null)
        {
            await heartbeatTimer.DisposeAsync().ConfigureAwait(false);
            heartbeatTimer = null;
        }

        if (runCts is not null)
        {
            await runCts.CancelAsync().ConfigureAwait(false);
            runCts.Dispose();
            runCts = null;
        }

        foreach (var kv in subscribers.ToArray())
            await kv.Value.DisposeAsync().ConfigureAwait(false);
        subscribers.Clear();
        engine.UpdateSubscriberCount(0);

        if (commandAcceptTask is not null)
        {
            try { await commandAcceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        if (eventAcceptTask is not null)
        {
            try { await eventAcceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        foreach (var t in activeHandlers.Keys.ToArray())
        {
            try { await t.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }

        engine.Logger.LogIpc("INFO", "IPC", "Servidor Named Pipe encerrado.");
    }
}
