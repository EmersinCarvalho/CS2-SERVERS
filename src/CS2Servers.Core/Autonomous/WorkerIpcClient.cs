using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using CS2Servers.Contracts;

namespace CS2Servers.Core.Autonomous;

public sealed class WorkerIpcClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly int[] ReconnectDelaysMs = [1000, 2000, 5000, 10000];

    private readonly string profileDirectory;
    private readonly string? commandPipeOverride;
    private readonly string? eventPipeOverride;

    private CancellationTokenSource? eventCts;
    private Task? eventLoopTask;
    private int disposed;

    public WorkerIpcClient(
        string? profileDirectoryOverride = null,
        string? commandPipeOverride = null,
        string? eventPipeOverride = null)
    {
        profileDirectory = Path.GetFullPath(profileDirectoryOverride ?? AppMetadata.GetProfileDirectory());
        this.commandPipeOverride = commandPipeOverride;
        this.eventPipeOverride = eventPipeOverride;
    }

    public bool IsEventConnected { get; private set; }
    public double? LastRoundTripMs { get; private set; }
    public string ProfileDirectory => profileDirectory;

    public event Action<bool, string>? ConnectionStateChanged;
    public event Action<IpcEventEnvelope>? EventReceived;
    public event Action? Reconnected;

    public async Task<WorkerStatusDto?> TryPingAsync(int timeoutMs = 1500, CancellationToken token = default)
    {
        try
        {
            return await SendAsync<WorkerStatusDto>(IpcCommands.Ping, null, timeoutMs, token).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    public async Task<TResponse> SendAsync<TResponse>(
        string command,
        object? payload = null,
        int timeoutMs = IpcProtocol.DefaultRequestTimeoutMs,
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (!IpcCommands.IsAllowed(command))
            throw new ArgumentException($"Comando IPC não permitido: '{command}'.", nameof(command));

        var (cmdPipe, _) = ResolvePipeNames();
        string correlationId = Guid.NewGuid().ToString("N");
        string? payloadJson = payload is null ? null : JsonSerializer.Serialize(payload, JsonOptions);
        var request = new IpcRequestEnvelope(
            IpcProtocol.CurrentVersion,
            correlationId,
            command,
            payloadJson,
            DateTimeOffset.UtcNow);

        string requestJson = JsonSerializer.Serialize(request, JsonOptions);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(Math.Max(200, timeoutMs));
        var ct = timeoutCts.Token;

        var sw = Stopwatch.StartNew();
        await using var client = new NamedPipeClientStream(
            ".",
            cmdPipe,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
            await IpcProtocol.WriteFrameAsync(client, requestJson, ct).ConfigureAwait(false);
            string? respRaw = await IpcProtocol.ReadFrameAsync(client, ct).ConfigureAwait(false);
            sw.Stop();
            LastRoundTripMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1);

            if (string.IsNullOrWhiteSpace(respRaw))
                throw new EndOfStreamException("O Worker encerrou a ligação IPC sem resposta.");

            var resp = JsonSerializer.Deserialize<IpcResponseEnvelope>(respRaw, JsonOptions)
                ?? throw new InvalidDataException("Resposta IPC vazia ou inválida.");

            if (!string.Equals(resp.CorrelationId, correlationId, StringComparison.Ordinal))
                throw new InvalidDataException("CorrelationId da resposta IPC não corresponde ao pedido.");
            if (resp.ProtocolVersion != IpcProtocol.CurrentVersion)
                throw new InvalidDataException($"Versão IPC incompatível ({resp.ProtocolVersion}).");

            if (!resp.Succeeded)
            {
                string msg = resp.ErrorMessage ?? "Erro IPC no Worker.";
                throw resp.ErrorCode switch
                {
                    IpcErrorCode.Unauthorized => new UnauthorizedAccessException(msg),
                    IpcErrorCode.ProtocolMismatch or IpcErrorCode.PayloadTooLarge or IpcErrorCode.InvalidRequest => new InvalidDataException(msg),
                    IpcErrorCode.NotFound => new KeyNotFoundException(msg),
                    IpcErrorCode.Timeout => new TimeoutException(msg),
                    _ => new InvalidOperationException(msg)
                };
            }

            if (typeof(TResponse) == typeof(string))
                return (TResponse)(object)(resp.PayloadJson ?? "");

            if (string.IsNullOrWhiteSpace(resp.PayloadJson))
                throw new InvalidDataException($"Resposta '{command}' sem payload esperado.");

            return JsonSerializer.Deserialize<TResponse>(resp.PayloadJson, JsonOptions)
                ?? throw new InvalidDataException($"Falha ao desserializar {typeof(TResponse).Name}.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException($"Tempo limite IPC excedido ({timeoutMs} ms) ao executar '{command}'.");
        }
    }

    public async Task<bool> EnsureWorkerRunningAsync(string workerExePath, bool useWatchdog = false, CancellationToken token = default)
    {
        if (await TryPingAsync(800, token).ConfigureAwait(false) is not null)
            return true;

        if (!File.Exists(workerExePath))
            return false;

        string args = useWatchdog
            ? $"--watchdog --data-dir \"{profileDirectory}\""
            : $"--data-dir \"{profileDirectory}\"";

        var psi = new ProcessStartInfo
        {
            FileName = workerExePath,
            Arguments = args,
            WorkingDirectory = Path.GetDirectoryName(workerExePath) ?? AppContext.BaseDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        Process.Start(psi);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(12);
        while (DateTimeOffset.UtcNow < deadline && !token.IsCancellationRequested)
        {
            if (await TryPingAsync(800, token).ConfigureAwait(false) is not null)
                return true;
            await Task.Delay(180, token).ConfigureAwait(false);
        }
        return false;
    }

    public void StartEventSubscription(bool autoReconnect = true)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (eventLoopTask is not null)
            return;

        eventCts = new CancellationTokenSource();
        eventLoopTask = Task.Run(() => RunEventLoopAsync(autoReconnect, eventCts.Token));
    }

    public async Task StopEventSubscriptionAsync()
    {
        if (eventCts is not null)
        {
            await eventCts.CancelAsync().ConfigureAwait(false);
            eventCts.Dispose();
            eventCts = null;
        }
        if (eventLoopTask is not null)
        {
            try { await eventLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            eventLoopTask = null;
        }
        if (IsEventConnected)
        {
            IsEventConnected = false;
            ConnectionStateChanged?.Invoke(false, "Ligação de eventos encerrada");
        }
    }

    private async Task RunEventLoopAsync(bool autoReconnect, CancellationToken token)
    {
        int attempt = 0;
        bool hadAnyConnection = false;

        while (!token.IsCancellationRequested)
        {
            var (_, evtPipe) = ResolvePipeNames();
            try
            {
                await using var stream = new NamedPipeClientStream(
                    ".",
                    evtPipe,
                    PipeDirection.In,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await stream.ConnectAsync(2500, token).ConfigureAwait(false);
                attempt = 0;
                IsEventConnected = true;
                ConnectionStateChanged?.Invoke(true, "Ligado ao Worker");
                if (hadAnyConnection)
                    Reconnected?.Invoke();
                hadAnyConnection = true;

                while (!token.IsCancellationRequested && stream.IsConnected)
                {
                    string? raw = await IpcProtocol.ReadFrameAsync(stream, token).ConfigureAwait(false);
                    if (raw is null)
                        break;

                    var evt = JsonSerializer.Deserialize<IpcEventEnvelope>(raw, JsonOptions);
                    if (evt is not null && evt.ProtocolVersion == IpcProtocol.CurrentVersion)
                        EventReceived?.Invoke(evt);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch
            {
            }

            if (IsEventConnected)
            {
                IsEventConnected = false;
                ConnectionStateChanged?.Invoke(false, "Worker desligado / a tentar reconectar");
            }

            if (!autoReconnect || token.IsCancellationRequested)
                break;

            int delayMs = ReconnectDelaysMs[Math.Min(attempt, ReconnectDelaysMs.Length - 1)];
            attempt++;
            try { await Task.Delay(delayMs, token).ConfigureAwait(false); } catch { break; }
        }
    }

    private (string CommandPipe, string EventPipe) ResolvePipeNames()
    {
        if (!string.IsNullOrWhiteSpace(commandPipeOverride) && !string.IsNullOrWhiteSpace(eventPipeOverride))
            return (commandPipeOverride, eventPipeOverride);

        var lockMeta = WorkerSingleInstanceGuard.TryReadActiveLockMetadata(profileDirectory);
        if (lockMeta is not null &&
            !string.IsNullOrWhiteSpace(lockMeta.CommandPipeName) &&
            !string.IsNullOrWhiteSpace(lockMeta.EventPipeName))
        {
            return (lockMeta.CommandPipeName, lockMeta.EventPipeName);
        }

        var (sid, _) = WorkerSingleInstanceGuard.ResolveCurrentWindowsIdentity();
        return (
            commandPipeOverride ?? IpcProtocol.BuildCommandPipeName(profileDirectory, sid),
            eventPipeOverride ?? IpcProtocol.BuildEventPipeName(profileDirectory, sid));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        await StopEventSubscriptionAsync().ConfigureAwait(false);
    }
}
